namespace PortBridge;

internal sealed record TransferItem(string Id, string ProfileId, string SessionId, bool Upload, string Source,
    string Destination, string Status, long Bytes, long Total, string? Error, string FromProfileId, string FromSessionId,
    string ToProfileId, string ToSessionId, string Mode, long Speed = 0, long? Eta = null, bool CanResume = false)
{
    internal bool Involves(string session) => FromSessionId == session || ToSessionId == session;
}

internal sealed partial class TransferCoordinator
{
    private enum Stop { None, Cancel, Pause, Interrupted }
    private sealed class Attempt
    {
        public readonly CancellationTokenSource Cancellation = new();
        public Task Work = null!;
        public Stop Reason;
        public long Started, LastReport, InitialBytes;

        public void Request(Stop reason)
        {
            if (Reason == Stop.None || reason == Stop.Cancel) Reason = reason;
            _ = Cancellation.CancelAsync();
        }
    }

    private sealed class Job(TransferItem item, FileSession? from, FileSession? to, string folder, string conflict)
    {
        public TransferItem Item = item;
        public readonly FileIdentity? SourceId = from?.Identity;
        public readonly FileIdentity? TargetId = to?.Identity;
        public FileSession? From = from, To = to;
        public readonly string Folder = folder, Conflict = conflict;
        public FileEntry? ExpectedSource, ExpectedDestination;
        public TransferPlan? Plan;
        public Func<Action<long,long>, CancellationToken, Task>? External;
        public Attempt? Active;
        public string? Warning;
    }

    private readonly Dictionary<string, Job> jobs = [];
    private Task localTail = Task.CompletedTask;
    private bool stopping;
    public event Action<TransferItem>? Changed;
    public TransferItem[] Transfers { get { lock (jobs) return jobs.Values.Select(j => j.Item).ToArray(); } }
    public bool HasPending { get { lock (jobs) return jobs.Values.Any(j => j.Active != null || j.Item.CanResume); } }
    internal TransferItem[] ForSession(string session)
    {
        lock (jobs) return jobs.Values.Select(j => j.Item).Where(i => i.Involves(session)).ToArray();
    }
    internal bool PendingFor(string session)
    {
        lock (jobs) return jobs.Values.Any(j => j.Active != null && j.Item.Involves(session));
    }

    public TransferItem Enqueue(FileSession? from, FileSession? to, string source, string destinationDirectory,
        string conflict = "skip") => Submit(NewJob(from, to, source, destinationDirectory, conflict, "relay"));

    public TransferItem EnqueueVerified(FileSession? from, FileSession? to, FileEntry source,
        string destinationDirectory, FileEntry? existing)
    {
        var job = NewJob(from, to, source.Path, destinationDirectory, existing == null ? "skip" : "overwrite", "sync");
        job.ExpectedSource = source;
        job.ExpectedDestination = existing;
        return Submit(job);
    }

    public TransferItem EnqueueExternal(FileSession from, FileSession to, string source, string destination, string mode,
        Func<Action<long,long>, CancellationToken, Task> execute)
    {
        var job = NewJob(from, to, source, FilePaths.Parent(true, destination)!, "skip", mode);
        job.Item = job.Item with { Destination = FilePaths.Normalize(true, destination) };
        job.External = execute;
        return Submit(job);
    }

    private static Job NewJob(FileSession? from, FileSession? to, string source, string folder, string conflict, string mode)
    {
        if (conflict is not ("skip" or "rename" or "overwrite")) throw new ArgumentException("请选择重名处理方式。");
        source = FilePaths.Normalize(from != null, source);
        folder = FilePaths.Normalize(to != null, folder);
        var destination = FilePaths.Child(to != null, folder, FilePaths.Name(from != null, source));
        var owner = from ?? to;
        var item = new TransferItem(Guid.NewGuid().ToString("N"), owner?.ProfileId ?? "", owner?.SessionId ?? "",
            to != null, source, destination, "queued", 0, 0, null, from?.ProfileId ?? "", from?.SessionId ?? "",
            to?.ProfileId ?? "", to?.SessionId ?? "", mode);
        return new Job(item, from, to, folder, conflict);
    }

    private TransferItem Submit(Job job)
    {
        lock (jobs)
        {
            Validate(job, job.From, job.To);
            jobs.Add(job.Item.Id, job);
            return Start(job);
        }
    }

    private void Validate(Job job, FileSession? from, FileSession? to)
    {
        if (stopping) throw new InvalidOperationException("正在关闭文件队列。");
        if (from?.AcceptsTransfers == false || to?.AcceptsTransfers == false)
            throw new IOException("文件会话已断开，请重新连接。");
        if (job.SourceId != from?.Identity || job.TargetId != to?.Identity)
            throw new InvalidOperationException("源端或目标端身份已变化，请重新选择文件。");
    }

    private TransferItem Start(Job job)
    {
        var attempt = job.Active = new Attempt();
        // Both directions join the same ordered chain. Cancelling a waiting item cannot bypass its predecessor.
        var previous = job.From == null ? job.To?.TransferTail ?? localTail :
            job.To == null || job.To == job.From ? job.From.TransferTail :
            Task.WhenAll(job.From.TransferTail, job.To.TransferTail);
        attempt.Work = Task.Run(() => RunAsync(job, attempt, previous));
        var tail = previous.IsCompleted ? attempt.Work : Task.WhenAll(previous, attempt.Work);
        if (job.From != null) job.From.TransferTail = tail;
        if (job.To != null) job.To.TransferTail = tail;
        if (job.From == null && job.To == null) localTail = tail;
        return job.Item;
    }

    private Job Get(string id) => jobs.TryGetValue(id, out var job) ? job :
        throw new InvalidOperationException("未找到对应的传输任务。");

    public void Pause(string id)
    {
        lock (jobs)
        {
            var job = Get(id);
            if (job.Active == null || job.External != null || job.Item.Status is not ("running" or "queued"))
                throw new InvalidOperationException("当前任务不能暂停。");
            job.Active.Request(Stop.Pause);
        }
    }

    public TransferItem Resume(string id, FileSession? from, FileSession? to)
    {
        lock (jobs)
        {
            var job = Get(id);
            if (!job.Item.CanResume || job.Active != null) throw new InvalidOperationException("当前任务没有可恢复的断点。");
            Validate(job, from, to);
            job.From = from;
            job.To = to;
            job.Item = job.Item with
            {
                FromSessionId = from?.SessionId ?? "", ToSessionId = to?.SessionId ?? "",
                SessionId = (from ?? to)?.SessionId ?? "", Status = "queued", CanResume = false, Error = null
            };
            return Start(job);
        }
    }

    public TransferItem Retry(string id, FileSession? from, FileSession? to)
    {
        lock (jobs)
        {
            var job = Get(id);
            if (job.Item.Mode != "relay") throw new InvalidOperationException("请重新预览并确认传输。");
            if (job.Item.CanResume) throw new InvalidOperationException("请继续断点传输，或先取消以清理临时文件。");
            if (job.Item.Status is not ("cancelled" or "failed"))
                throw new InvalidOperationException("请先结束当前任务。");
            Validate(job, from, to);
            return Enqueue(from, to, job.Item.Source, job.Folder, job.Conflict);
        }
    }

    public void Cancel(string id, FileSession? to = null)
    {
        lock (jobs)
        {
            var job = Get(id);
            if (job.Active != null)
            {
                job.Active.Request(Stop.Cancel);
                return;
            }
            if (!job.Item.CanResume) return;
            to ??= job.To;
            if (job.Plan?.Partial != null && (job.TargetId != to?.Identity || to?.AcceptsTransfers == false))
                throw new InvalidOperationException("请先连接原目标服务器以清理断点文件。");
            job.To = to;
            job.Item = job.Item with { CanResume = false, Status = "running" };
            var attempt = job.Active = new Attempt { Reason = Stop.Cancel };
            attempt.Work = Task.Run(async () =>
            {
                var error = await CleanupAsync(job);
                Finish(job, attempt, "cancelled", error, false);
            });
            if (to != null) to.TransferTail = Task.WhenAll(to.TransferTail, attempt.Work);
            else localTail = Task.WhenAll(localTail, attempt.Work);
        }
    }

    internal void Attach(FileSession session)
    {
        lock (jobs)
        {
            // Reconnection permits explicit cancellation and exit cleanup. It never restarts a transfer.
            foreach (var job in jobs.Values)
                if (job.Item.CanResume && job.To == null && job.TargetId == session.Identity)
                    job.To = session;
        }
    }

    internal Task DetachAsync(FileSession session, bool interrupted)
    {
        lock (jobs)
        {
            var wait = new List<Task>();
            foreach (var job in jobs.Values)
            {
                if (job.From != session && job.To != session) continue;
                if (job.Active != null)
                {
                    job.Active.Request(interrupted && job.Item.Status == "running" ? Stop.Interrupted : Stop.Cancel);
                    wait.Add(job.Active.Work);
                }
                else
                {
                    if (job.From == session) job.From = null;
                    if (job.To == session) job.To = null;
                }
            }
            return Task.WhenAll(wait);
        }
    }

    public async Task StopAsync()
    {
        Task[] work;
        lock (jobs)
        {
            stopping = true;
            foreach (var job in jobs.Values)
            {
                if (job.Active != null || (job.Item.CanResume &&
                    (job.TargetId == null || job.To?.AcceptsTransfers == true))) Cancel(job.Item.Id);
            }
            work = jobs.Values.Where(j => j.Active != null).Select(j => j.Active!.Work).ToArray();
        }
        await Task.WhenAll(work).ConfigureAwait(false);
    }

    private void Publish(Job job, TransferItem item)
    {
        lock (jobs) job.Item = item;
        Changed?.Invoke(item);
        job.From?.Publish(item);
        if (job.To != job.From) job.To?.Publish(item);
    }

    private void Report(Job job, long bytes, long total, bool force = false)
    {
        var attempt = job.Active!;
        var now = Environment.TickCount64;
        if (!force && now - attempt.LastReport < 100) return;
        attempt.LastReport = now;
        var speed = (long)((bytes - attempt.InitialBytes) * 1000.0 / Math.Max(1, now - attempt.Started));
        long? eta = speed > 0 && total > 0 ? (long)Math.Ceiling((double)(total - bytes) / speed) : null;
        Publish(job, job.Item with { Bytes = bytes, Total = total, Speed = speed, Eta = eta });
    }

    private void Finish(Job job, Attempt attempt, string status, string? error, bool resumable)
    {
        TransferItem item;
        FileSession? from, to;
        lock (jobs)
        {
            from = job.From;
            to = job.To;
            job.Active = null;
            job.External = null;
            if (!resumable) job.Plan = null;
            if (!resumable || from?.AcceptsTransfers != true) job.From = null;
            if (!resumable || to?.AcceptsTransfers != true) job.To = null;
            item = job.Item = job.Item with
            {
                Status = status, Error = error, Speed = 0, Eta = null, CanResume = resumable,
                Bytes = resumable ? job.Plan?.Bytes ?? 0 : job.Item.Bytes
            };
            attempt.Cancellation.Dispose();
        }
        Changed?.Invoke(item);
        from?.Publish(item);
        if (to != from) to?.Publish(item);
    }

    private async Task RunAsync(Job job, Attempt attempt, Task previous)
    {
        var ct = attempt.Cancellation.Token;
        string status;
        string? error = null;
        bool resumable = false;
        try
        {
            Publish(job, job.Item);
            await previous.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            attempt.Started = Environment.TickCount64;
            attempt.InitialBytes = job.Item.Bytes;
            Publish(job, job.Item with { Status = "running" });
            if (job.External != null)
            {
                await job.External((bytes, total) => Report(job, bytes, total, true), ct);
                status = "completed";
            }
            else status = await RelayAsync(job, ct) ? "completed" : "skipped";
            error = job.Warning;
        }
        catch (Exception e)
        {
            var stopped = attempt.Reason;
            status = stopped switch { Stop.Cancel => "cancelled", Stop.Pause => "paused", _ => "failed" };
            resumable = status == "paused" || (status == "failed" && e is not InvalidDataException &&
                job.Plan?.Partial is { Length: > 0, Digest: not null, Committing: false });
            if (status == "failed") error = stopped == Stop.Interrupted ? "文件连接已中断。" : e.Message;
            if (job.External != null && e is IOException) error = e.Message;
            if (!resumable && await CleanupAsync(job) is { } warning) error = error + warning;
        }
        Finish(job, attempt, status, error, resumable);
    }

    private static async Task<string?> CleanupAsync(Job job)
    {
        if (job.Plan?.Partial is not { Created: true } part) return null;
        try
        {
            if (job.TargetId == null) await new FileStore(null).RemoveTemporaryAsync(part.Path, CancellationToken.None);
            else
            {
                if (job.To?.IsConnected != true) throw new IOException("目标连接已断开。");
                await job.To.RemoveTemporaryAsync(part.Path);
            }
            return null;
        }
        catch (Exception e) { return $" 无法确认临时文件已清理 {part.Path}。{e.Message}"; }
    }
}

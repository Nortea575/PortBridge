using System.Collections.Concurrent;

namespace PortBridge;

// One instance per profile. All state transitions run on the Windows UI thread.
internal sealed class ServerRuntime(ServerProfile profile, Action<object> send, Action publish, TransferCoordinator transfers)
{
    private readonly SynchronizationContext ui = SynchronizationContext.Current!;
    private readonly Dictionary<bool, (CancellationTokenSource Stop, TaskCompletionSource Finished)> opening = new();
    private readonly ConcurrentDictionary<long, (string Session, string Terminal, TaskCompletionSource Done)> pending = new();
    private long sequence;
    private string sshState = "offline", fileState = "offline";
    private TaskCompletionSource? forwarding, closing, fileClosing;
    private string[] startingRuleIds = [];
    private SshCredential? sshCredential;
    public Dictionary<string, string> RuleErrors { get; } = new();
    public ServerProfile Profile => profile;
    public TunnelSession? Ssh { get; private set; }
    public FileSession? Files { get; private set; }
    public string SshState => sshState;
    public TunnelSession? ActiveSsh => closing == null && sshState == "online" && Ssh?.IsConnected == true ? Ssh : null;
    public string SshSessionId => ActiveSsh?.Id ?? "";
    public bool InUse => Ssh != null || Files != null || closing != null;
    public bool Online => sshState == "online" || fileState == "online";
    public bool Busy => closing != null || forwarding != null || fileClosing != null;
    public bool ActiveWork => Ssh?.TerminalIds.Length > 0 || Files?.HasPending == true;
    public object Snapshot() => new
    {
        ssh = sshState, sshId = Ssh?.Id ?? "", files = fileState, fileId = Files?.SessionId ?? "",
        activeRuleIds = Ssh?.ActiveRuleIds ?? [], startingRuleIds, RuleErrors,
        terminalIds = Ssh?.TerminalIds ?? [], busy = Busy
    };
    public void Log(string message) => send(new { type = "log", profileId = profile.Id,
        message = $"{DateTime.Now:HH:mm:ss}  {message.ReplaceLineEndings(" ")}" });

    public TunnelSession RequireSsh(string id) =>
        closing == null && sshState == "online" && Ssh?.Id == id && Ssh.IsConnected
            ? Ssh : throw new InvalidOperationException("SSH 会话已结束，请重新连接。");

    public FileSession RequireFiles(string id) =>
        closing == null && fileState == "online" && Files?.SessionId == id && Files.IsConnected
            ? Files : throw new InvalidOperationException("文件会话已结束，请重新连接。");

    // Only available while the SSH session that produced it is still online. Never serialized or logged.
    public bool TryGetSshCredential(out string auth, out string secret, out string keyPath)
    {
        if (ActiveSsh != null && sshCredential is { } credential)
        {
            auth = credential.Auth;
            secret = credential.Secret;
            keyPath = credential.KeyPath;
            return true;
        }
        auth = secret = keyPath = "";
        return false;
    }

    public void ClearSshCredential() => sshCredential = null;

    private sealed record SshCredential(string Auth, string Secret, string KeyPath);

    public async Task<string> ConnectAsync(bool files,
        Func<ServerProfile, bool, CancellationToken, Task<string>> authenticate,
        Func<ServerProfile, string, string, CancellationToken, bool> verify)
    {
        profile.ValidateConnection();
        if (!files && profile.Kind != "ssh") throw new InvalidOperationException("此连接仅提供文件服务。");
        if (closing != null || opening.ContainsKey(files) || files && fileClosing != null)
            throw new InvalidOperationException("正在处理该连接。");
        if (files && Files != null) return RequireFiles(Files.SessionId).SessionId;
        if (!files && Ssh != null) return RequireSsh(Ssh.Id).Id;

        using var stop = new CancellationTokenSource();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        opening.Add(files, (stop, finished));
        var channel = files ? profile.Kind switch { "ftp" => "FTP", "ftps" => "FTPS", _ => "SFTP" } : "SSH";
        var token = stop.Token;
        bool Trust(string endpoint, string fingerprint) => !token.IsCancellationRequested && verify(profile, endpoint, fingerprint, token);
        var auth = profile.Auth;
        var keyPath = auth == "key" ? profile.KeyPath : "";
        try
        {
            if (files)
            {
                fileState = "connecting";
                Files = new FileSession(profile, transfers);
            }
            else
            {
                sshState = "connecting";
                sshCredential = null;
                var client = Ssh = new TunnelSession();
                client.Error += message => ui.Post(_ => { if (Ssh == client) Log(message); }, null);
                client.TerminalOutput = (terminal, bytes) => WriteOutput(client, terminal, bytes);
                client.TerminalClosed += terminal => ui.Post(_ =>
                {
                    if (Ssh != client) return;
                    ReleaseAcks(client.Id, terminal);
                    send(new { type = "terminal.closed", profileId = profile.Id, sessionId = client.Id, terminalId = terminal });
                    publish();
                }, null);
            }
            publish();
            var secret = await authenticate(profile, files, token);
            token.ThrowIfCancellationRequested();
            if (files)
            {
                await Task.Run(() => Files!.ConnectAsync(secret, Trust, token), token);
                fileState = "online";
            }
            else
            {
                await Task.Run(() => Ssh!.ConnectAsync(profile, secret, Trust, token), token);
                sshState = "online";
                sshCredential = new SshCredential(auth, secret, keyPath);
            }
            token.ThrowIfCancellationRequested();
            Log($"{channel} 已连接 · {profile.User}@{profile.Host}:{profile.Port}");
            return files ? Files!.SessionId : Ssh!.Id;
        }
        catch (Exception error)
        {
            var state = token.IsCancellationRequested || error is OperationCanceledException ? "offline" : "failed";
            if (files) await DropFiles(state);
            else await DropSsh(state);
            token.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            opening.Remove(files);
            finished.SetResult();
            publish();
        }
    }

    private Task WriteOutput(TunnelSession client, string terminal, byte[] bytes)
    {
        var seq = Interlocked.Increment(ref sequence);
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[seq] = (client.Id, terminal, ack);
        ui.Post(_ =>
        {
            if (Ssh != client || closing != null) Acknowledge(client.Id, terminal, seq);
            else send(new { type = "terminal.output", profileId = profile.Id, sessionId = client.Id,
                terminalId = terminal, seq, bytes });
        }, null);
        return ack.Task;
    }

    public void Acknowledge(string session, string terminal, long seq)
    {
        if (pending.TryGetValue(seq, out var item) && item.Session == session && item.Terminal == terminal
            && pending.TryRemove(seq, out _)) item.Done.TrySetResult();
    }

    private void ReleaseAcks(string session, string? terminal = null)
    {
        foreach (var (seq, item) in pending)
            if (terminal == null || item.Terminal == terminal) Acknowledge(session, item.Terminal, seq);
    }

    public async Task ForwardAsync(string session, string? ruleId, bool start)
    {
        var client = RequireSsh(session);
        if (Busy) throw new InvalidOperationException("正在更新端口映射。");
        var rules = profile.Rules.Where(r => ruleId == null || ruleId == r.Id).ToList();
        if (rules.Count == 0) throw new InvalidOperationException("请选择端口映射。");
        if (start)
        {
            startingRuleIds = rules.Where(r => r.Enabled && !client.IsForwarding(r.Id)).Select(r => r.Id).ToArray();
            foreach (var id in startingRuleIds) RuleErrors.Remove(id);
        }
        forwarding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        publish();
        try
        {
            await Task.Run(() =>
            {
                if (start) client.StartForwards(rules);
                else if (ruleId == null) client.StopAllForwards();
                else client.StopForward(ruleId);
            });
            Log((start ? "已启动转发 · " : "已停止转发 · ") +
                string.Join("、", rules.Where(r => !start || r.Enabled).Select(r => r.Name)));
        }
        catch (ForwardStartException e)
        {
            RuleErrors[e.RuleId] = e.Message;
            throw;
        }
        finally
        {
            startingRuleIds = [];
            forwarding.SetResult();
            forwarding = null;
            publish();
        }
    }

    private async Task DropSsh(string status)
    {
        var client = Ssh;
        sshCredential = null;
        RuleErrors.Clear();
        sshState = status;
        Ssh = null;
        if (client == null) return;
        foreach (var id in client.TerminalIds)
            send(new { type = "terminal.closed", profileId = profile.Id, sessionId = client.Id, terminalId = id });
        ReleaseAcks(client.Id);
        await Task.Run(client.Dispose);
    }

    private async Task DropFiles(string status)
    {
        var client = Files;
        fileState = status;
        if (client == null) return;
        try
        {
            if (status == "failed") await client.DisconnectAsync(interrupted: true);
            else await client.DisposeAsync();
        }
        finally { Files = null; }
    }

    public async Task DisconnectFilesAsync(string sessionId)
    {
        if (Files == null || Files.SessionId != sessionId || closing != null || fileClosing != null)
            throw new InvalidOperationException("文件会话已变化。");
        fileClosing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            fileState = "disconnecting";
            publish();
            if (opening.TryGetValue(true, out var attempt))
            {
                attempt.Stop.Cancel();
                await attempt.Finished.Task;
            }
            await DropFiles("offline");
            Log("文件连接已断开。");
        }
        finally
        {
            fileClosing.SetResult();
            fileClosing = null;
            publish();
        }
    }

    public async Task CheckLinksAsync()
    {
        if (Busy) return;
        var lostSsh = sshState == "online" && Ssh?.IsConnected == false;
        var lostFiles = fileState == "online" && Files?.IsConnected == false;
        if (!lostSsh && !lostFiles) return;
        var tasks = new List<Task>();
        if (lostSsh) { Log("SSH 连接已中断。"); tasks.Add(DropSsh("failed")); }
        if (lostFiles) { Log("文件连接已中断。"); tasks.Add(DropFiles("failed")); }
        try { await Task.WhenAll(tasks); }
        finally { publish(); }
    }

    public async Task DisconnectAsync()
    {
        if (closing != null) { await closing.Task; return; }
        closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (Ssh != null) sshState = "disconnecting";
            if (Files != null) fileState = "disconnecting";
            publish();
            var attempts = opening.Values.ToArray();
            foreach (var attempt in attempts) attempt.Stop.Cancel();
            await Task.WhenAll(attempts.Select(a => a.Finished.Task));
            if (fileClosing != null) await fileClosing.Task;
            if (forwarding != null) await forwarding.Task;
            await Task.WhenAll(DropSsh("offline"), DropFiles("offline"));
            Log("已断开连接。");
        }
        finally
        {
            closing.SetResult();
            closing = null;
            publish();
        }
    }
}

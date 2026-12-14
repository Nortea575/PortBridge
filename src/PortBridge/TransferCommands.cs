namespace PortBridge;

internal sealed record FileSide(FileSession Files, ServerProfile? Profile)
{
    public bool Remote => Profile != null;
    public FileSession? Session => Remote ? Files : null;
    public string Label => Profile is { } p ? $"{p.Name} · {p.User}@{p.Host}:{p.Port}" : "本机";
}

internal sealed partial class MainForm
{
    private readonly record struct Endpoint(string ProfileId, string SessionId);

    private FileSide ResolveSide(Endpoint endpoint)
    {
        if (endpoint is { ProfileId: "", SessionId: "" }) return new(localFiles, null);
        var server = GetServer(endpoint.ProfileId);
        return new(server.RequireFiles(endpoint.SessionId), server.Profile);
    }

    private static Endpoint ReadSide(Command c, string name)
    {
        var endpoint = c.Data.GetProperty(name);
        return new(endpoint.GetProperty("profileId").GetString()!, endpoint.GetProperty("sessionId").GetString()!);
    }

    private FileSession? CurrentSession(string id)
    {
        if (id == "") return null;
        var server = GetServer(id);
        if (server.Files == null) throw new InvalidOperationException($"请先重新连接 {server.Profile.Name} 的文件服务。");
        return server.RequireFiles(server.Files.SessionId);
    }

    private void HandleTransfer(Command c)
    {
        if (c.Action is "file.copy" or "file.transfer")
        {
            FileSession? from, to;
            if (c.Action == "file.transfer")
            {
                var endpoint = GetServer(c.ProfileId).RequireFiles(c.SessionId);
                from = c.Flag("upload") ? null : endpoint;
                to = from == null ? endpoint : null;
            }
            else
            {
                from = ResolveSide(ReadSide(c, "from")).Session;
                to = ResolveSide(ReadSide(c, "to")).Session;
            }
            var destination = c.Text("destination");
            var conflict = c.Text("conflict");
            foreach (var path in c.Paths("sources"))
                transfers.Enqueue(from, to, path, destination, conflict);
            return;
        }

        var id = c.Text("transferId");
        var job = transfers.Transfers.FirstOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("找不到该传输任务。");
        switch (c.Action)
        {
            case "file.pause": transfers.Pause(id); break;
            case "file.cancel":
                if (job.CanResume) transfers.Cancel(id, CurrentSession(job.ToProfileId));
                else transfers.Cancel(id);
                break;
            case "file.resume":
                transfers.Resume(id, CurrentSession(job.FromProfileId), CurrentSession(job.ToProfileId));
                break;
            case "file.retry":
                transfers.Retry(id, CurrentSession(job.FromProfileId), CurrentSession(job.ToProfileId));
                break;
        }
    }

    private sealed record Preview(string Token, DateTime Expires, Endpoint From, Endpoint To, string Source,
        string Destination, SyncChange[]? Changes, DirectPlan? Direct, string? SshId);

    private Preview? pendingPreview;
    private CancellationTokenSource? comparing;

    private async Task<object> PreviewAsync(Command c)
    {
        pendingPreview = null;
        comparing?.Cancel();
        using var stop = comparing = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        try { return await BuildPreviewAsync(c, stop.Token); }
        finally
        {
            if (comparing == stop) comparing = null;
        }
    }

    private async Task<object> BuildPreviewAsync(Command c, CancellationToken ct)
    {
        var start = ReadSide(c, "from");
        var end = ReadSide(c, "to");
        var from = ResolveSide(start);
        var to = ResolveSide(end);
        var source = FilePaths.Normalize(from.Remote, c.Text("source"));
        var destination = FilePaths.Normalize(to.Remote, c.Text("destination"));
        var token = Guid.NewGuid().ToString("N");
        if (c.Action == "direct.preview")
        {
            if (from.Profile is not { Kind: "ssh" } a || to.Profile is not { Kind: "ssh" } b)
                throw new InvalidOperationException("直传需要两台已连接 SFTP 的服务器。");
            var sshId = c.Text("sshSessionId");
            GetServer(a.Id).RequireSsh(sshId);
            var name = FilePaths.Name(true, source);
            if (FilePaths.IsTemporary(name)) throw new IOException("不能直传尚未写完的临时文件。");
            var parent = FilePaths.Parent(true, source)!;
            var entry = (await from.Files.ListAsync(true, parent, ct)).Entries.SingleOrDefault(x => x.Name == name)
                ?? throw new FileNotFoundException("找不到源文件。");
            var target = FilePaths.Child(true, destination, name);
            var plan = DirectTransfer.Prepare(a, b, entry, target);
            if ((await to.Files.ListAsync(true, destination, ct)).Entries.Any(x => x.Name == name))
                throw new IOException("目标已有同名项目。直传不会覆盖，请选择其他目录。");
            ct.ThrowIfCancellationRequested();
            pendingPreview = new(token, DateTime.UtcNow.AddMinutes(5), start, end, source, target, null, plan, sshId);
            return new
            {
                token, items = new[] { new { path = name, action = "add", entry.Size } },
                message = "源服务器须支持 SSH 命令、POSIX shell、stat -c 和 OpenSSH sftp。SSH 与 SFTP 路径须一致，源端已信任目标且可免交互登录。目标须允许创建和清理临时目录。仅新增，不覆盖，不自动改用本机中转。"
            };
        }
        var changes = await Task.Run(() => DirectorySync.CompareAsync(from, to, source, destination, ct));
        ct.ThrowIfCancellationRequested();
        pendingPreview = new(token, DateTime.UtcNow.AddMinutes(5), start, end, source, destination, changes, null, null);
        return new
        {
            token,
            items = changes.Select(x => new { x.Path, x.Action, size = x.Source.Size }),
            message = "按大小和修改时间（秒）比较，缺少时间时列为更新。更新会覆盖同名文件。跳过链接和冲突，保留目标独有项，不删除源文件。"
        };
    }

    private async Task ApplyPreviewAsync(Command c)
    {
        if (pendingPreview is not { } plan || plan.Token != c.Text("token") ||
            (c.Action == "direct.apply") != (plan.Direct != null) || DateTime.UtcNow >= plan.Expires)
            throw new InvalidOperationException("预览已失效，请重新预览。");
        pendingPreview = null;
        var from = ResolveSide(plan.From);
        var to = ResolveSide(plan.To);
        void RequireCurrent()
        {
            if (closing || !ReferenceEquals(from.Session, CurrentSession(from.Profile?.Id ?? "")) ||
                !ReferenceEquals(to.Session, CurrentSession(to.Profile?.Id ?? "")))
                throw new InvalidOperationException("连接已变化，请重新预览。");
        }
        RequireCurrent();
        if (plan.Direct is { } direct)
        {
            var ssh = GetServer(from.Profile!.Id).RequireSsh(plan.SshId!).CommandClient;
            transfers.EnqueueExternal(from.Files, to.Files, plan.Source, plan.Destination, "direct",
                (progress, ct) => DirectTransfer.RunAsync(direct, ssh, from.Files, to.Files, bytes => progress(bytes, direct.Source.Size), ct));
            return;
        }

        var changes = await Task.Run(() => DirectorySync.CompareAsync(from, to, plan.Source, plan.Destination, lifetime.Token));
        if (!changes.SequenceEqual(plan.Changes!))
            throw new IOException("目录在预览后发生了变化，请重新预览。");
        foreach (var change in changes.Where(x => x.Action == "mkdir"))
        {
            RequireCurrent();
            await to.Files.ValidateDirectoryAsync(to.Remote, change.Parent, lifetime.Token);
            await to.Files.CreateDirectoryAsync(to.Remote, change.Parent, change.Source.Name);
        }
        RequireCurrent();
        foreach (var change in changes.Where(x => x.Action is "add" or "update"))
            transfers.EnqueueVerified(from.Session, to.Session, change.Source, change.Parent, change.Existing);
    }
}

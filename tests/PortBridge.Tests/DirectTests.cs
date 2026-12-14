using System.Security.Cryptography;
using System.Text.Json;
using PortBridge;
using Renci.SshNet;

internal static class DirectTests
{
    public static async Task RunAsync(string manifest)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        var data = json.RootElement;
        string Read(string key) => data.GetProperty(key).GetString()!;
        ServerProfile Profile(string port, string host = "127.0.0.1", string user = "bridge", string kind = "ssh") => new()
        {
            Host = host, User = user, Kind = kind, Port = data.GetProperty(port).GetInt32()
        };
        var sender = Profile("sourcePort");
        var receiver = Profile("targetPort");
        var unknown = Profile("unknownPort");
        using var ssh = new SshClient(SshAuth.Create(sender, Read("secret"), out _));
        ssh.HostKeyReceived += (_, e) => e.CanTrust = "SHA256:" + e.FingerPrintSHA256 == Read("sourceKey");
        await ssh.ConnectAsync(CancellationToken.None);
        var queue = new TransferCoordinator();
        await using var from = new FileSession(sender, queue);
        await using var to = new FileSession(receiver, queue);
        await using var untrusted = new FileSession(unknown);
        await from.ConnectAsync(Read("secret"), (_, key) => key == Read("sourceKey"), default);
        await to.ConnectAsync(Read("secret"), (_, key) => key == Read("targetKey"), default);
        await untrusted.ConnectAsync(Read("secret"), (_, key) => key == Read("targetKey"), default);
        var source = (await from.ListAsync(true, "/data")).Entries.Single();
        var name = Read("name");
        DirectPlan Plan(string folder) => DirectTransfer.Prepare(sender, receiver, source, $"/{folder}/{name}");
        var sample = Plan("接收 目录");
        static void Require(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
        }
        static async Task Reject(Task operation, string expected)
        {
            try { await operation; }
            catch (IOException e) when (e.Message.Contains(expected)) { return; }
            throw new Exception("Should have rejected: " + expected);
        }

        foreach (var endpoint in new[] { sender, Profile("targetPort", host: "host;echo"),
                     Profile("targetPort", user: "user'bad"), Profile("targetPort", user: "-o"),
                     Profile("targetPort", kind: "ftp") })
        {
            try { DirectTransfer.Prepare(sender, endpoint, source, sample.Destination); }
            catch (InvalidOperationException) { continue; }
            throw new Exception("Unsafe direct endpoint accepted");
        }
        foreach (var entry in new[] { source with { IsLink = true }, source with { IsDirectory = true },
                     source with { Modified = null }, source with { Name = "*", Path = "/data/*" } })
        {
            try { DirectTransfer.Prepare(sender, receiver, entry, sample.Destination); }
            catch (InvalidOperationException) { continue; }
            throw new Exception("Unsafe direct source accepted");
        }
        await Reject(DirectTransfer.RunAsync(sample with { Source = source with { Size = 0 } },
            ssh, from, to, _ => { }, default), "已变化");
        await Reject(DirectTransfer.RunAsync(Plan("linked"), ssh, from, to, _ => { }, default), "链接");
        long bytes = 0;
        await DirectTransfer.RunAsync(sample, ssh, from, to, n => bytes = n, default);
        var result = Path.Combine(Read("target"), "接收 目录", name);
        Require(bytes == source.Size, "Direct byte count mismatch");
        Require(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(result))) == Read("sha"), "Content changed");
        Require((await from.ListAsync(true, "/data")).Entries.Single() == source, "Source changed");
        await Reject(DirectTransfer.RunAsync(sample, ssh, from, to, _ => { }, default), "不覆盖");
        await Reject(DirectTransfer.RunAsync(Plan("racing"), ssh, from, to, _ => { }, default), "不覆盖");
        Require(File.ReadAllText(Path.Combine(Read("target"), "racing", name)) == "keep-me", "Racing writer replaced");
        await Reject(DirectTransfer.RunAsync(Plan("truncated"), ssh, from, to, _ => { }, default), "大小不符");
        var plan = DirectTransfer.Prepare(sender, unknown, source, $"/untrusted/{name}");
        await Reject(DirectTransfer.RunAsync(plan, ssh, from, untrusted, _ => { }, default), "直传失败");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<TransferItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Changed += item =>
        {
            if (item.Bytes > 0 && item.Bytes < item.Total) started.TrySetResult();
            if (item.Status is "cancelled" or "completed" or "failed") finished.TrySetResult(item);
        };
        var slow = Plan("slow");
        var transfer = queue.EnqueueExternal(from, to, source.Path, slow.Destination, "direct",
            (report, ct) => DirectTransfer.RunAsync(slow, ssh, from, to, n => report(n, source.Size), ct));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await from.DisconnectAsync(interrupted: false).WaitAsync(TimeSpan.FromSeconds(15));
        var stopped = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(stopped.Id == transfer.Id && stopped.Status == "cancelled" && !stopped.CanResume &&
            stopped.Error == null && !from.IsConnected && to.IsConnected, "Disconnect failed: " + stopped.Error);
        foreach (var folder in new[] { "接收 目录", "racing", "truncated", "slow", "untrusted" })
        {
            var entries = (await to.ListAsync(true, "/" + folder)).Entries;
            Require(folder is "接收 目录" or "racing" ? entries is [{ Name: var present }] && present == name :
                entries.Length == 0, "Unexpected file in " + folder);
        }
        Console.WriteLine("PASS: OpenSSH direct SFTP, SHA-256, metadata-only source, conflict, changed source, " +
            "truncation, unknown host, queue disconnect cancellation, cleanup, endpoint and symlink checks");
    }
}

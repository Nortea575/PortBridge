using System.Net;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PortBridge;

internal sealed record DirectPlan(FileEntry Source, string Destination, string Host, int Port);

internal static class DirectTransfer
{
    public static DirectPlan Prepare(ServerProfile from, ServerProfile to, FileEntry source, string destination)
    {
        if (from.Kind != "ssh" || to.Kind != "ssh" || from.Id == to.Id ||
            (from.Port == to.Port && string.Equals(from.Host, to.Host, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("服务器直传需要两台不同的 SFTP 服务器。");
        if (source.IsDirectory || source.IsLink || source.Size < 0 || source.Modified == null)
            throw new InvalidOperationException("直传只支持可确定大小和修改时间的普通文件。");
        if (FilePaths.Normalize(true, source.Path) != source.Path || FilePaths.Name(true, source.Path) != source.Name)
            throw new InvalidOperationException("源路径与文件名不一致。");
        destination = FilePaths.Normalize(true, destination);
        _ = FilePaths.Name(true, destination);
        if (source.Path.IndexOfAny(['"', '*', '?', '[', ']', '{', '}']) >= 0 ||
            destination.IndexOfAny(['"', '*', '?', '[', ']', '{', '}']) >= 0)
            throw new InvalidOperationException("直传路径不能包含双引号、通配符、方括号或花括号。");

        static bool PlainName(string text) => text.Length > 0 && text[0] != '-' &&
            text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');
        var host = to.Host;
        if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 && !host.Contains('%'))
            host = $"[{ip}]";
        else if (!PlainName(host))
            throw new InvalidOperationException("直传目标请使用常规主机名或 IP 地址。");
        if (!PlainName(to.User) || to.Port is < 1 or > 65535)
            throw new InvalidOperationException("直传目标用户名或端口不受支持。");
        return new DirectPlan(source, destination, $"{to.User}@{host}", to.Port);
    }

    public static async Task RunAsync(DirectPlan plan, SshClient ssh, FileSession from, FileSession to,
        Action<long> progress, CancellationToken ct)
    {
        var parent = FilePaths.Parent(true, plan.Destination)!;
        var tag = ".portbridge-" + Guid.NewGuid().ToString("N");
        var marker = FilePaths.Child(true, parent, tag);
        var temp = marker + ".part";
        await VerifyAsync();
        progress(0);
        ct.ThrowIfCancellationRequested();
        await to.CreateDirectoryAsync(true, parent, tag);
        try
        {
            // cd requires the source's SFTP connection to see the same, freshly created target directory.
            await SendAsync(plan, ssh, marker, temp, to, progress, ct);
            var listing = await VerifyAsync();
            if (listing.Entries.SingleOrDefault(e => e.Path == temp) is not { IsLink: false, IsDirectory: false } staged ||
                staged.Size != plan.Source.Size)
                throw new IOException("直传临时文件大小不符，未提交目标。");
            await to.DeleteAsync(true, marker);
            ct.ThrowIfCancellationRequested();
            await to.RenameAsync(true, temp, FilePaths.Name(true, plan.Destination));
        }
        catch (Exception error)
        {
            try
            {
                var entries = (await CheckDirectoryAsync(to, parent, CancellationToken.None)).Entries;
                foreach (var entry in entries.Where(e => e.Path == marker || e.Path == temp))
                {
                    // A cancelled OpenSSH client may still have writes queued on a lock-holding target.
                    for (var attempt = 0; ; attempt++)
                    {
                        try { await to.DeleteAsync(true, entry.Path); break; }
                        catch (SftpException) when (entry.Path == temp && ct.IsCancellationRequested && attempt < 4)
                        {
                            await Task.Delay(200 << attempt);
                        }
                    }
                }
            }
            catch (Exception cleanup)
            {
                throw new IOException($"{error.Message} 请检查目标临时项 {marker} 和 {temp}，清理失败。{cleanup.Message}", error);
            }
            throw;
        }
        progress(plan.Source.Size);

        async Task<FileListing> VerifyAsync()
        {
            var source = await CheckDirectoryAsync(from, FilePaths.Parent(true, plan.Source.Path)!, ct);
            if (!source.Entries.Contains(plan.Source)) throw new IOException("源文件已变化，请重新预览。");
            var destination = await CheckDirectoryAsync(to, parent, ct);
            if (destination.Entries.Any(e => e.Path == plan.Destination))
                throw new IOException("直传不覆盖同名文件或目录，请更改目标后重新预览。");
            return destination;
        }
    }

    private static async Task<FileListing> CheckDirectoryAsync(FileSession session, string path, CancellationToken ct)
    {
        await session.ValidateDirectoryAsync(true, path, ct);
        return await session.ListAsync(true, path, ct);
    }

    private static async Task SendAsync(DirectPlan plan, SshClient ssh, string marker, string temp, FileSession to,
        Action<long> progress, CancellationToken ct)
    {
        // Both paths travel on stdin. Only validated endpoint characters and numbers enter the shell command.
        var mtime = new DateTimeOffset(plan.Source.Modified!.Value).ToUnixTimeSeconds();
        var command = "IFS= read -r src && [ -f \"$src\" ] && [ ! -L \"$src\" ] && " +
            $"[ \"$(stat -c %s:%Y -- \"$src\")\" = '{plan.Source.Size}:{mtime}' ] || exit 42\n" +
            "exec sftp -q -b - -oBatchMode=yes -oStrictHostKeyChecking=yes -oUpdateHostKeys=no -oForwardAgent=no " +
            "-oClearAllForwardings=yes -oPermitLocalCommand=no -oControlPath=none -oConnectTimeout=15 " +
            $"-oServerAliveInterval=15 -oServerAliveCountMax=3 -P {plan.Port} '{plan.Host}'";
        var input = $"{plan.Source.Path}\ncd \"{marker}\"\nput \"{plan.Source.Path}\" \"{temp}\"\n";
        using var remote = ssh.CreateCommand(command);
        var running = remote.ExecuteAsync(ct);
        try
        {
            using (var stream = remote.CreateInputStream())
                stream.Write(Encoding.UTF8.GetBytes(input));
            while (await Task.WhenAny(running, Task.Delay(1000)) != running)
            {
                if (ct.IsCancellationRequested) break;
                var listing = await to.ListAsync(true, FilePaths.Parent(true, temp)!);
                var file = listing.Entries.SingleOrDefault(e => e.Path == temp);
                if (file != null) progress(file.Size);
            }
        }
        catch
        {
            if (!running.IsCompleted && !ct.IsCancellationRequested) remote.CancelAsync();
            throw;
        }
        await running;
        ct.ThrowIfCancellationRequested();
        if (remote.ExitStatus == 42)
            throw new IOException("源端未通过文件检查，请核对 SSH 与 SFTP 路径、文件元数据以及 stat -c 支持。");
        if (remote.ExitStatus != 0)
            throw new IOException($"直传失败（退出码 {remote.ExitStatus}）。请核对源端 OpenSSH sftp、目标主机信任、免交互认证与目标目录权限。");
    }
}

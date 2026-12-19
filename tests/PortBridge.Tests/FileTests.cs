using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FluentFTP;
using Renci.SshNet;

namespace PortBridge;

internal static class FileTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static async Task Reject(Func<Task> action, string message)
    {
        try { await action(); }
        catch (Exception e) when (e is not (NullReferenceException or ObjectDisposedException or TimeoutException)) { return; }
        throw new Exception(message);
    }

    public static async Task Run()
    {
        var temp = Directory.CreateTempSubdirectory("PortBridge-files-");
        try
        {
            await using var files = new FileSession(new ServerProfile { Name = "Local" });
            var drives = await files.ListAsync(false, FilePaths.Drives);
            Check(drives.Entries.Any(d => d.Path == temp.Root.FullName), "Missing local drive");
            Check(FilePaths.Parent(false, temp.Root.FullName) == FilePaths.Drives, "Root should return to Drives");
            Check(FilePaths.Parent(true, "/") == null && FilePaths.Parent(true, "/tmp") == "/", "Bad SFTP parent");
            foreach (var bad in new[] { "..", ".", @"..\leak", "/leak", "CON.txt", "a.txt:leak", "key.", "LPT1" })
                await Reject(() => files.CreateDirectoryAsync(false, temp.FullName, bad), "Unsafe local name " + bad);
            await Reject(() => Task.FromResult(FilePaths.Normalize(true, "/tmp\r\nNOOP")), "FTP control characters");
            await Reject(() => Task.FromResult(FilePaths.Normalize(true, "/a/../b")), "Remote parent traversal");
            await files.CreateDirectoryAsync(false, temp.FullName, "新目录");
            await files.RenameAsync(false, Path.Combine(temp.FullName, "新目录"), "项目");
            var listing = await files.ListAsync(false, temp.FullName);
            var folder = listing.Entries.Single();
            Check(folder.Name == "项目" && folder.IsDirectory, "Directory listing/rename");
            var child = Path.Combine(folder.Path, "file.txt");
            await File.WriteAllTextAsync(child, "keep");
            await Reject(() => files.DeleteAsync(false, folder.Path), "Non-empty directory removed");
            Check(File.ReadAllText(child) == "keep", "Original content was lost");
            await files.DeleteAsync(false, child);
            await files.DeleteAsync(false, folder.Path);
            Check(!(await files.ListAsync(false, temp.FullName)).Entries.Any(), "Local delete");
            await Reject(() => files.ListAsync(true), "Remote access without a connection");
            await BrowsingAsync(files, temp);
            await LocalTransfersAsync(temp);
        }
        finally { temp.Delete(true); }
    }

    private static async Task BrowsingAsync(FileSession files, DirectoryInfo temp)
    {
        var folder = temp.CreateSubdirectory("文件列表");
        var child = folder.CreateSubdirectory("子目录");
        var hidden = Path.Combine(folder.FullName, "隐藏.txt");
        var dot = Path.Combine(folder.FullName, ".env");
        var regular = Path.Combine(folder.FullName, "文件 空格.txt");
        await File.WriteAllTextAsync(hidden, "hidden");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        await File.WriteAllTextAsync(dot, "");
        await File.WriteAllTextAsync(regular, "normal");
        var result = await files.ListAsync(false, folder.FullName, forDisplay: true);
        Check(result.Parent == temp.FullName && result.Entries.Length == 4 && result.Entries[0].Path == child.FullName,
            "Lost breadcrumb, directory order or files");
        Check(result.Entries.Where(x => x.Hidden).Select(x => x.Path).ToHashSet().SetEquals([hidden, dot]),
            "Windows hidden flags and dotfiles must both be available to the filter");
        Check((await files.ListAsync(false, child.FullName, forDisplay: true)).Entries.Length == 0, "Empty folder");
        await Reject(() => files.ListAsync(false, regular, forDisplay: true), "Listing error became an empty folder");
        var selection = FileStore.UploadSelection([regular, dot]);
        Check(selection.Path == folder.FullName && selection.Parent == temp.FullName &&
            selection.Entries is [{ Size: 6 }, { Size: 0 }] && selection.Entries[0].Path == regular &&
            selection.Entries[1].Path == dot, "Upload picker changed file order or included extra siblings");
        await Reject(() => Task.FromResult(FileStore.UploadSelection([child.FullName])), "Directory picked as a file");
        await Reject(() => Task.FromResult(FileStore.UploadSelection([regular, regular + ".gone"])), "Missing upload source");

        static FileEntry Remote(string name, bool display) =>
            FileEntry.Remote("/data", name, false, false, 1, null, display, "rw-r--r--", "0");
        string[] invalid = [@"bad\name", "bad\r\nname", "   ", "../elsewhere"];
        var mixed = invalid.Prepend(".config").Append("正常.txt").Select(name => Remote(name, true)).ToArray();
        Check(mixed[0].Hidden && mixed[^1].Path == "/data/正常.txt" && mixed[^1].Error == null &&
            mixed.Count(x => x.Error != null) == invalid.Length, "Invalid remote names hid valid rows");
        foreach (var name in invalid)
        {
            var row = Remote(name, true);
            Check(!row.Name.Any(char.IsControl), "Control characters in row label");
            await Reject(() => Task.FromResult(FilePaths.Normalize(true, row.Path)), "Placeholder used as remote path");
            await Reject(() => Task.FromResult(FilePaths.Normalize(false, row.Path)), "Placeholder used as local path");
            await Reject(() => Task.FromResult(Remote(name, false)), "Partial listing accepted for a transfer");
        }
        var json = JsonSerializer.SerializeToElement(mixed, MainForm.Wire);
        Check(json[0].GetProperty("hidden").GetBoolean() && json[0].GetProperty("owner").GetString() == "0" &&
            json[0].GetProperty("permissions").GetString() == "rw-r--r--" && json[1].GetProperty("error").GetString()?.Length > 0,
            "Missing display fields on WebView bridge");
        Console.WriteLine("PASS browser: local flags, multi-file selection, partial listing isolation, WebView metadata");
    }

    private static async Task<TransferItem> Wait(TransferCoordinator queue, TransferItem initial, string status = "completed")
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        TransferItem current;
        do
        {
            await Task.Delay(10, timeout.Token);
            current = queue.Transfers.Single(t => t.Id == initial.Id);
        } while (current.Status is "running" or "queued");
        Check(current.Status == status, $"{initial.Source} expected {status}, got {current.Status}: {current.Error}");
        return current;
    }

    private static async Task<TransferItem> PauseAsync(TransferCoordinator queue, FileSession? from, FileSession? to,
        string source, string folder, string conflict = "skip")
    {
        bool progress = false;
        void OnBytes(TransferItem item)
        {
            if (item.Status != "running" || item.Bytes <= 0 || item.Source != source || progress) return;
            progress = item.Speed > 0 && item.Eta >= 0;
            queue.Pause(item.Id);
        }
        queue.Changed += OnBytes;
        try
        {
            var paused = await Wait(queue, queue.Enqueue(from, to, source, folder, conflict), "paused");
            Check(progress && paused.CanResume && paused.Bytes > 0 && paused.Bytes < paused.Total,
                "No progress, ETA or partial file at pause");
            return paused;
        }
        finally { queue.Changed -= OnBytes; }
    }

    private static async Task LocalTransfersAsync(DirectoryInfo temp)
    {
        await using var local = new FileSession();
        var queue = new TransferCoordinator();
        var left = temp.CreateSubdirectory("A");
        var right = temp.CreateSubdirectory("B");
        var src = Path.Combine(left.FullName, "map.bin");
        var dest = Path.Combine(right.FullName, "map.bin");
        var contents = RandomNumberGenerator.GetBytes(1024 * 1024 + 123);
        await File.WriteAllBytesAsync(src, contents);
        await File.WriteAllTextAsync(dest, "original");
        var reserved = $".portbridge-{Guid.NewGuid():N}.part";
        await File.WriteAllTextAsync(Path.Combine(left.FullName, reserved), "skip me");
        var copied = await Wait(queue, queue.Enqueue(null, null, left.FullName, right.FullName));
        Check(!File.Exists(Path.Combine(copied.Destination, reserved)) &&
            File.ReadAllBytes(Path.Combine(copied.Destination, "map.bin")).SequenceEqual(contents), "Temporary file copied");
        await Wait(queue, queue.Enqueue(null, null, left.FullName, left.FullName), "failed");
        await Wait(queue, queue.Enqueue(null, null, src, left.FullName, "overwrite"), "failed");
        var changed = await PauseAsync(queue, null, null, src, right.FullName, "overwrite");
        await File.WriteAllTextAsync(src, "changed");
        var stale = await Wait(queue, queue.Resume(changed.Id, null, null), "failed");
        Check(!stale.CanResume && File.ReadAllText(dest) == "original", "Changed source replaced original");
        await File.WriteAllBytesAsync(src, contents);
        var damaged = await PauseAsync(queue, null, null, src, right.FullName, "overwrite");
        var part = Directory.EnumerateFiles(right.FullName, "*.part").Single();
        var partial = await File.ReadAllBytesAsync(part);
        partial[0] ^= 1;
        await File.WriteAllBytesAsync(part, partial);
        var tampered = await Wait(queue, queue.Resume(damaged.Id, null, null), "failed");
        Check(!tampered.CanResume && File.ReadAllText(dest) == "original" && !File.Exists(part), "Bad checkpoint accepted");
        var entry = (await local.ListAsync(false, left.FullName)).Entries.Single(e => e.Path == src);
        var existing = (await local.ListAsync(false, right.FullName)).Entries.Single(e => e.Path == dest);
        await File.WriteAllTextAsync(dest, "new content");
        await Wait(queue, queue.EnqueueVerified(null, null, entry, right.FullName, existing), "failed");
        Check(File.ReadAllText(dest) == "new content", "Stale sync overwrote a changed target");
        var current = (await local.ListAsync(false, right.FullName)).Entries.Single(e => e.Path == dest);
        var synced = await Wait(queue, queue.EnqueueVerified(null, null, entry, right.FullName, current));
        Check(synced.Mode == "sync" && File.ReadAllBytes(dest).SequenceEqual(contents) &&
            File.GetLastWriteTimeUtc(dest) == entry.Modified, "Verified sync did not preserve contents or mtime");
        var stopped = await PauseAsync(queue, null, null, src, right.FullName, "overwrite");
        await queue.StopAsync();
        await Wait(queue, stopped, "cancelled");
        Check(!queue.HasPending && !Directory.EnumerateFiles(right.FullName, "*.part").Any(), "Shutdown leaked local checkpoint");
        Console.WriteLine("PASS local relay: folders, path guards, no temporary copies, source/partial changes, verified sync and cleanup");
    }

    private sealed record Fixture(string Username, string Password, string Fingerprint, string Certificate,
        int SshPort, int FtpPort, int FtpsPort, int DeniedPort, int HttpPort, string SftpOnlyUser, int SftpOnlyPort,
        int ExpiredPort, string ExpiredCertificate);

    private sealed record CertificateCheck(SslPolicyErrors Errors, bool Matches, DateTime NotAfter, X509ChainStatusFlags Status);

    // Only the pinned test certificate's UntrustedRoot error can be waived. Never install test roots.
    private static Func<CertificateCheck?> TrustLoopback(FileSession session, string fingerprint)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var remote = typeof(FileSession).GetField("drive", flags)!.GetValue(session);
        var client = (FtpDrive)remote!;
        CertificateCheck? observed = null;
        client.ValidateCertificate += (_, e) =>
        {
            var leaf = e.Chain.ChainElements[0].Certificate;
            var pinned = string.Equals(leaf.GetCertHashString(HashAlgorithmName.SHA256), fingerprint, StringComparison.OrdinalIgnoreCase);
            var status = e.Chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (flags, item) => flags | item.Status);
            observed = new CertificateCheck(e.PolicyErrors, pinned, leaf.NotAfter.ToUniversalTime(), status);
            e.Accept = pinned && e.PolicyErrors is (SslPolicyErrors.RemoteCertificateChainErrors or SslPolicyErrors.None)
                && (status & ~X509ChainStatusFlags.UntrustedRoot) == X509ChainStatusFlags.NoError;
        };
        return () => observed;
    }

    private static async Task<TransferItem> Wait(FileSession session, TransferItem initial, string expected = "completed")
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        TransferItem current;
        do
        {
            await Task.Delay(15, timeout.Token);
            current = session.Transfers.Single(t => t.Id == initial.Id);
        } while (current.Status is "running" or "queued");
        Check(current.Status == expected, $"{initial.Source} expected {expected}, got {current.Status}: {current.Error}");
        Check(current.ProfileId == initial.ProfileId && current.SessionId == session.SessionId, "Transfer attribution changed");
        return current;
    }

    public static async Task IntegrationAsync(string fixturePath)
    {
        var fixture = JsonSerializer.Deserialize<Fixture>(File.ReadAllText(fixturePath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        ServerProfile Profile(string kind, int port) => new()
        {
            Name = kind, Host = "127.0.0.1", User = fixture.Username, Kind = kind, Port = port
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        bool Trust(string endpoint, string fingerprint) =>
            endpoint == "127.0.0.1:" + fixture.SshPort && fingerprint == fixture.Fingerprint;
        Task Connect(FileSession session) => session.ConnectAsync(fixture.Password, Trust, deadline.Token);
        await using (var rejected = new FileSession(Profile("ssh", fixture.SshPort)))
            await Reject(() => rejected.ConnectAsync(fixture.Password, (_, _) => false, deadline.Token), "Untrusted SFTP host");
        var restricted = Profile("ssh", fixture.SftpOnlyPort);
        restricted.User = fixture.SftpOnlyUser;
        bool TrustRestricted(string endpoint, string fingerprint) =>
            endpoint == "127.0.0.1:" + restricted.Port && fingerprint == fixture.Fingerprint;
        await using (var files = new FileSession(restricted))
        using (var tunnel = new TunnelSession { TerminalOutput = (_, _) => Task.CompletedTask })
        {
            await files.ConnectAsync(fixture.Password, TrustRestricted, deadline.Token);
            Check((await files.ListAsync(true)).Entries.Any(e => e.Name == "连接验证.txt"), "SFTP required a shell");
            var mixed = await files.ListAsync(true, "/兼容性", forDisplay: true);
            Check(mixed.Entries.Length == 2 &&
                mixed.Entries.Single(e => e.Name == @"bad\name.txt").Error != null &&
                mixed.Entries.Single(e => e.Name == "正常.txt") is
                    { Error: null, Size: 2, Permissions: "rw-r-----", Owner: "1001", Path: "/兼容性/正常.txt" },
                "SFTP partial listing lost valid metadata or exposed an unsafe name");
            await Reject(() => files.ListAsync(true, "/兼容性"), "SFTP partial listing used for strict operations");
            var destination = Directory.CreateTempSubdirectory("PortBridge-mixed-");
            try
            {
                var saved = await Wait(files, files.Enqueue(false, "/兼容性/正常.txt", destination.FullName));
                Check(saved.Bytes == 2 && File.ReadAllText(Path.Combine(destination.FullName, "正常.txt")) == "ok",
                    "Unrelated unsupported name blocked or changed an individual download");
                await Wait(files, files.Enqueue(false, "/兼容性", destination.FullName), "failed");
                Check(!Directory.Exists(Path.Combine(destination.FullName, "兼容性")), "Copied a partial directory");
                await Wait(files, files.Enqueue(true, saved.Destination, "/兼容性"), "failed");
            }
            finally { destination.Delete(true); }
            Console.WriteLine("PASS SFTP browser: isolated bad name, UID, permissions, single download and strict directory checks");
            await tunnel.ConnectAsync(restricted, fixture.Password, TrustRestricted, deadline.Token);
            var rule = new PortRule { TargetPort = fixture.HttpPort };
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                rule.LocalPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            tunnel.StartForwards([rule], deadline.Token);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
            Check(await http.GetStringAsync(rule.BrowserUrl()) == "PORTBRIDGE_OK", "Restricted user could not forward HTTP");
            try
            {
                await tunnel.OpenTerminalAsync("denied", 80, 24, deadline.Token).WaitAsync(TimeSpan.FromSeconds(10));
                throw new Exception("SFTP-only user opened an interactive shell");
            }
            catch (Renci.SshNet.Common.SshException e) when (e.Message.Contains("shell", StringComparison.OrdinalIgnoreCase)) { }
            Check(tunnel.IsConnected && tunnel.TerminalIds.Length == 0 && tunnel.IsForwarding(rule.Id)
                && await http.GetStringAsync(rule.BrowserUrl()) == "PORTBRIDGE_OK", "Shell denial interrupted an active forward");
            Check(files.IsConnected && (await files.ListAsync(true)).Entries.Any(e => e.Name == "连接验证.txt"),
                "Shell denial interrupted the independent SFTP connection");
            Console.WriteLine("PASS SFTP-only: direct listing, shell refused, HTTP forward and SFTP still live");
        }
        await using (var rejected = new FileSession(Profile("ftps", fixture.FtpPort)))
            await Reject(() => Connect(rejected), "Explicit FTPS fell back to FTP");
        await using (var rejected = new FileSession(Profile("ftps", fixture.FtpsPort)))
            await Reject(() => Connect(rejected), "Self-signed certificate accepted");
        await using (var rejected = new FileSession(Profile("ftps", fixture.ExpiredPort)))
            await Reject(() => Connect(rejected), "Expired certificate accepted");
        await using (var rejected = new FileSession(Profile("ftps", fixture.ExpiredPort)))
        {
            var validation = TrustLoopback(rejected, fixture.ExpiredCertificate);
            await Reject(() => Connect(rejected), "Pinned but expired certificate accepted");
            var observed = validation();
            Check(observed is { Matches: true, Errors: SslPolicyErrors.RemoteCertificateChainErrors }
                && observed.NotAfter < DateTime.UtcNow
                && (observed.Status & ~X509ChainStatusFlags.UntrustedRoot) == X509ChainStatusFlags.NotTimeValid,
                "FTPS rejection was not attributable to the expired certificate");
            Console.WriteLine("PASS FTPS: expired certificate refused, pin matched, NotAfter elapsed, NotTimeValid");
        }
        await using (var rejected = new FileSession(Profile("ftps", fixture.DeniedPort)))
        {
            TrustLoopback(rejected, fixture.Certificate);
            await Reject(() => Connect(rejected), "Unprotected FTPS data channel accepted");
        }
        var wrongName = Profile("ftps", fixture.FtpsPort);
        wrongName.Host = "localhost";
        await using (var rejected = new FileSession(wrongName))
        {
            var policy = TrustLoopback(rejected, fixture.Certificate);
            await Reject(() => Connect(rejected), "Certificate name mismatch accepted");
            Check(policy()?.Errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) == true, "Hostname was not checked");
        }

        var temp = Directory.CreateTempSubdirectory("PortBridge-protocols-");
        try
        {
            var readOnlyProfile = Profile("ftp", fixture.FtpPort);
            readOnlyProfile.User = "readonly";
            await using (var readOnly = new FileSession(readOnlyProfile))
            {
                await Connect(readOnly);
                var local = Path.Combine(temp.FullName, "permission.txt");
                await File.WriteAllTextAsync(local, "test");
                await Wait(readOnly, readOnly.Enqueue(true, local, "/"), "failed");
                Check(File.ReadAllText(local) == "test", "Permission failure changed local data");
            }

            await Task.WhenAll(new[] { Profile("ssh", fixture.SshPort), Profile("ftp", fixture.FtpPort),
                Profile("ftps", fixture.FtpsPort) }.Select(async profile =>
            {
                var queue = new TransferCoordinator();
                await using var session = new FileSession(profile, queue);
                if (profile.Kind == "ftps") TrustLoopback(session, fixture.Certificate);
                await Connect(session);
                var parent = temp.CreateSubdirectory(profile.Kind);
                var source = parent.CreateSubdirectory("上传");
                source.CreateSubdirectory("空目录");
                var binary = Path.Combine(source.FullName, "数据.bin");
                var content = RandomNumberGenerator.GetBytes(1024 * 1024 + 37);
                await File.WriteAllBytesAsync(binary, content);
                await File.WriteAllBytesAsync(Path.Combine(source.FullName, "空.txt"), []);
                string root = "/" + profile.Id;
                await session.CreateDirectoryAsync(true, "/", profile.Id);
                var uploaded = await Wait(session, session.Enqueue(true, source.FullName, root));
                Check(uploaded.Total == content.Length && uploaded.Bytes == uploaded.Total, "Incorrect byte total");
                await session.RenameAsync(true, uploaded.Destination, "已上传");
                var remote = root + "/已上传";
                await Reject(() => session.DeleteAsync(true, remote), "Non-empty remote folder removed");
                Check((await session.ListAsync(true, remote)).Entries.Length == 3, "Remote children missing");
                var display = await session.ListAsync(true, remote, forDisplay: true);
                var row = display.Entries.Single(e => e.Name == "数据.bin");
                Check(display.Parent == root && row.Size == content.Length && row.Error == null, "Display listing incomplete");
                if (profile.Kind == "ssh")
                    Check(row.Permissions?.Length == 9 && (row.Owner == null || int.TryParse(row.Owner, out _)), "SFTP metadata");
                else Check(row.Permissions == null && row.Owner == null, "Unsupported FTP metadata was invented");
                await session.CreateDirectoryAsync(true, root, ".hidden");
                Check((await session.ListAsync(true, root, forDisplay: true)).Entries.Any(e => e.Name == ".hidden" && e.Hidden),
                    "Missing remote hidden folder for " + profile.Kind);
                await session.DeleteAsync(true, root + "/.hidden");
                var saved = await Wait(session, session.Enqueue(false, remote, parent.FullName));
                var output = Path.Combine(saved.Destination, "数据.bin");
                Check(SHA256.HashData(File.ReadAllBytes(output)).SequenceEqual(SHA256.HashData(content)), "Round-trip hash mismatch");
                Check(Directory.Exists(Path.Combine(saved.Destination, "空目录")) &&
                    new FileInfo(Path.Combine(saved.Destination, "空.txt")).Length == 0, "Empty file/folder lost");
                await File.WriteAllTextAsync(output, "original");
                File.Delete(Path.Combine(saved.Destination, "空.txt"));
                await Wait(session, session.Enqueue(false, remote, parent.FullName));
                Check(File.ReadAllText(output) == "original" && File.Exists(Path.Combine(saved.Destination, "空.txt")),
                    "Resuming a partially copied directory must skip existing files and restore missing ones");
                var cancellationSource = remote + "/数据.bin";
                void CancelDownload(TransferItem item)
                {
                    if (item.Source == cancellationSource && item.Status == "running" && item.Bytes > 0) session.Cancel(item.Id);
                }
                session.Changed += CancelDownload;
                var interrupted = await Wait(session, session.Enqueue(false, cancellationSource, saved.Destination, "overwrite"), "cancelled");
                session.Changed -= CancelDownload;
                Check(session.IsConnected, $"{profile.Kind} dropped on cancellation: {interrupted.Error}");
                Check(File.ReadAllText(output) == "original" && !Directory.EnumerateFiles(saved.Destination, "*.part").Any(),
                    "Interrupted download must preserve original and remove partial copy");
                await Wait(session, session.Enqueue(false, remote + "/数据.bin", saved.Destination), "skipped");
                var renamed = await Wait(session, session.Enqueue(false, remote + "/数据.bin", saved.Destination, "rename"));
                Check(renamed.Destination != output && File.ReadAllText(output) == "original", "Conflict policy lost original");
                await Wait(session, session.Enqueue(false, remote + "/数据.bin", saved.Destination, "overwrite"));
                Check(File.ReadAllBytes(output).SequenceEqual(content), "Local replacement failed");
                await File.WriteAllTextAsync(binary, "replacement");
                // The Windows FTP fixture refuses RNTO over an existing file, while SFTP supports POSIX rename.
                var canReplace = profile.Kind == "ssh";
                var replacement = await Wait(session, session.Enqueue(true, binary, remote, "overwrite"),
                    canReplace ? "completed" : "failed");
                await Wait(session, session.Enqueue(false, remote + "/数据.bin", saved.Destination, "overwrite"));
                if (canReplace) Check(File.ReadAllText(output) == "replacement", "Remote replacement failed");
                else
                {
                    Check(replacement.Error!.Contains("另存") && File.ReadAllBytes(output).SequenceEqual(content),
                        "Failed RNTO must preserve the original and offer save-as");
                    var alternative = await Wait(session, session.Enqueue(true, binary, remote, "rename"));
                    Check(alternative.Destination != replacement.Destination, "Remote save-as overwrote the original");
                    await session.DeleteAsync(true, alternative.Destination);
                }
                var missing = Path.Combine(parent.FullName, "retry.txt");
                var failed = await Wait(session, session.Enqueue(true, missing, root), "failed");
                await File.WriteAllTextAsync(missing, "retry");
                await Wait(session, session.Retry(failed.Id));
                await session.DeleteAsync(true, root + "/retry.txt");
                await session.DeleteAsync(true, remote + "/空目录");
                var large = Path.Combine(parent.FullName, "cancel.bin");
                using (var fill = File.Create(large)) fill.SetLength(16 * 1024 * 1024);
                void CancelUpload(TransferItem t)
                {
                    if (t.Source == large && t.Status == "running" && t.Bytes > 0)
                        session.Cancel(t.Id);
                }
                session.Changed += CancelUpload;
                var first = session.Enqueue(true, large, root);
                var queued = session.Enqueue(true, missing, root);
                session.Cancel(queued.Id);
                await Wait(session, queued, "cancelled");
                var cancelled = await Wait(session, first, "cancelled");
                session.Changed -= CancelUpload;
                Check(!(await session.ListAsync(true, root)).Entries.Any(e => e.Name.EndsWith(".part") ||
                    e.Name is "cancel.bin" or "retry.txt"), $"Cancellation left an orphan for {profile.Kind}. {cancelled.Error}");
                Check(!session.HasPending, "Queue did not finish");
                if (profile.Kind == "ssh")
                {
                    await Wait(session, session.Enqueue(true, large, root));
                    var savedFile = Path.Combine(saved.Destination, "cancel.bin");
                    await File.WriteAllTextAsync(savedFile, "keep");
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    var sftp = typeof(FileSession).GetField("drive", flags)!.GetValue(session);
                    var transport = (SftpClient)typeof(SftpDrive).GetField("client", flags)!.GetValue(sftp)!;
                    session.Changed += t =>
                    {
                        if (!t.Upload && t.Status == "running" && t.Bytes > 0) transport.Disconnect();
                    };
                    var dropped = await Wait(session, session.Enqueue(false, root + "/cancel.bin", saved.Destination, "overwrite"), "failed");
                    Check(!session.IsConnected && File.ReadAllText(savedFile) == "keep" && dropped.CanResume
                        && Directory.EnumerateFiles(saved.Destination, "*.part").Count() == 1,
                        "Lost connection changed the original or discarded the resumable partial file");
                    await session.DisconnectAsync(interrupted: true);
                    await using var reconnected = new FileSession(profile, queue);
                    await Connect(reconnected);
                    var resumed = queue.Resume(dropped.Id, reconnected, null);
                    Check(resumed.Bytes == dropped.Bytes && resumed.Bytes > 0 && resumed.SessionId != dropped.SessionId,
                        "A resumed transfer must rebind and retain progress");
                    await Wait(reconnected, resumed);
                    Check(File.ReadAllBytes(savedFile).SequenceEqual(File.ReadAllBytes(large))
                        && !Directory.EnumerateFiles(saved.Destination, "*.part").Any(), "Resume left an incomplete download");
                    Console.WriteLine($"PASS SFTP real transport loss: retained and resumed {dropped.Bytes} bytes, original protected");
                }
                else
                {
                    var shuttingDown = session.Enqueue(true, large, root);
                    var waiting = session.Enqueue(true, missing, root);
                    await Task.WhenAll(session.DisposeAsync().AsTask(), session.DisposeAsync().AsTask());
                    await Wait(session, shuttingDown, "cancelled");
                    await Wait(session, waiting, "cancelled");
                }
                Console.WriteLine($"PASS {profile.Kind}: directory, SHA256, conflict, retry, cancellation, disconnect");
            }));
            await RelaysAsync(fixture, temp.CreateSubdirectory("relay"), deadline.Token);
        }
        finally { temp.Delete(true); }
    }

    private static async Task RelaysAsync(Fixture fixture, DirectoryInfo temp, CancellationToken token)
    {
        ServerProfile Profile(string kind, int port) => new()
        {
            Name = kind, Host = "127.0.0.1", Port = port, Kind = kind,
            User = port == fixture.SftpOnlyPort ? fixture.SftpOnlyUser : fixture.Username
        };
        var queue = new TransferCoordinator();
        var profileB = Profile("ssh", fixture.SftpOnlyPort);
        await using var a = new FileSession(Profile("ssh", fixture.SshPort), queue);
        await using var b = new FileSession(profileB, queue);
        await using var ftp = new FileSession(Profile("ftp", fixture.FtpPort), queue);
        await using var ftps = new FileSession(Profile("ftps", fixture.FtpsPort), queue);
        TrustLoopback(ftps, fixture.Certificate);
        Task Connect(FileSession server) => server.ConnectAsync(fixture.Password,
            (endpoint, fp) => fp == fixture.Fingerprint && (endpoint == "127.0.0.1:" + fixture.SshPort ||
                endpoint == "127.0.0.1:" + fixture.SftpOnlyPort), token);
        await Task.WhenAll(Connect(a), Connect(b), Connect(ftp), Connect(ftps));
        var seed = temp.CreateSubdirectory("目录");
        seed.CreateSubdirectory("空目录");
        var content = RandomNumberGenerator.GetBytes(1024 * 384 + 17);
        var file = Path.Combine(seed.FullName, "原件.bin");
        await File.WriteAllBytesAsync(file, content, token);
        var root = "/relay-" + a.ProfileId;
        await a.CreateDirectoryAsync(true, "/", root[1..]);
        var source = (await Wait(queue, queue.Enqueue(null, a, seed.FullName, root))).Destination;
        var remoteFile = source + "/原件.bin";
        var digest = SHA256.HashData(content);
        async Task Verify(FileSession owner, string path)
        {
            var saved = await Wait(queue, queue.Enqueue(owner, null, path, temp.FullName, "overwrite"));
            Check(SHA256.HashData(File.ReadAllBytes(saved.Destination)).SequenceEqual(digest), "Relay hash mismatch " + path);
        }

        await b.CreateDirectoryAsync(true, root, "B");
        var forward = queue.Enqueue(a, b, source, root + "/B");
        var reverse = queue.Enqueue(b, a, remoteFile, root);
        Check(a.Transfers.Any(t => t.Id == forward.Id) && b.Transfers.Any(t => t.Id == forward.Id)
            && queue.Transfers.Count(t => t.Id == forward.Id) == 1, "Relay has duplicate or missing owners");
        var pair = await Task.WhenAll(Wait(queue, forward), Wait(queue, reverse));
        Check((await b.ListAsync(true, pair[0].Destination)).Entries.Any(e => e.IsDirectory && e.Name == "空目录"),
            "Empty directory missing from SFTP to SFTP copy");
        await Verify(b, pair[0].Destination + "/原件.bin");
        await Verify(a, pair[1].Destination);

        await a.CreateDirectoryAsync(true, root, "same-host");
        var same = await Wait(queue, queue.Enqueue(a, a, remoteFile, root + "/same-host"));
        await Verify(a, same.Destination);
        await Wait(queue, queue.Enqueue(a, a, source, source), "failed");
        Console.WriteLine("PASS SFTP A to B and B to A: shared IDs, no deadlock, recursive copy and same host");

        var routes = new (FileSession From, FileSession To, string Name)[]
        {
            (a, ftp, "sftp-ftp"), (ftp, a, "ftp-sftp"), (a, ftps, "sftp-ftps"),
            (ftps, a, "ftps-sftp"), (ftp, ftps, "ftp-ftps"), (ftps, ftp, "ftps-ftp")
        };
        foreach (var (from, to, name) in routes)
        {
            await to.CreateDirectoryAsync(true, root, name);
            var target = root + "/" + name;
            var paused = await PauseAsync(queue, from, to, remoteFile, target);
            var checkpoint = (await to.ListAsync(true, target)).Entries.Single();
            Check(FilePaths.IsTemporary(checkpoint.Name) && checkpoint.Size == paused.Bytes &&
                paused.FromSessionId == from.SessionId && paused.ToSessionId == to.SessionId,
                "Invalid remote partial file " + name);
            await Reject(() => Task.FromResult(queue.Resume(paused.Id, to, from)), "Wrong endpoint accepted on resume");
            var completed = await Wait(queue, queue.Resume(paused.Id, from, to));
            Check(completed.Bytes == content.Length && completed.Id == paused.Id &&
                (await to.ListAsync(true, target)).Entries.Single().Name == "原件.bin", "Resume left a partial " + name);
            await Verify(to, completed.Destination);
            Console.WriteLine($"PASS {name}: {paused.Bytes}/{completed.Bytes} checkpoint, resumed with same ID, SHA256");
        }

        var pending = await PauseAsync(queue, a, b, remoteFile, root + "/B");
        await b.DisposeAsync();
        await using var reconnected = new FileSession(profileB, queue);
        await Connect(reconnected);
        await Reject(() => Task.FromResult(queue.Resume(pending.Id, a, ftp)), "Changed target accepted on resume");
        var resumed = queue.Resume(pending.Id, a, reconnected);
        Check(resumed.ToSessionId != b.SessionId && resumed.Id == pending.Id, "Target did not rebind");
        await Wait(queue, resumed);
        await Verify(reconnected, resumed.Destination);

        var targetFolder = root + "/B";
        var pausedCancel = await PauseAsync(queue, a, reconnected, remoteFile, targetFolder, "overwrite");
        queue.Cancel(pausedCancel.Id, reconnected);
        await Wait(queue, pausedCancel, "cancelled");
        Check(!(await reconnected.ListAsync(true, targetFolder)).Entries.Any(e => FilePaths.IsTemporary(e.Name)),
            "Cancelled pause left a remote partial file");
        await Verify(reconnected, pausedCancel.Destination);

        var slow = queue.Enqueue(a, reconnected, "/慢速传输.bin", targetFolder);
        while (queue.Transfers.Single(t => t.Id == slow.Id).Bytes == 0)
        {
            Check(queue.Transfers.Single(t => t.Id == slow.Id).Status is "queued" or "running", "Slow transfer failed early");
            await Task.Delay(15, token);
        }
        await Task.WhenAll(a.ListAsync(true), reconnected.ListAsync(true, targetFolder)).WaitAsync(TimeSpan.FromSeconds(5));
        Check(queue.Transfers.Single(t => t.Id == slow.Id).Status == "running", "Browser was blocked by data transfer");
        await reconnected.DisposeAsync();
        await Wait(queue, slow, "cancelled");
        Check(a.IsConnected && !(await a.ListAsync(true, targetFolder)).Entries.Any(e => FilePaths.IsTemporary(e.Name) ||
            e.Name == "慢速传输.bin"), "Destination disconnect leaked a temporary file or stopped the source");
        await Verify(a, remoteFile);
        await using var cleanup = new FileSession(profileB, queue);
        await Connect(cleanup);
        var abandoned = await PauseAsync(queue, a, cleanup, remoteFile, targetFolder, "overwrite");
        await cleanup.DisposeAsync();
        await using var reopened = new FileSession(profileB, queue);
        await Connect(reopened);
        Check(queue.Transfers.Single(t => t.Id == abandoned.Id).Status == "paused", "Reconnection auto-resumed a transfer");
        await queue.StopAsync();
        await Wait(queue, abandoned, "cancelled");
        Check(!(await reopened.ListAsync(true, targetFolder)).Entries.Any(e => FilePaths.IsTemporary(e.Name)),
            "Closing with a reconnected target leaked a remote partial");
        Console.WriteLine("PASS relay: target reconnect, pause cancellation, parallel browsing, destination disconnect and exit cleanup");
    }
}

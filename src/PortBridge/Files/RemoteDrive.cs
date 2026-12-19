using FluentFTP;
using Renci.SshNet;
using Renci.SshNet.Sftp;
using System.Globalization;
using System.Net;

namespace PortBridge;

internal interface IRemoteDrive : IDisposable
{
    bool Connected { get; }
    string Home { get; }
    string Fingerprint { get; }
    Task ConnectAsync(string secret, Func<string, string, bool> trust, CancellationToken ct);
    Task<IRemoteDrive> DuplicateAsync(CancellationToken ct);
    Task<List<FileEntry>> ListAsync(string path, CancellationToken ct, bool forDisplay = false, string? onlyName = null);
    Task CreateAsync(string path, CancellationToken ct);
    Task DeleteAsync(string path, bool directory, CancellationToken ct);
    Task RenameAsync(string path, string destination, bool replace, CancellationToken ct);
    Task StreamAsync(string path, bool write, long offset, Func<Stream, Task> use, CancellationToken ct);
    Task SetModifiedAsync(string path, DateTime modified, CancellationToken ct);
    Task<long> SizeAsync(string path, CancellationToken ct);
}

internal sealed class SftpDrive(ServerProfile profile) : IRemoteDrive
{
    private SftpClient client = null!;
    private PrivateKeyFile? key;
    public bool Connected => client?.IsConnected == true;
    public string Home => client.WorkingDirectory;
    public string Fingerprint { get; private set; } = "";

    public Task ConnectAsync(string secret, Func<string, string, bool> trust, CancellationToken ct) =>
        ConnectAsync(SshAuth.Create(profile, secret, out key), trust, ct);

    private async Task ConnectAsync(ConnectionInfo connection, Func<string, string, bool> trust, CancellationToken ct)
    {
        client = new SftpClient(connection)
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20),
            OperationTimeout = TimeSpan.FromSeconds(30)
        };
        client.HostKeyReceived += (_, e) =>
        {
            Fingerprint = "SHA256:" + e.FingerPrintSHA256;
            e.CanTrust = !ct.IsCancellationRequested && trust($"{profile.Host}:{profile.Port}", Fingerprint);
        };
        await client.ConnectAsync(ct);
    }

    public async Task<IRemoteDrive> DuplicateAsync(CancellationToken ct)
    {
        var copy = new SftpDrive(profile);
        try
        {
            await copy.ConnectAsync(client.ConnectionInfo, (_, key) => key == Fingerprint, ct);
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }

    private static string Permissions(SftpFileAttributes a) => new([
        a.OwnerCanRead ? 'r' : '-', a.OwnerCanWrite ? 'w' : '-',
        a.IsUIDBitSet ? (a.OwnerCanExecute ? 's' : 'S') : (a.OwnerCanExecute ? 'x' : '-'),
        a.GroupCanRead ? 'r' : '-', a.GroupCanWrite ? 'w' : '-',
        a.IsGroupIDBitSet ? (a.GroupCanExecute ? 's' : 'S') : (a.GroupCanExecute ? 'x' : '-'),
        a.OthersCanRead ? 'r' : '-', a.OthersCanWrite ? 'w' : '-',
        a.IsStickyBitSet ? (a.OthersCanExecute ? 't' : 'T') : (a.OthersCanExecute ? 'x' : '-')
    ]);

    public async Task<List<FileEntry>> ListAsync(string path, CancellationToken ct, bool forDisplay = false, string? onlyName = null)
    {
        var entries = new List<FileEntry>();
        await foreach (var item in client.ListDirectoryAsync(path, ct))
        {
            if (item.Name is "." or ".." || onlyName != null && item.Name != onlyName) continue;
            entries.Add(FileEntry.Remote(path, item.Name,
                item.IsDirectory, item.IsSymbolicLink || !(item.IsRegularFile || item.IsDirectory),
                item.IsDirectory ? 0 : item.Length, item.LastWriteTimeUtc, forDisplay,
                forDisplay ? Permissions(item.Attributes) : null,
                forDisplay && item.UserId >= 0 ? item.UserId.ToString(CultureInfo.InvariantCulture) : null));
        }
        return entries;
    }

    public Task CreateAsync(string path, CancellationToken ct) => client.CreateDirectoryAsync(path, ct);

    public Task DeleteAsync(string path, bool directory, CancellationToken ct) =>
        directory ? client.DeleteDirectoryAsync(path, ct) : client.DeleteFileAsync(path, ct);

    public Task RenameAsync(string path, string destination, bool replace, CancellationToken ct)
    {
        if (!replace) return client.RenameFileAsync(path, destination, ct);
        // The POSIX rename extension replaces atomically. Never unlink the old file as a fallback.
        ct.ThrowIfCancellationRequested();
        client.RenameFile(path, destination, isPosix: true);
        return Task.CompletedTask;
    }

    public async Task StreamAsync(string path, bool write, long offset, Func<Stream, Task> use, CancellationToken ct)
    {
        await using var file = await client.OpenAsync(path, write && offset == 0 ? FileMode.CreateNew : FileMode.Open,
            write ? FileAccess.Write : FileAccess.Read, ct);
        if (offset > 0) file.Seek(offset, SeekOrigin.Begin);
        await use(file);
    }

    public Task SetModifiedAsync(string path, DateTime modified, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        client.SetLastWriteTimeUtc(path, modified);
        return Task.CompletedTask;
    }

    public async Task<long> SizeAsync(string path, CancellationToken ct) => (await client.GetAttributesAsync(path, ct)).Size;

    public void Dispose()
    {
        try { client?.Dispose(); }
        finally { key?.Dispose(); }
    }
}

internal sealed class FtpDrive(ServerProfile profile) : IRemoteDrive
{
    internal event FtpSslValidation? ValidateCertificate;
    private readonly AsyncFtpClient client = new(profile.Host, profile.Port, new FtpConfig
    {
        EncryptionMode = profile.Kind == "ftps" ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None,
        DataConnectionEncryption = profile.Kind == "ftps",
        DataConnectionType = FtpDataConnectionType.AutoPassive,
        TimeConversion = FtpDate.UTC,
        ValidateAnyCertificate = false,
        ConnectTimeout = 15000,
        DataConnectionConnectTimeout = 15000,
        DataConnectionReadTimeout = 30000,
        ReadTimeout = 30000
    });
    public bool Connected => client.IsConnected;
    public string Home { get; private set; } = "/";
    public string Fingerprint => "";

    public async Task ConnectAsync(string secret, Func<string, string, bool> trust, CancellationToken ct)
    {
        profile.ValidateConnection();
        if (profile.User.Any(char.IsControl) || secret.Any(char.IsControl))
            throw new InvalidOperationException("FTP 用户名和密码中不能包含控制字符。");
        client.Credentials = new NetworkCredential(profile.User, secret);
        await ConnectAsync(ct);
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        if (ValidateCertificate != null) client.ValidateCertificate += ValidateCertificate;
        await client.Connect(ct);
        if (profile.Kind == "ftps" && !client.IsEncrypted)
            throw new InvalidOperationException("服务器未建立加密连接。");
        Home = await client.GetWorkingDirectory(ct);
    }

    public async Task<IRemoteDrive> DuplicateAsync(CancellationToken ct)
    {
        // FluentFTP disposes its Clone() after a data stream closes. A whole transfer needs multiple streams.
        var copy = new FtpDrive(profile);
        copy.client.Credentials = client.Credentials;
        copy.ValidateCertificate = ValidateCertificate;
        try { await copy.ConnectAsync(ct); return copy; }
        catch { copy.Dispose(); throw; }
    }

    public async Task<List<FileEntry>> ListAsync(string path, CancellationToken ct, bool forDisplay = false, string? onlyName = null)
    {
        if (!await client.DirectoryExists(path, ct)) throw new DirectoryNotFoundException("无法访问远程目录 " + path);
        var entries = new List<FileEntry>();
        foreach (var item in await client.GetListing(path, FtpListOption.AllFiles, ct))
        {
            if (item.Name is "." or ".." || onlyName != null && item.Name != onlyName) continue;
            var directory = item.Type == FtpObjectType.Directory;
            entries.Add(FileEntry.Remote(path, item.Name,
                directory, item.Type == FtpObjectType.Link, directory ? 0 : item.Size,
                item.Modified == DateTime.MinValue ? null : item.Modified, forDisplay));
        }
        return entries;
    }

    public async Task CreateAsync(string path, CancellationToken ct)
    {
        if (!await client.CreateDirectory(path, false, ct))
            throw new IOException("无法创建目录 " + path);
    }

    public async Task DeleteAsync(string path, bool directory, CancellationToken ct)
    {
        if (!directory)
        {
            await client.DeleteFile(path, ct);
            return;
        }
        // FluentFTP.DeleteDirectory is recursive. RMD only removes an empty directory.
        var result = await client.Execute("RMD " + path, ct);
        if (!result.Success) throw new IOException(result.Message);
    }

    public async Task RenameAsync(string path, string destination, bool replace, CancellationToken ct)
    {
        if (!replace && await client.FileExists(destination, ct)) throw new IOException("目标文件已存在。");
        await client.Rename(path, destination, ct);
    }

    public Task SetModifiedAsync(string path, DateTime modified, CancellationToken ct)
    {
        if (!client.HasFeature(FtpCapability.MFMT))
            throw new NotSupportedException("FTP 服务器不支持 MFMT。");
        return client.SetModifiedTime(path, modified, ct);
    }

    public async Task StreamAsync(string path, bool write, long offset, Func<Stream, Task> use, CancellationToken ct)
    {
        var data = !write ? await client.OpenRead(path, FtpDataType.Binary, offset, false, ct)
            : offset > 0 ? await client.OpenAppend(path, FtpDataType.Binary, offset, ct)
            : await client.OpenWrite(path, FtpDataType.Binary, false, ct);
        bool finished = false;
        try { await use(data); finished = true; }
        finally
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            FtpReply reply;
            if (!write && !finished)
            {
                // ABOR must precede FTPS data shutdown. RETR may have just completed (226) or be aborted (426).
                client.Config.StaleDataCheck = false;
                try
                {
                    reply = await client.Execute("ABOR", timeout.Token);
                    if (reply.Code is "426" or "226" or "250") reply = await client.GetReply(timeout.Token);
                }
                finally
                {
                    client.Config.StaleDataCheck = true;
                    data.Dispose();
                }
            }
            else
            {
                data.Dispose();
                reply = await client.GetReply(timeout.Token);
            }
            if (!reply.Success) throw new IOException(reply.Message);
        }
    }

    public async Task<long> SizeAsync(string path, CancellationToken ct)
    {
        var size = await client.GetFileSize(path, -1, ct);
        if (size >= 0) return size;
        var entries = await ListAsync(FilePaths.Parent(true, path)!, ct);
        return entries.Single(e => e.Path == path).Size;
    }

    public void Dispose() => client.Dispose();
}

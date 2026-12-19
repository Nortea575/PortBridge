using System.Text.Json.Serialization;

namespace PortBridge;

internal sealed record FileListing(string Path, string? Parent, FileEntry[] Entries);
internal sealed record FileEntry(string Name, string Path, bool IsDirectory, bool IsLink, long Size, DateTime? Modified)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Permissions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Owner { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Hidden { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Error { get; init; }

    // An unavailable row has no usable filesystem path, even if sent back as a command.
    public static FileEntry Unavailable(string name, bool directory, string reason)
    {
        var label = string.IsNullOrWhiteSpace(name) ? "（空白名称）" :
            string.Concat(name.Select(c => char.IsControl(c) ? '\uFFFD' : c));
        return new FileEntry(label, "::unavailable:" + name, directory, false, -1, null)
        {
            Error = reason, Hidden = name.StartsWith('.')
        };
    }

    public static FileEntry Remote(string parent, string name, bool directory, bool link, long size,
        DateTime? modified, bool forDisplay, string? permissions = null, string? owner = null)
    {
        try
        {
            return new FileEntry(name, FilePaths.Child(true, parent, name), directory, link, size, modified)
            {
                Permissions = permissions, Owner = owner, Hidden = forDisplay && name.StartsWith('.')
            };
        }
        catch (IOException error) when (forDisplay)
        {
            return Unavailable(name, directory, error.Message);
        }
    }
}

internal static class FilePaths
{
    public const string Drives = "::drives";

    public static bool IsTemporary(string name) => name.StartsWith(".portbridge-", StringComparison.OrdinalIgnoreCase)
        && (name.Length == 44 || name.Length == 49 && name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
        && Guid.TryParseExact(name.AsSpan(12, 32), "N", out _);

    public static string Normalize(bool remote, string path)
    {
        if (remote)
        {
            if (!path.StartsWith('/') || path.Contains('\\') || path.Any(char.IsControl))
                throw new IOException("请使用以 / 开头的远程路径。");
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(p => p is "." or "..")) throw new IOException("请使用完整路径。");
            return "/" + string.Join('/', parts);
        }
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/') ||
            path.AsSpan(2).Contains(':') || path.Any(char.IsControl))
            throw new IOException("请选择本机驱动器中的绝对路径。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static string? Parent(bool remote, string path)
    {
        if (!remote) return Path.GetDirectoryName(path) ?? Drives;
        if (path == "/") return null;
        return path[..Math.Max(1, path.LastIndexOf('/'))];
    }

    public static string Child(bool remote, string parent, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl))
            throw new IOException("文件名无效或包含路径分隔符。");
        if (remote) return parent == "/" ? "/" + name : parent + "/" + name;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (name.EndsWith(' ') || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3])))
            throw new IOException($"Windows 不支持此名称 {name}，请重命名。");
        return Path.Combine(parent, name);
    }

    public static string Name(bool remote, string path)
    {
        if (Parent(remote, path) is null or Drives) throw new IOException("不能对根目录执行此操作。");
        return remote ? path[(path.LastIndexOf('/') + 1)..] : Path.GetFileName(path);
    }
}

internal sealed record FileIdentity(string ProfileId, string Kind, string Host, int Port, string User, string Fingerprint);

internal sealed class FileSession(ServerProfile? profile = null, TransferCoordinator? transfers = null) : IAsyncDisposable
{
    private readonly TransferCoordinator queue = transfers ?? new();
    private readonly IRemoteDrive? drive = profile == null ? null :
        profile.Kind == "ssh" ? new SftpDrive(profile) : new FtpDrive(profile);
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim control = new(1, 1);
    private Task? closing;
    private volatile bool disconnecting;
    public string SessionId { get; } = profile == null ? "" : Guid.NewGuid().ToString("N");
    public string ProfileId => profile?.Id ?? "";
    public bool IsConnected => !lifetime.IsCancellationRequested && drive?.Connected == true;
    internal Task TransferTail { get; set; } = Task.CompletedTask;
    internal FileIdentity Identity { get; private set; } = null!;
    internal bool AcceptsTransfers => !disconnecting && IsConnected;
    internal Task<IRemoteDrive> OpenTransferAsync(CancellationToken ct) => drive!.DuplicateAsync(ct);

    public event Action<TransferItem>? Changed;
    internal void Publish(TransferItem item) => Changed?.Invoke(item);
    public TransferItem[] Transfers => queue.ForSession(SessionId);
    public bool HasPending => queue.PendingFor(SessionId);
    public TransferItem Enqueue(bool upload, string source, string destinationDirectory, string conflict = "skip") =>
        queue.Enqueue(upload ? null : this, upload ? this : null, source, destinationDirectory, conflict);
    public void Cancel(string id) => queue.Cancel(id);
    public TransferItem Retry(string id)
    {
        var item = Transfers.Single(i => i.Id == id);
        return queue.Retry(id, item.FromSessionId == SessionId ? this : null, item.ToSessionId == SessionId ? this : null);
    }

    public Task ConnectAsync(string secret, Func<string, string, bool> trustHost, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
            await control.WaitAsync(linked.Token);
            try
            {
                await drive!.ConnectAsync(secret, trustHost, linked.Token);
                Identity = new(ProfileId, profile!.Kind, profile.Host.ToLowerInvariant(), profile.Port, profile.User, drive.Fingerprint);
                queue.Attach(this);
            }
            finally { control.Release(); }
        });

    private Task<T> AccessAsync<T>(bool remote, Func<FileStore, CancellationToken, Task<T>> operation,
        CancellationToken token = default) => Task.Run(async () =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, token);
        var ct = linked.Token;
        ct.ThrowIfCancellationRequested();
        if (!remote) return await operation(new FileStore(null), ct);
        await control.WaitAsync(ct);
        try
        {
            if (!IsConnected) throw new IOException("文件会话已断开，请重新连接。");
            return await operation(new FileStore(drive), ct);
        }
        finally { control.Release(); }
    });

    // Transfers and sync use strict enumeration. Only the browser can request partial results.
    public Task<FileListing> ListAsync(bool remote, string path = "", CancellationToken token = default, bool forDisplay = false) =>
        AccessAsync(remote, async (store, ct) =>
        {
            if (!remote && path == FilePaths.Drives)
                return new FileListing(path, null, DriveInfo.GetDrives()
                    .Select(d => new FileEntry(d.Name, d.Name, true, false, 0, null)).ToArray());
            if (path == "") path = remote ? drive!.Home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            path = FilePaths.Normalize(remote, path);
            var entries = await store.ListAsync(path, ct, forDisplay);
            return new FileListing(path, FilePaths.Parent(remote, path), entries
                .OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
        }, token);

    public Task ValidateDirectoryAsync(bool remote, string path, CancellationToken token = default) =>
        AccessAsync(remote, async (store, ct) =>
        {
            await store.ValidateDirectoryAsync(FilePaths.Normalize(remote, path), ct);
            return true;
        }, token);

    public Task CreateDirectoryAsync(bool remote, string parent, string name) =>
        AccessAsync(remote, async (store, ct) =>
        {
            var path = FilePaths.Child(remote, FilePaths.Normalize(remote, parent), name);
            if (await store.FindAsync(path, ct) != null) throw new IOException("同名文件或目录已存在。");
            await store.CreateAsync(path, ct);
            return true;
        });

    public Task RenameAsync(bool remote, string path, string name) =>
        AccessAsync(remote, async (store, ct) =>
        {
            path = FilePaths.Normalize(remote, path);
            var item = await store.EntryAsync(path, ct);
            var destination = FilePaths.Child(remote, FilePaths.Parent(remote, path)!, name);
            if (await store.FindAsync(destination, ct) != null) throw new IOException("目标名称已存在。");
            if (remote) await drive!.RenameAsync(path, destination, false, ct);
            else if (item.IsDirectory) Directory.Move(path, destination);
            else File.Move(path, destination);
            return true;
        });

    public Task DeleteAsync(bool remote, string path) =>
        AccessAsync(remote, async (store, ct) =>
        {
            path = FilePaths.Normalize(remote, path);
            var item = await store.EntryAsync(path, ct);
            if (remote) await drive!.DeleteAsync(path, item.IsDirectory, ct);
            else if (item.IsDirectory) Directory.Delete(path, recursive: false);
            else File.Delete(path);
            return true;
        });

    public ValueTask DisposeAsync() => new(DisconnectAsync(interrupted: false));

    internal Task RemoveTemporaryAsync(string path) =>
        AccessAsync(true, async (store, ct) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await store.RemoveTemporaryAsync(path, timeout.Token);
            return true;
        });

    public Task DisconnectAsync(bool interrupted)
    {
        lock (control)
        {
            disconnecting = true;
            return closing ??= CloseAsync(interrupted);
        }
    }

    private async Task CloseAsync(bool interrupted)
    {
        await queue.DetachAsync(this, interrupted).ConfigureAwait(false);
        await lifetime.CancelAsync().ConfigureAwait(false);
        await control.WaitAsync().ConfigureAwait(false);
        try
        {
            if (drive != null) await Task.Run(drive.Dispose).ConfigureAwait(false);
        }
        finally
        {
            control.Release();
            control.Dispose();
            lifetime.Dispose();
        }
    }
}

namespace PortBridge;

// A browsing connection and a transfer connection use the same path and entry rules.
internal sealed class FileStore(IRemoteDrive? drive, string? downloadPath = null)
{
    public bool Remote => drive != null;
    public StringComparer Names => Remote ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    public async Task<List<FileEntry>> ListAsync(string path, CancellationToken ct, bool forDisplay = false)
    {
        if (drive != null) return await drive.ListAsync(path, ct, forDisplay);
        var entries = new List<FileEntry>();
        foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            try { entries.Add(LocalEntry(item, forDisplay)); }
            catch (Exception e) when (forDisplay && e is (IOException or UnauthorizedAccessException))
            {
                entries.Add(FileEntry.Unavailable(item.Name, item is DirectoryInfo, e.Message));
            }
        }
        return entries;
    }

    private static FileEntry LocalEntry(FileSystemInfo item, bool forDisplay)
    {
        var attributes = item.Attributes;
        if (attributes == (FileAttributes)(-1)) throw new FileNotFoundException("项目已不存在。", item.FullName);
        var link = attributes.HasFlag(FileAttributes.ReparsePoint);
        var directory = attributes.HasFlag(FileAttributes.Directory);
        return new FileEntry(item.Name, item.FullName, directory, link,
            item is FileInfo file && !link && !directory ? file.Length : 0, item.LastWriteTimeUtc)
        {
            Hidden = forDisplay && (attributes.HasFlag(FileAttributes.Hidden) || item.Name.StartsWith('.'))
        };
    }

    public static FileListing UploadSelection(string[] paths)
    {
        if (paths.Length == 0) throw new IOException("请选择要上传的文件。");
        var entries = paths.Select(path =>
        {
            var file = new FileInfo(FilePaths.Normalize(false, path));
            var entry = LocalEntry(file, forDisplay: true);
            if (entry.IsDirectory || entry.IsLink)
                throw new IOException("请选择普通文件 " + entry.Path);
            return entry;
        }).ToArray();
        var parent = Path.GetDirectoryName(entries[0].Path)!;
        return new FileListing(parent, FilePaths.Parent(false, parent), entries);
    }

    public async Task<FileEntry?> FindAsync(string path, CancellationToken ct)
    {
        var name = FilePaths.Name(Remote, path);
        var parent = FilePaths.Parent(Remote, path)!;
        // Recheck the same raw file on every read. Unrelated, unrepresentable siblings are
        // irrelevant to this lookup, but directory walks and all destination checks stay strict.
        if (drive != null && path == downloadPath)
        {
            var entry = (await drive.ListAsync(parent, ct, onlyName: name)).SingleOrDefault();
            if (entry == null) return null;
            if (entry.Error != null || entry.Name != name || entry.Path != path)
                throw new IOException("远程文件信息与所选路径不一致。");
            if (!entry.IsDirectory) return entry;
        }
        var entries = await ListAsync(parent, ct);
        return entries.FirstOrDefault(e => Names.Equals(e.Name, name));
    }

    public async Task<FileEntry> EntryAsync(string path, CancellationToken ct)
    {
        var entry = await FindAsync(path, ct) ?? throw new FileNotFoundException("找不到文件或目录 " + path);
        if (entry.IsLink) throw new IOException("不处理符号链接或特殊文件 " + path);
        return entry;
    }

    public async Task ValidateDirectoryAsync(string path, CancellationToken ct)
    {
        var parents = new Stack<string>();
        while (FilePaths.Parent(Remote, path) is { } parent && parent != FilePaths.Drives)
        {
            parents.Push(path);
            path = parent;
        }
        foreach (var directory in parents)
        {
            ct.ThrowIfCancellationRequested();
            if (drive == null)
            {
                var attrs = File.GetAttributes(directory);
                if (!attrs.HasFlag(FileAttributes.Directory) || attrs.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("请选择不含链接的目录 " + directory);
            }
            else if (!(await EntryAsync(directory, ct)).IsDirectory)
                throw new IOException("不是目录 " + directory);
        }
    }

    public async Task CreateAsync(string path, CancellationToken ct)
    {
        if (drive == null) Directory.CreateDirectory(path);
        else await drive.CreateAsync(path, ct);
    }

    public async Task<long> SizeAsync(string path, CancellationToken ct) =>
        drive == null ? new FileInfo(path).Length : await drive.SizeAsync(path, ct);

    public async Task StreamAsync(string path, bool write, long offset, Func<Stream, Task> use, CancellationToken ct)
    {
        if (drive != null)
        {
            await drive.StreamAsync(path, write, offset, use, ct);
            return;
        }
        await using var file = new FileStream(path, write && offset == 0 ? FileMode.CreateNew : FileMode.Open,
            write ? FileAccess.Write : FileAccess.Read, write ? FileShare.None : FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (offset > 0) file.Seek(offset, SeekOrigin.Begin);
        await use(file);
    }

    public async Task SetModifiedAsync(string path, DateTime modified, CancellationToken ct)
    {
        if (drive == null) File.SetLastWriteTimeUtc(path, modified);
        else await drive.SetModifiedAsync(path, modified, ct);
    }

    public async Task CommitAsync(string temporary, string destination, bool replace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (drive == null) File.Move(temporary, destination, replace);
        else
        {
            try { await drive.RenameAsync(temporary, destination, replace, ct); }
            catch (Exception e) when (replace && e is not OperationCanceledException)
            {
                throw new IOException("远程替换失败，请另存。" + e.Message, e);
            }
        }
    }

    public async Task RemoveTemporaryAsync(string path, CancellationToken ct)
    {
        await ValidateDirectoryAsync(FilePaths.Parent(Remote, path)!, ct);
        var entry = await FindAsync(path, ct);
        if (entry == null) return;
        if (entry.IsDirectory || entry.IsLink) throw new IOException("临时文件类型已变化。");
        if (drive == null) File.Delete(path);
        else await drive.DeleteAsync(path, false, ct);
    }
}

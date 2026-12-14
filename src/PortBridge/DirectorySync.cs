namespace PortBridge;

internal sealed record SyncChange(string Path, string Action, FileEntry Source, string Parent, FileEntry? Existing);

internal static class DirectorySync
{
    public static async Task<SyncChange[]> CompareAsync(FileSide from, FileSide to, string source, string destination,
        CancellationToken token = default)
    {
        source = FilePaths.Normalize(from.Remote, source);
        destination = FilePaths.Normalize(to.Remote, destination);
        if (from.Remote == to.Remote && (!from.Remote ||
            string.Equals(from.Profile!.Host, to.Profile!.Host, StringComparison.OrdinalIgnoreCase)
            && from.Profile.Port == to.Profile.Port))
        {
            var comparison = from.Remote ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var separator = from.Remote ? '/' : '\\';
            var a = source.TrimEnd(separator) + separator;
            var b = destination.TrimEnd(separator) + separator;
            if (a.StartsWith(b, comparison) || b.StartsWith(a, comparison))
                throw new IOException("请选择互不包含的两个目录。");
        }

        await from.Files.ValidateDirectoryAsync(from.Remote, source, token);
        await to.Files.ValidateDirectoryAsync(to.Remote, destination, token);
        var changes = new List<SyncChange>();
        var directories = new Queue<(string Source, string Target, string Prefix, bool Exists)>();
        directories.Enqueue((source, destination, "", true));
        var names = to.Remote ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        while (directories.TryDequeue(out var folder))
        {
            token.ThrowIfCancellationRequested();
            var sources = (await from.Files.ListAsync(from.Remote, folder.Source, token)).Entries
                .Where(e => !FilePaths.IsTemporary(e.Name)).ToArray();
            var targets = folder.Exists
                ? (await to.Files.ListAsync(to.Remote, folder.Target, token)).Entries.ToDictionary(x => x.Name, names)
                : new Dictionary<string, FileEntry>(names);
            var duplicates = sources.GroupBy(x => x.Name, names).Where(g => g.Count() > 1).Select(x => x.Key).ToHashSet(names);
            foreach (var item in sources.OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var relative = folder.Prefix + item.Name;
                targets.TryGetValue(item.Name, out var existing);
                string action;
                if (item.IsLink || existing?.IsLink == true || duplicates.Contains(item.Name) ||
                    existing != null && existing.IsDirectory != item.IsDirectory)
                    action = "conflict";
                else
                {
                    string child;
                    try { child = FilePaths.Child(to.Remote, folder.Target, item.Name); }
                    catch (IOException) when (!to.Remote)
                    {
                        changes.Add(new(relative, "conflict", item, folder.Target, existing));
                        continue;
                    }
                    if (item.IsDirectory)
                    {
                        directories.Enqueue((item.Path, existing?.Path ?? child, relative + "/", existing != null));
                        if (existing != null) continue;
                        action = "mkdir";
                    }
                    else if (existing == null) action = "add";
                    else if (existing.Size == item.Size && existing.Modified is { } old && item.Modified is { } current
                        && old.Ticks / TimeSpan.TicksPerSecond == current.Ticks / TimeSpan.TicksPerSecond)
                        action = "skip";
                    else action = "update";
                }
                changes.Add(new(relative, action, item, folder.Target, existing));
            }
        }
        return changes.ToArray();
    }
}

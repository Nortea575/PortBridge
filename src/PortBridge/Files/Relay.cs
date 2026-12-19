using System.Security.Cryptography;

namespace PortBridge;

internal sealed partial class TransferCoordinator
{
    private sealed record Step(FileEntry Source, string Destination, FileEntry? Existing);

    private sealed class TransferPlan
    {
        public readonly List<Step> Steps = [];
        public long Total, Completed;
        public int Next;
        public Checkpoint? Partial;
        public long Bytes => Completed + (Partial?.Length ?? 0);
    }

    private sealed class Checkpoint(string path)
    {
        public readonly string Path = path;
        public bool Created, Committing;
        public long Length;
        public byte[]? Digest;
        public int SampleLength;
        public byte[]? Sample;
    }

    private static void CheckConnections(Job job, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (job.From?.IsConnected == false || job.To?.IsConnected == false)
            throw new IOException("文件连接已中断。");
    }

    private async Task<bool> RelayAsync(Job job, CancellationToken ct)
    {
        CheckConnections(job, ct);
        using var input = job.From == null ? null : await job.From.OpenTransferAsync(ct);
        using var output = job.To == null ? null : await job.To.OpenTransferAsync(ct);
        var download = input != null && output == null && job.Item.Mode == "relay" ? job.Item.Source : null;
        var source = new FileStore(input, download);
        var target = new FileStore(output);
        var parent = FilePaths.Parent(source.Remote, job.Item.Source)!;
        await source.ValidateDirectoryAsync(parent, ct);
        await target.ValidateDirectoryAsync(job.Folder, ct);

        if (job.Plan == null)
        {
            var entry = await source.EntryAsync(job.Item.Source, ct);
            if (FilePaths.IsTemporary(entry.Name)) throw new InvalidDataException("不能传输正在使用的断点文件。");
            var siblings = (await target.ListAsync(job.Folder, ct)).ToDictionary(e => e.Name, target.Names);
            if (job.ExpectedSource != null && (entry != job.ExpectedSource || entry.IsDirectory ||
                siblings.GetValueOrDefault(entry.Name) != job.ExpectedDestination))
                throw new InvalidDataException("文件已变化，请重新预览同步。");

            bool same = job.SourceId == null ? job.TargetId == null :
                job.TargetId != null && job.SourceId with { ProfileId = job.TargetId.ProfileId } == job.TargetId;
            if (same)
            {
                var separator = target.Remote ? "/" : @"\";
                var comparison = target.Remote ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                if ((target.Names.Equals(entry.Path, job.Item.Destination) && job.Conflict != "rename") ||
                    job.Item.Destination.StartsWith(entry.Path + separator, comparison))
                    throw new InvalidDataException("请选择与源不同且不在源目录内的目标位置。");
            }

            var plan = new TransferPlan();
            await PlanAsync(plan, job, source, target, entry, job.Folder, siblings, true, ct);
            job.Plan = plan;
            Publish(job, job.Item with { Total = plan.Total });
        }

        var work = job.Plan;
        while (work.Next < work.Steps.Count)
        {
            var step = work.Steps[work.Next];
            CheckConnections(job, ct);
            await source.ValidateDirectoryAsync(FilePaths.Parent(source.Remote, step.Source.Path)!, ct);
            await target.ValidateDirectoryAsync(FilePaths.Parent(target.Remote, step.Destination)!, ct);
            if (step.Source.IsDirectory)
            {
                if (!(await source.EntryAsync(step.Source.Path, ct)).IsDirectory ||
                    await target.FindAsync(step.Destination, ct) != null)
                    throw new InvalidDataException("目录已变化，请重新选择 " + step.Source.Path);
                await target.CreateAsync(step.Destination, ct);
            }
            else
            {
                await VerifyAsync(step, source, target, ct);
                await CopyFileAsync(job, step, source, target, ct);
                work.Completed += step.Source.Size;
                work.Partial = null;
                Report(job, work.Completed, work.Total, true);
            }
            work.Next++;
        }
        return work.Steps.Count > 0;
    }

    private async Task PlanAsync(TransferPlan plan, Job job, FileStore source, FileStore target,
        FileEntry entry, string folder, Dictionary<string, FileEntry> siblings, bool top, CancellationToken ct)
    {
        CheckConnections(job, ct);
        if (entry.IsLink) throw new IOException("不处理符号链接或特殊文件 " + entry.Path);
        var name = entry.Name;
        if (siblings.TryGetValue(name, out var existing))
        {
            if (job.Conflict == "skip" && (!entry.IsDirectory || !existing.IsDirectory || existing.IsLink)) return;
            if (job.Conflict == "rename")
            {
                var extension = entry.IsDirectory ? "" : Path.GetExtension(name);
                var stem = name[..^extension.Length];
                int number = 1;
                do { name = $"{stem} ({number++}){extension}"; } while (siblings.ContainsKey(name));
                existing = null;
            }
            else if (existing.IsLink || existing.IsDirectory != entry.IsDirectory)
                throw new IOException("目标为链接或文件类型不同，请另存 " + existing.Path);
        }
        var destination = FilePaths.Child(target.Remote, folder, name);
        if (top && destination != job.Item.Destination) Publish(job, job.Item with { Destination = destination });
        if (entry.IsDirectory)
        {
            if (existing == null) plan.Steps.Add(new Step(entry, destination, null));
            var contents = existing == null ? new Dictionary<string, FileEntry>(target.Names) :
                (await target.ListAsync(destination, ct)).ToDictionary(e => e.Name, target.Names);
            var children = (await source.ListAsync(entry.Path, ct)).Where(c => !FilePaths.IsTemporary(c.Name)).ToList();
            if (!target.Remote && job.Conflict != "rename" && children.Select(c => c.Name).Distinct(target.Names).Count() != children.Count)
                throw new IOException("Windows 无法区分同目录下的大小写重名项，请选择另存。");
            foreach (var child in children)
                await PlanAsync(plan, job, source, target, child, destination, contents, false, ct);
        }
        else
        {
            if (entry.Size < 0) entry = entry with { Size = await source.SizeAsync(entry.Path, ct) };
            if (entry.Size < 0) throw new IOException("无法读取文件大小 " + entry.Path);
            plan.Total += entry.Size;
            plan.Steps.Add(new Step(entry, destination, existing));
        }
        siblings[name] = entry with { Name = name, Path = destination };
    }

    private static async Task VerifyAsync(Step step, FileStore source, FileStore target, CancellationToken ct)
    {
        var current = await source.FindAsync(step.Source.Path, ct);
        if (current is { IsLink: false, IsDirectory: false, Size: < 0 })
            current = current with { Size = await source.SizeAsync(current.Path, ct) };
        if (current != step.Source) throw new InvalidDataException("源文件已变化，请重新传输 " + step.Source.Path);
        if (await target.FindAsync(step.Destination, ct) != step.Existing)
            throw new InvalidDataException("目标已变化，未覆盖 " + step.Destination);
    }

    private async Task CopyFileAsync(Job job, Step step, FileStore source, FileStore target, CancellationToken ct)
    {
        var plan = job.Plan!;
        var folder = FilePaths.Parent(target.Remote, step.Destination)!;
        var part = plan.Partial ??= new Checkpoint(FilePaths.Child(target.Remote, folder, $".portbridge-{Guid.NewGuid():N}.part"));
        var buffer = new byte[65536];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        if (part.Length > 0)
        {
            var saved = await target.FindAsync(part.Path, ct);
            if (saved is not { IsLink: false, IsDirectory: false } ||
                await target.SizeAsync(part.Path, ct) != part.Length)
                throw new InvalidDataException("断点文件缺失或长度已变化，请重新传输。");
            await target.StreamAsync(part.Path, false, 0, async stream =>
            {
                while (true)
                {
                    CheckConnections(job, ct);
                    var count = await stream.ReadAsync(buffer, CancellationToken.None);
                    if (count == 0) break;
                    hash.AppendData(buffer, 0, count);
                }
            }, ct);
            if (!hash.GetCurrentHash().AsSpan().SequenceEqual(part.Digest))
                throw new InvalidDataException("断点文件内容已变化，请重新传输。");
        }
        else if (part.Created)
        {
            await target.RemoveTemporaryAsync(part.Path, ct);
            part.Created = false;
        }

        await source.StreamAsync(step.Source.Path, false, part.Length - part.SampleLength, async reader =>
        {
            if (part.Length > 0)
            {
                await reader.ReadExactlyAsync(buffer.AsMemory(0, part.SampleLength), CancellationToken.None);
                if (!SHA256.HashData(buffer.AsSpan(0, part.SampleLength)).AsSpan().SequenceEqual(part.Sample))
                    throw new InvalidDataException("源文件断点内容已变化，请重新传输。");
            }
            if (part.Length > 0 && part.Length == step.Source.Size) return;
            await target.StreamAsync(part.Path, true, part.Length, async writer =>
            {
                part.Created = true;
                try
                {
                    while (true)
                    {
                        // Finish each block before observing cancellation so FTP can acknowledge the partial file.
                        CheckConnections(job, ct);
                        var count = await reader.ReadAsync(buffer, CancellationToken.None);
                        if (count == 0) break;
                        if (part.Length + count > step.Source.Size) throw new InvalidDataException("源文件长度已变化。");
                        await writer.WriteAsync(buffer.AsMemory(0, count), CancellationToken.None);
                        hash.AppendData(buffer, 0, count);
                        part.SampleLength = Math.Min(count, 4096);
                        part.Sample = SHA256.HashData(buffer.AsSpan(count - part.SampleLength, part.SampleLength));
                        part.Length += count;
                        Report(job, plan.Bytes, plan.Total);
                    }
                    await writer.FlushAsync(CancellationToken.None);
                }
                finally { part.Digest = hash.GetCurrentHash(); }
            }, ct);
        }, ct);

        CheckConnections(job, ct);
        var received = await target.SizeAsync(part.Path, ct);
        if (received != step.Source.Size || received != part.Length)
            throw new InvalidDataException($"传输长度不符，应为 {step.Source.Size} 字节，实际为 {received} 字节。");
        if (step.Source.Modified is { } modified)
        {
            try { await target.SetModifiedAsync(part.Path, modified, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                job.Warning = "已传输，但未能保留修改时间。" + e.Message;
            }
        }
        await target.ValidateDirectoryAsync(folder, ct);
        await VerifyAsync(step, source, target, ct);
        CheckConnections(job, ct);
        part.Committing = true;
        await target.CommitAsync(part.Path, step.Destination, step.Existing != null, ct);
    }
}

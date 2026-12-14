namespace PortBridge;

internal static class SyncTests
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("PortBridge-diff-");
        try
        {
            var source = root.CreateSubdirectory("来源").FullName;
            var target = root.CreateSubdirectory("目标").FullName;
            var changed = Path.Combine(source, "变更.txt");
            var original = Path.Combine(target, "变更.txt");
            var extra = Path.Combine(target, "保留.txt");
            File.WriteAllText(changed, "source");
            File.WriteAllText(Path.Combine(source, $".portbridge-{Guid.NewGuid():N}.part"), "temporary");
            File.WriteAllText(original, "old");
            File.WriteAllText(extra, "target only");
            var same = Path.Combine(source, "相同.dat");
            File.WriteAllText(same, "same");
            File.Copy(same, Path.Combine(target, "相同.dat"));
            Directory.CreateDirectory(Path.Combine(source, "空目录"));
            var nested = Directory.CreateDirectory(Path.Combine(source, "子目录"));
            File.WriteAllText(Path.Combine(nested.FullName, "新增.txt"), "hello");
            File.WriteAllText(Path.Combine(source, "同名"), "conflict");
            Directory.CreateDirectory(Path.Combine(target, "同名"));

            await using var local = new FileSession();
            var side = new FileSide(local, null);
            var changes = await DirectorySync.CompareAsync(side, side, source, target);
            if (changes.Length != 6 || changes.Single(x => x.Path == "子目录/新增.txt").Action != "add"
                || changes.Single(x => x.Path == "相同.dat").Action != "skip"
                || changes.Single(x => x.Path == "变更.txt").Action != "update"
                || changes.Single(x => x.Path == "同名").Action != "conflict"
                || changes.Count(x => x.Action == "mkdir") != 2)
                throw new Exception("Incorrect directory diff");
            if (File.ReadAllText(original) != "old" || File.ReadAllText(extra) != "target only" ||
                Directory.Exists(Path.Combine(target, "子目录"))) throw new Exception("Preview changed destination");
            File.AppendAllText(original, " changed by someone else");
            if ((await DirectorySync.CompareAsync(side, side, source, target)).SequenceEqual(changes))
                throw new Exception("Stale directory diff");
            try
            {
                await DirectorySync.CompareAsync(side, side, source, nested.FullName);
                throw new Exception("Nested sync accepted");
            }
            catch (IOException) { }
            Console.WriteLine("PASS: read-only directory diff, nested additions, empty folders, conflict, unchanged, stale and overlapping paths.");
        }
        finally { root.Delete(recursive: true); }
    }
}

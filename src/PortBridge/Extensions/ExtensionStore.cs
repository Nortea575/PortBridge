using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PortBridge;

internal sealed record ExtensionManifest(int SchemaVersion, string Id, string Name, string Version,
    string MinHostVersion, string Description, string Entry)
{
    internal void Validate()
    {
        if (SchemaVersion != 1 || !Regex.IsMatch(Id ?? "", @"\A[a-z][a-z0-9-]{0,47}\z") ||
            Regex.IsMatch(Id!, @"\A(con|prn|aux|nul|com[0-9]|lpt[0-9])\z") ||
            string.IsNullOrWhiteSpace(Name) || Name.Length > 60 || Name.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(Description) || Description.Length > 400 || Description.Any(char.IsControl) ||
            !IsVersion(Version) || !IsVersion(MinHostVersion) ||
            !Regex.IsMatch(Entry ?? "", @"\Aworker/[a-zA-Z0-9][a-zA-Z0-9._-]*\.exe\z"))
            throw new InvalidDataException("拓展清单无效，或需要更新版本的 PortBridge。");
    }

    private static bool IsVersion(string value) => System.Version.TryParse(value, out var parsed) &&
        parsed.Build >= 0 && parsed.Revision == -1 && value == parsed.ToString();
}

internal sealed record MarketItem(ExtensionManifest Manifest, ReleaseAsset Package);
internal sealed class ExtensionStore
{
    internal const string CatalogName = "PortBridge-extensions.json";
    private const long MaxArchive = 256L << 20;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Listing(ExtensionManifest Manifest, string Asset, long Size, string Sha256);
    private sealed record Catalog(int SchemaVersion, Listing[] Extensions);
    private readonly string root;
    private readonly Version hostVersion;
    internal readonly Dictionary<string, ExtensionManifest> Installed = new();
    internal readonly List<string> Warnings = [];

    internal ExtensionStore(string directory, Version version)
    {
        root = Path.Combine(directory, "Extensions");
        hostVersion = version;
        if (!Directory.Exists(root)) return;
        foreach (var path in Directory.GetDirectories(root))
        {
            var id = Path.GetFileName(path);
            if (id.StartsWith('.')) continue;
            try
            {
                using var stream = File.OpenRead(Path.Combine(path, "extension.json"));
                var manifest = ReadManifest(stream);
                if (manifest.Id != id) throw new InvalidDataException("目录与拓展标识不一致。");
                CheckFiles(path, manifest);
                Installed.Add(id, manifest);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                Warnings.Add($"无法加载 {id}。{e.Message}");
            }
        }
    }

    internal string Folder(ExtensionManifest manifest) => Path.Combine(root, manifest.Id);
    internal bool Compatible(ExtensionManifest manifest) => hostVersion >= Version.Parse(manifest.MinHostVersion);

    internal static Dictionary<string, MarketItem> ReadCatalog(Stream stream, StableRelease release)
    {
        var catalog = JsonSerializer.Deserialize<Catalog>(stream, Json);
        if (catalog is not { SchemaVersion: 1, Extensions: not null })
            throw new InvalidDataException("不支持此拓展目录格式。");
        var result = new Dictionary<string, MarketItem>();
        foreach (var item in catalog.Extensions)
        {
            var m = item?.Manifest ?? throw new InvalidDataException("拓展目录缺少清单。");
            m.Validate();
            if (item!.Asset != $"PortBridge-{m.Id}-{m.Version}-win-x64.zip" ||
                !release.Assets.TryGetValue(item.Asset, out var asset) ||
                asset.Size > MaxArchive || asset.Size != item.Size || asset.Sha256 != item.Sha256 ||
                !result.TryAdd(m.Id, new MarketItem(m, asset)))
                throw new InvalidDataException($"{m.Name} 的发布文件与拓展目录不匹配，请刷新后重试。");
        }
        return result;
    }

    private static ExtensionManifest ReadManifest(Stream stream)
    {
        var m = JsonSerializer.Deserialize<ExtensionManifest>(stream, Json)
            ?? throw new InvalidDataException("拓展清单为空。");
        m.Validate();
        return m;
    }

    internal ExtensionManifest Inspect(FileStream stream)
    {
        if (stream.Length > MaxArchive) throw new InvalidDataException("拓展包大于 256 MB。");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count > 4096 || zip.Entries.Sum(e => e.Length) > (512L << 20))
            throw new InvalidDataException("拓展包解压后超过上限。");
        var entry = zip.GetEntry("extension.json");
        if (entry == null || entry.Length > 16384) throw new InvalidDataException("缺少有效的 extension.json。");
        using var data = entry.Open();
        var m = ReadManifest(data);
        if (!Compatible(m)) throw new InvalidDataException($"请先升级到 PortBridge {m.MinHostVersion} 或更高版本。");
        return m;
    }

    private static void CheckFiles(string path, ExtensionManifest manifest)
    {
        if (!File.Exists(Path.Combine(path, manifest.Entry)) || !File.Exists(Path.Combine(path, "ui", "index.html")))
            throw new InvalidDataException("拓展缺少程序入口或界面文件。");
    }

    // The same read-locked file is held from inspection through activation.
    internal string? Install(FileStream stream, ExtensionManifest expected, CancellationToken cancellation)
    {
        if (Inspect(stream) != expected) throw new InvalidDataException("包内清单与所选拓展不一致。");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var stage = Directory.CreateDirectory(Path.Combine(root, $".install-{Guid.NewGuid():N}"));
        var target = Folder(expected);
        var backup = Path.Combine(root, $".old-{Guid.NewGuid():N}");
        try
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buffer = new byte[65536];
            foreach (var e in zip.Entries)
            {
                cancellation.ThrowIfCancellationRequested();
                var name = e.FullName.Replace('\\', '/');
                if (name.TrimEnd('/').Split('/').Any(p => p is "" or "." or ".." ||
                        p.EndsWith(' ') || p.EndsWith('.') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                    !paths.Add(name) || ((e.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                    (e.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("拓展包包含不安全或重复的路径。");
                if (name.EndsWith('/')) continue;
                var file = Path.Combine(stage.FullName, name);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                using var input = e.Open();
                using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
                int count;
                while ((count = input.Read(buffer)) > 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (output.Position + count > e.Length) throw new InvalidDataException("拓展解压内容超出声明的大小。");
                    output.Write(buffer, 0, count);
                }
                if (output.Position != e.Length) throw new InvalidDataException("拓展文件大小不匹配。");
            }
            CheckFiles(stage.FullName, expected);
            cancellation.ThrowIfCancellationRequested();
            if (Directory.Exists(target)) Directory.Move(target, backup);
            try { Directory.Move(stage.FullName, target); }
            catch
            {
                if (Directory.Exists(backup)) Directory.Move(backup, target);
                throw;
            }
            return Directory.Exists(backup) ? backup : null;
        }
        finally
        {
            if (Directory.Exists(stage.FullName)) Directory.Delete(stage.FullName, true);
        }
    }

    internal void Remove(ExtensionManifest manifest)
    {
        Directory.Delete(Folder(manifest), true);
        Installed.Remove(manifest.Id);
    }
}

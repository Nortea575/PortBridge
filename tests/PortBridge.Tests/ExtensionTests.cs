using System.IO.Compression;
using System.Text.Json;

namespace PortBridge;

internal static class ExtensionTests
{
    internal static void Run()
    {
        var directory = Directory.CreateTempSubdirectory("PortBridge-packages-");
        var host = new Version(1, 2, 0);
        var store = new ExtensionStore(directory.FullName, host);
        var m = new ExtensionManifest(1, "db", "DB管理", "1.0.0", "1.2.0", "数据库管理", "worker/Test.exe");
        var asset = new ReleaseAsset("PortBridge-db-1.0.0-win-x64.zip", new Uri("https://example.invalid"), 256, new string('a', 64));
        var release = new StableRelease(host, "v1.2.0", asset.Url, null)
        {
            Assets = new Dictionary<string, ReleaseAsset> { [asset.Name] = asset }
        };
        MarketItem List(ReleaseAsset package)
        {
            var listing = new { schemaVersion = 1, extensions = new[] { new { manifest = m, asset = package.Name, package.Size, package.Sha256 } } };
            using var data = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(listing, MainForm.Wire));
            return ExtensionStore.ReadCatalog(data, release)["db"];
        }
        static void Reject(Action action)
        {
            try { action(); } catch (InvalidDataException) { return; }
            throw new Exception("Invalid marketplace data was accepted.");
        }
        void Install(ExtensionManifest inner, ExtensionManifest? expected = null, string? extra = null, bool missing = false)
        {
            var file = Path.Combine(directory.FullName, "input.zip");
            using (var archive = new ZipArchive(File.Create(file), ZipArchiveMode.Create))
            {
                using (var data = archive.CreateEntry("extension.json").Open()) JsonSerializer.Serialize(data, inner, MainForm.Wire);
                if (!missing) archive.CreateEntry("ui/index.html");
                archive.CreateEntry(inner.Entry);
                if (extra != null) archive.CreateEntry(extra);
            }
            using var stream = File.OpenRead(file);
            store.Install(stream, expected ?? inner, CancellationToken.None);
        }
        try
        {
            if (List(asset).Manifest != m) throw new Exception("Extension metadata lost.");
            Reject(() => List(asset with { Sha256 = "invalid" }));
            Reject(() => List(asset with { Size = 257 }));
            Reject(() => (m with { Id = "../db" }).Validate());
            Reject(() => (m with { Id = "con" }).Validate());
            Reject(() => (m with { Entry = "../Test.exe" }).Validate());
            Reject(() => Install(m with { MinHostVersion = "1.3.0" }));
            Install(m);
            var next = m with { Version = "1.1.0" };
            Reject(() => Install(next, m));
            Reject(() => Install(next, missing: true));
            foreach (var bad in new[] { "../../bad", "ui/../../bad", "/bad", @"C:\bad", "ui/x:y", @"UI\index.html" })
                Reject(() => Install(next, extra: bad));
            if (new ExtensionStore(directory.FullName, host).Installed["db"] != m || File.Exists(Path.Combine(directory.FullName, "bad")))
                throw new Exception("Failed update changed installed files.");
            Install(next);
            var after = new ExtensionStore(directory.FullName, host);
            if (after.Installed["db"] != next) throw new Exception("Extension update did not persist.");
            after.Remove(next);
            if (new ExtensionStore(directory.FullName, host).Installed.Count != 0) throw new Exception("Uninstall failed.");
            Console.WriteLine("PASS: extension catalog, compatibility, path and manifest rejection, upgrade, reload and removal");
        }
        finally { directory.Delete(true); }
    }
}

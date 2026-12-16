using System.Security.Cryptography;

namespace PortBridge;

internal sealed partial class MainForm
{
    private readonly ExtensionStore extensions;
    private readonly Dictionary<string, ExtensionWindow> extensionWindows = new();
    private Dictionary<string, MarketItem> catalog = new();
    private CancellationTokenSource? marketJob;
    private TaskCompletionSource? marketDone;
    private string marketMessage = "", marketAction = "", marketTarget = "", marketTag = "";
    private bool marketError;
    private long marketReceived, marketSize;
    internal Func<IWin32Window, string?> PickPackage = owner =>
    {
        using var picker = new OpenFileDialog { Title = "选择本地拓展包", Filter = "PortBridge 拓展包|*.zip" };
        return picker.ShowDialog(owner) == DialogResult.OK ? picker.FileName : null;
    };

    private object MarketSnapshot() => new
    {
        message = marketMessage, error = marketError, tag = marketTag, warnings = extensions.Warnings,
        action = marketAction, target = marketTarget, received = marketReceived, size = marketSize,
        items = extensions.Installed.Keys.Union(catalog.Keys).Select(id =>
        {
            var local = extensions.Installed.GetValueOrDefault(id);
            var remote = catalog.GetValueOrDefault(id);
            var m = remote?.Manifest ?? local!;
            return new
            {
                m.Id, m.Name, m.Description, m.Version, m.MinHostVersion,
                installed = local?.Version ?? "", available = remote != null, compatible = extensions.Compatible(m),
                canOpen = local != null && extensions.Compatible(local), running = extensionWindows.ContainsKey(id),
                upgrade = local != null && Version.Parse(m.Version) > Version.Parse(local.Version),
                size = remote?.Package.Size ?? 0
            };
        }).ToArray()
    };

    private async Task HandleMarketAsync(Command c)
    {
        if (c.Action == "market.cancel") { marketJob?.Cancel(); return; }
        var id = c.Action is "market.import" or "market.refresh" ? "" : c.Text("id");
        if (c.Action == "market.open")
        {
            if (marketTarget == id || marketAction == "market.import")
                throw new InvalidOperationException("请等待拓展安装完成。");
            OpenExtension(extensions.Installed[id]);
            return;
        }
        if (marketJob != null) throw new InvalidOperationException("另一项拓展操作正在进行。");
        using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        marketDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        marketJob = job;
        marketAction = c.Action;
        marketTarget = id;
        marketError = false;
        marketMessage = "";
        Publish();
        try
        {
            switch (c.Action)
            {
                case "market.refresh":
                    await RefreshCatalogAsync(job.Token);
                    break;
                case "market.install":
                    var item = catalog[id];
                    CheckClosed(id);
                    if (!extensions.Compatible(item.Manifest))
                        throw new InvalidOperationException($"请先升级到 PortBridge {item.Manifest.MinHostVersion}。");
                    if (!Confirm($"从 GitHub 安装 {item.Manifest.Name} {item.Manifest.Version}？\n\n" +
                        "拓展程序以当前 Windows 用户的权限运行，仅安装你信任的拓展。")) throw new OperationCanceledException();
                    await DownloadExtensionAsync(item, job);
                    break;
                case "market.import":
                    var path = PickPackage(this) ?? throw new OperationCanceledException();
                    await using (var stream = File.OpenRead(path))
                    {
                        var manifest = extensions.Inspect(stream);
                        CheckClosed(manifest.Id);
                        stream.Position = 0;
                        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, job.Token));
                        if (!Confirm($"安装本地拓展 {manifest.Name} {manifest.Version}？\n\n{path}\nSHA-256\n{hash}\n\n" +
                            "本地包未经 GitHub 校验，拓展可使用当前用户的全部权限。请先核对文件来源和校验值。"))
                            throw new OperationCanceledException();
                        await ActivateAsync(stream, manifest, job.Token);
                    }
                    break;
                case "market.remove":
                    CheckClosed(id);
                    var local = extensions.Installed[id];
                    if (!Confirm($"卸载 {local.Name} {local.Version}？\n将删除本机的拓展程序和界面。"))
                        throw new OperationCanceledException();
                    extensions.Remove(local);
                    marketMessage = $"已卸载 {local.Name}。";
                    break;
            }
        }
        catch (OperationCanceledException) { marketMessage = "操作已取消。"; }
        catch (Exception e) { marketMessage = e.Message; marketError = true; }
        finally
        {
            marketJob = null;
            marketAction = marketTarget = "";
            marketReceived = marketSize = 0;
            marketDone.SetResult();
            marketDone = null;
            Publish();
        }
    }

    private void CheckClosed(string id)
    {
        if (extensionWindows.ContainsKey(id))
            throw new InvalidOperationException("请先关闭正在运行的拓展窗口。");
    }

    private async Task RefreshCatalogAsync(CancellationToken token)
    {
        marketMessage = "正在读取 GitHub 发布目录…";
        Publish();
        var release = await updates.GetLatestAsync(token);
        if (!release.Assets.TryGetValue(ExtensionStore.CatalogName, out var asset))
        {
            catalog.Clear();
            marketTag = release.TagName;
            marketMessage = $"{marketTag} 暂无可校验的拓展目录。";
            return;
        }
        if (asset.Size > 1024 * 1024) throw new InvalidDataException("拓展目录超过 1 MB。");
        var path = Path.Combine(Path.GetTempPath(), $"PortBridge-{Guid.NewGuid():N}.json");
        try
        {
            await updates.DownloadAsync(asset, path, cancellationToken: token);
            var listing = await File.ReadAllBytesAsync(path, token);
            if (Convert.ToHexStringLower(SHA256.HashData(listing)) != asset.Sha256)
                throw new InvalidDataException("拓展目录校验失败。");
            using var stream = new MemoryStream(listing);
            catalog = ExtensionStore.ReadCatalog(stream, release);
            marketTag = release.TagName;
            marketMessage = catalog.Count == 0 ? "当前版本暂无可用拓展。" : "";
        }
        finally { File.Delete(path); }
    }

    private async Task DownloadExtensionAsync(MarketItem item, CancellationTokenSource job)
    {
        var path = Path.Combine(Path.GetTempPath(), $"PortBridge-{Guid.NewGuid():N}.zip");
        marketMessage = $"正在下载 {item.Manifest.Name}…";
        marketSize = item.Package.Size;
        Publish();
        try
        {
            var progress = new Progress<long>(received =>
            {
                if (marketJob != job) return;
                marketReceived = received;
                Publish();
            });
            await updates.DownloadAsync(item.Package, path, progress, job.Token);
            await using var stream = File.OpenRead(path);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, job.Token)) != item.Package.Sha256)
                throw new InvalidDataException("拓展包校验失败。");
            await ActivateAsync(stream, item.Manifest, job.Token);
        }
        finally { File.Delete(path); }
    }

    private async Task ActivateAsync(FileStream stream, ExtensionManifest manifest, CancellationToken token)
    {
        if (extensions.Installed.TryGetValue(manifest.Id, out var local) && Version.Parse(local.Version) > Version.Parse(manifest.Version))
            throw new InvalidOperationException("已安装更高版本。请先卸载再安装旧版本。");
        marketMessage = $"正在安装 {manifest.Name}…";
        Publish();
        var backup = await Task.Run(() => extensions.Install(stream, manifest, token), token);
        extensions.Installed[manifest.Id] = manifest;
        marketMessage = $"已安装 {manifest.Name} {manifest.Version}。";
        if (backup != null)
        {
            try { Directory.Delete(backup, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                marketMessage += $"旧版文件清理失败。{e.Message}";
                marketError = true;
            }
        }
    }

    private void OpenExtension(ExtensionManifest manifest)
    {
        if (!extensions.Compatible(manifest)) throw new InvalidOperationException($"需要 PortBridge {manifest.MinHostVersion} 或更高版本。");
        if (extensionWindows.TryGetValue(manifest.Id, out var running))
        {
            if (running.WindowState == FormWindowState.Minimized) running.WindowState = FormWindowState.Normal;
            running.Activate();
            return;
        }
        var window = new ExtensionWindow(manifest, extensions.Folder(manifest), store.DirectoryPath, Icon!, () => new
        {
            dark,
            forwards = servers.Values.SelectMany(s => s.Profile.Rules
                .Where(r => r.Protocol == "tcp" && s.Ssh?.IsForwarding(r.Id) == true)
                .Select(r => new { name = $"{s.Profile.Name} · {r.Name}", host = "127.0.0.1", port = r.LocalPort })).ToArray()
        }, () => closing, message => Confirm(message), HandleExtensionHostAsync);
        extensionWindows.Add(manifest.Id, window);
        window.FormClosed += (_, _) => { extensionWindows.Remove(manifest.Id); Publish(); };
        window.ApplyTheme(dark);
        window.Show();
        Publish();
    }

    private async Task StopExtensionsAsync()
    {
        marketJob?.Cancel();
        if (marketDone != null) await marketDone.Task;
        await Task.WhenAll(extensionWindows.Values.ToArray().Select(w => w.StopAsync()));
    }
}

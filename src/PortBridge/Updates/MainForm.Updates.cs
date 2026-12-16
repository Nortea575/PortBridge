namespace PortBridge;

internal sealed partial class MainForm
{
    private StableRelease? latestUpdate;
    private CancellationTokenSource? activeUpdate;
    private TaskCompletionSource? updateDone;
    private long updateReceived;
    private string updatePhase = "idle";
    private bool UpdateBusy => activeUpdate != null;

    private object UpdateSnapshot() => new
    {
        version = latestUpdate == null ? "" : UpdateCheckService.DisplayVersion(latestUpdate.Version),
        size = latestUpdate?.Setup?.Size ?? 0,
        received = updateReceived,
        canInstall = latestUpdate?.Setup != null && !UpdateBusy && !checking,
        busy = UpdateBusy,
        canCancel = updatePhase == "downloading",
        phase = updatePhase
    };

    private void CancelUpdate()
    {
        if (updatePhase == "downloading") activeUpdate?.Cancel();
    }

    private Task CancelUpdateAsync()
    {
        CancelUpdate();
        return updateDone?.Task ?? Task.CompletedTask;
    }

    private async Task InstallUpdateAsync()
    {
        if (UpdateBusy || checking || closing) return;
        if (latestUpdate?.Setup is not { } asset)
            throw new InvalidOperationException("请先检查更新，获取可校验的 x64 安装包。");
        var version = UpdateCheckService.DisplayVersion(latestUpdate.Version);
        var id = Guid.NewGuid();
        var path = UpdateInstaller.SetupPath(id);
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeUpdate = pending;
        updateDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        updatePhase = "downloading";
        updateMessage = $"正在下载 PortBridge {version}…";
        Publish();
        var handedOff = false;
        try
        {
            var progress = new Progress<long>(received =>
            {
                if (activeUpdate != pending || updatePhase != "downloading") return;
                updateReceived = received;
                if (received == asset.Size) updateMessage = "正在核验安装包…";
                Publish();
            });
            await updates.DownloadAsync(asset, path, progress, pending.Token);
            // Hold a read lock from the on-disk verification through the installer handshake.
            await using var setup = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            await UpdateInstaller.VerifyAsync(setup, asset, version, pending.Token);
            pending.Token.ThrowIfCancellationRequested();
            updateReceived = asset.Size;
            updatePhase = "confirming";
            updateMessage = "安装包校验通过，等待确认。";
            Publish();
            if (!Confirm($"PortBridge {version} 已通过 GitHub 发布的 SHA-256 校验。\n\n" +
                $"将退出当前程序并覆盖安装到\n{AppContext.BaseDirectory}\n\n" +
                "安装完成后自动重新启动，保留现有设置和登录启动选项。确定继续？"))
                throw new OperationCanceledException();
            updatePhase = "installing";
            updateMessage = "正在准备覆盖安装…";
            Publish();
            await UpdateInstaller.RunAsync(id, ExitForUpdateAsync, pending.Token);
            handedOff = true;
        }
        catch (OperationCanceledException)
        {
            updateMessage = "已取消更新。";
        }
        catch (Exception ex)
        {
            updateMessage = $"更新失败。{ex.Message}";
        }
        finally
        {
            activeUpdate = null;
            updateReceived = 0;
            updatePhase = "idle";
            if (!handedOff) DeleteSetup(path);
            updateDone.SetResult();
            updateDone = null;
            Publish();
        }
    }

    private async Task CleanupUpdateAsync()
    {
        const string prefix = "--after-update=";
        var arg = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith(prefix, StringComparison.Ordinal));
        if (arg == null || !Guid.TryParseExact(arg[prefix.Length..], "N", out var id)) return;
        // The Inno loader can still have the package open when the new application starts.
        await Task.Delay(3000);
        DeleteSetup(UpdateInstaller.SetupPath(id));
        Publish();
    }

    private void DeleteSetup(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            updateMessage += $" 无法清理临时安装包。{ex.Message}";
        }
    }
}

using System.Diagnostics;
using System.Security.Cryptography;

namespace PortBridge;

internal static class UpdateInstaller
{
    internal static string SetupPath(Guid id) => Path.Combine(Path.GetTempPath(), $"PortBridge-Update-{id:N}.exe");

    internal static async Task VerifyAsync(FileStream setup, ReleaseAsset asset, string version, CancellationToken token)
    {
        var digest = await SHA256.HashDataAsync(setup, token).ConfigureAwait(false);
        if (setup.Length != asset.Size || Convert.ToHexStringLower(digest) != asset.Sha256)
            throw new InvalidDataException("安装包已被更改，已取消安装。");
        var info = FileVersionInfo.GetVersionInfo(setup.Name);
        if (info.ProductName?.TrimEnd() != "PortBridge" || info.CompanyName?.TrimEnd() != "Nortea575"
            || info.ProductVersion?.TrimEnd() != version)
            throw new InvalidDataException("安装包的产品或版本与发布信息不一致，已取消安装。");
    }

    internal static async Task RunAsync(Guid id, Func<Func<Task>, Task> exit, CancellationToken token)
    {
        using var aborted = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\PortBridge.Update.Abort.{id:N}");
        Process? process = null;
        try
        {
            await exit(async () =>
            {
                token.ThrowIfCancellationRequested();
                var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
                process = Process.Start(new ProcessStartInfo(SetupPath(id))
                {
                    UseShellExecute = false,
                    WorkingDirectory = directory,
                    ArgumentList =
                    {
                        "/SP-", "/SILENT", "/NORESTART", $"/DIR={directory}",
                        $"/PORTBRIDGEUPDATE={id:N}", $"/PORTBRIDGEPID={Environment.ProcessId}"
                    }
                }) ?? throw new InvalidOperationException("无法启动更新安装程序。");

                // Inno signals only after verifying WebView2 and opening this process for synchronization.
                var started = Stopwatch.StartNew();
                while (!process.HasExited)
                {
                    if (Mutex.TryOpenExisting($@"Local\PortBridge.Update.Ready.{id:N}", out var ready))
                    {
                        ready.Dispose();
                        return;
                    }
                    if (started.Elapsed > TimeSpan.FromSeconds(30))
                        throw new TimeoutException("安装程序启动超时，已取消更新。");
                    await Task.Delay(100, token);
                }
                throw new InvalidOperationException($"安装程序提前退出（代码 {process.ExitCode}），请重试或查看发布页。");
            });
        }
        catch
        {
            aborted.Set();
            if (process != null) await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(2000));
            throw;
        }
        finally
        {
            process?.Dispose();
        }
    }
}

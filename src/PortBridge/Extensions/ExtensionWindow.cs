using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PortBridge;

internal sealed class ExtensionWindow : Form
{
    internal WebView2 Browser { get; } = new() { Dock = DockStyle.Fill };
    private readonly Func<object> context;
    private readonly Func<bool> closing;
    private readonly Func<string, bool> confirm;
    private readonly Func<string, JsonElement, Task<object?>> hostCommand;
    private readonly SemaphoreSlim writer = new(1);
    private readonly string url;
    private Process? worker;
    private bool dirty, stopped, allowClose;
    private int pending;
    private Task? stopping;

    internal ExtensionWindow(ExtensionManifest manifest, string path, string dataDirectory, Icon icon,
        Func<object> context, Func<bool> closing, Func<string, bool> confirm,
        Func<string, JsonElement, Task<object?>> hostCommand)
    {
        this.context = context;
        this.closing = closing;
        this.confirm = confirm;
        this.hostCommand = hostCommand;
        url = $"https://{manifest.Id}.portbridge-extension.local/index.html";
        Text = $"{manifest.Name} · PortBridge";
        Icon = icon;
        StartPosition = FormStartPosition.CenterScreen;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        MinimumSize = new Size(Math.Min(780, area.Width), Math.Min(540, area.Height));
        Size = new Size(Math.Min(1190, area.Width - 20), Math.Min(780, area.Height - 20));
        Controls.Add(Browser);
        Shown += async (_, _) =>
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(dataDirectory, "ExtensionViews"));
                if (stopped) return;
                await Browser.EnsureCoreWebView2Async(env);
                if (stopped) return;
                var entry = Path.Combine(path, manifest.Entry);
                worker = Process.Start(new ProcessStartInfo(entry)
                {
                    WorkingDirectory = Path.GetDirectoryName(entry)!,
                    CreateNoWindow = true, UseShellExecute = false,
                    RedirectStandardInput = true, RedirectStandardOutput = true,
                    StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
                }) ?? throw new InvalidOperationException("无法启动拓展进程。");
                MainForm.LoadView(Browser.CoreWebView2, Path.Combine(path, "ui"), url, Receive);
                while (await worker.StandardOutput.ReadLineAsync() is { } line)
                {
                    if (stopped) return;
                    pending--;
                    Send(line);
                }
                if (!stopped) throw new InvalidOperationException("拓展进程已意外停止，请重新打开。");
            }
            catch (Exception e)
            {
                if (stopped) return;
                MessageBox.Show(this, e.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                await StopAsync();
            }
        };
    }

    internal void ApplyTheme(bool dark)
    {
        var caption = dark ? Color.FromArgb(15, 16, 17) : Color.FromArgb(245, 246, 243);
        BackColor = Browser.DefaultBackgroundColor = caption;
        var flag = dark ? 1 : 0;
        var color = ColorTranslator.ToWin32(caption);
        MainForm.DwmSetWindowAttribute(Handle, 20, ref flag, sizeof(int));
        MainForm.DwmSetWindowAttribute(Handle, 35, ref color, sizeof(int));
        Send(JsonSerializer.Serialize(new { type = "theme", dark }));
    }

    private void Send(string json)
    {
        if (!stopped && Browser.CoreWebView2?.Source == url) Browser.CoreWebView2.PostWebMessageAsJson(json);
    }

    private async void Receive(string json)
    {
        if (stopped) return;
        string id = "";
        try
        {
            var command = JsonSerializer.Deserialize<Command>(json, MainForm.Wire)
                ?? throw new InvalidDataException("请求为空。");
            id = command.Id;
            if (closing()) throw new OperationCanceledException("PortBridge 正在退出。");
            object? result = null;
            switch (command.Action)
            {
                case "host.context":
                    result = context();
                    break;
                case "host.dirty":
                    dirty = command.Flag("dirty");
                    break;
                case "host.openFile":
                case "host.saveFile":
                    using (FileDialog picker = command.Action == "host.openFile" ? new OpenFileDialog() : new SaveFileDialog())
                    {
                        picker.Filter = "数据库文件|*.db;*.sqlite;*.sqlite3;*.db3|所有文件|*.*";
                        picker.DefaultExt = "db";
                        result = picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : "";
                    }
                    break;
                default:
                    if (command.Action.StartsWith("host.", StringComparison.Ordinal))
                    {
                        result = await hostCommand(command.Action, command.Data);
                        break;
                    }
                    await writer.WaitAsync();
                    try
                    {
                        if (stopped) return;
                        pending++;
                        await worker!.StandardInput.WriteLineAsync(JsonSerializer.Serialize(
                            new { id, command.Action, command.Data }, MainForm.Wire));
                    }
                    finally { writer.Release(); }
                    return;
            }
            Send(JsonSerializer.Serialize(new { id, ok = true, result }, MainForm.Wire));
        }
        catch (Exception e) { Send(JsonSerializer.Serialize(new { id, ok = false, error = e.Message })); }
    }

    internal bool CanClose() => stopped || (!dirty && pending == 0) ||
        confirm($"{Text} 有未保存的内容、未提交的事务或正在执行的操作。\n关闭将中止连接并丢弃未保存的内容，已提交的更改会保留。确定关闭？");

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (!allowClose && e.CloseReason != CloseReason.WindowsShutDown)
        {
            e.Cancel = true;
            base.OnFormClosing(e);
            if (!stopped && !closing() && CanClose())
            {
                try { await StopAsync(); }
                catch (Exception error) { MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
            return;
        }
        base.OnFormClosing(e);
    }

    internal Task StopAsync() => stopping ??= StopCoreAsync();

    private async Task StopCoreAsync()
    {
        stopped = true;
        await Task.Yield();
        if (worker is { HasExited: false })
        {
            if (await writer.WaitAsync(500))
            {
                try { worker.StandardInput.Close(); }
                finally { writer.Release(); }
            }
            var exit = worker.WaitForExitAsync();
            if (await Task.WhenAny(exit, Task.Delay(4000)) != exit)
            {
                worker.Kill(entireProcessTree: true);
                await exit;
            }
        }
        allowClose = true;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            stopped = true;
            if (worker is { HasExited: false }) worker.Kill(entireProcessTree: true);
            worker?.Dispose();
        }
        base.Dispose(disposing);
    }
}

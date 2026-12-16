using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Reflection;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace PortBridge;

internal sealed partial class MainForm : Form
{
    internal const string UiUrl = "https://portbridge.local/index.html";
    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly Version Version = typeof(MainForm).Assembly.GetName().Version!;
    private static readonly string BuildName = typeof(MainForm).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    private readonly ConfigStore store;
    private readonly IStartupManager startup;
    private readonly UpdateCheckService updates;
    private readonly CancellationTokenSource lifetime = new();
    private readonly AppConfig config;
    private readonly Dictionary<string, ServerRuntime> servers = new();
    private readonly TransferCoordinator transfers = new();
    private readonly FileSession localFiles = new();
    private readonly NotifyIcon tray;
    private readonly ContextMenuStrip trayMenu = new();
    private readonly System.Windows.Forms.Timer monitor = new() { Interval = 2000 };
    private readonly bool startInTray, checkOnStart;
    private bool ready, dirty, quitting, closing, checking, dark, notified;
    private string updateMessage = "";
    private Uri? updateLink;
    internal WebView2 Browser { get; } = new() { Dock = DockStyle.Fill };
    internal TaskCompletionSource Loaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MainForm(ConfigStore? configStore = null, IStartupManager? startupManager = null,
        UpdateCheckService? updateService = null, bool startInTray = false, bool allowStartupUpdateCheck = true)
    {
        store = configStore ?? new ConfigStore();
        config = store.Load();
        startup = startupManager ?? new WindowsStartupManager();
        config.StartWithWindows = startup.IsEnabled;
        updates = updateService ?? new UpdateCheckService();
        extensions = new ExtensionStore(store.DirectoryPath, Version);
        this.startInTray = startInTray;
        checkOnStart = allowStartupUpdateCheck && config.CheckUpdatesOnStartup;
        Text = Program.WindowTitle;
        using var icon = typeof(MainForm).Assembly.GetManifestResourceStream("PortBridge.assets.PortBridge.ico");
        using var original = new Icon(icon!);
        Icon = (Icon)original.Clone();
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        MinimumSize = new Size(Math.Min(760, area.Width), Math.Min(520, area.Height));
        Size = new Size(Math.Min(1240, area.Width - 20), Math.Min(820, area.Height - 20));
        Controls.Add(Browser);
        tray = new NotifyIcon { Icon = Icon, Text = "PortBridge", ContextMenuStrip = trayMenu, Visible = true };
        trayMenu.Opening += (_, _) => RebuildTray();
        tray.DoubleClick += (_, _) => RestoreWindow();
        monitor.Tick += async (_, _) =>
        {
            foreach (var server in servers.Values.ToArray())
            {
                try { await server.CheckLinksAsync(); }
                catch (Exception e) { server.Log(e.Message); }
            }
        };
        Authentication = AskCredentialAsync;
        VerifyHost = VerifyFingerprint;
        Confirm = message => MessageBox.Show(this, message, "PortBridge", MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;
        ApplyTheme();
        Shown += Initialize;
    }

    private async void Initialize(object? sender, EventArgs e)
    {
        if (startInTray) Hide();
        try
        {
            var ui = SynchronizationContext.Current!;
            transfers.Changed += transfer => ui.Post(_ => Send(new { type = "transfer", transfer }), null);
            foreach (var p in config.Profiles) servers.Add(p.Id, new ServerRuntime(p, Send, Publish, transfers));
            if (!servers.ContainsKey(config.SelectedId)) config.SelectedId = config.Profiles.FirstOrDefault()?.Id ?? "";
            var folder = Path.Combine(AppContext.BaseDirectory, "ui");
            if (!File.Exists(Path.Combine(folder, "index.html")))
                throw new FileNotFoundException("未找到工作区资源，请重新安装 PortBridge 或先构建 ui 目录。");
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(store.DirectoryPath, "WebView2"));
            if (quitting) return;
            await Browser.EnsureCoreWebView2Async(env);
            if (quitting) return;
            var web = Browser.CoreWebView2;
            LoadView(web, folder, UiUrl, Receive);
            _ = CleanupUpdateAsync();
            monitor.Start();
            if (checkOnStart) await CheckUpdates();
        }
        catch (OperationCanceledException) when (quitting) { return; }
        catch (Exception ex)
        {
            Loaded.TrySetException(ex);
            var detail = ex is WebView2RuntimeNotFoundException ? "请安装 Microsoft Edge WebView2 Runtime 后重试。" : ex.Message;
            MessageBox.Show(detail, "PortBridge 无法启动", MessageBoxButtons.OK, MessageBoxIcon.Error);
            quitting = true;
            Close();
        }
    }

    internal static bool IsTrustedOrigin(string source) => string.Equals(source, UiUrl, StringComparison.Ordinal);

    internal static void LoadView(CoreWebView2 web, string folder, string url, Action<string> receive)
    {
        web.SetVirtualHostNameToFolderMapping(new Uri(url).Host, folder, CoreWebView2HostResourceAccessKind.Deny);
        web.Settings.AreBrowserAcceleratorKeysEnabled = false;
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.Settings.AreHostObjectsAllowed = false;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.IsGeneralAutofillEnabled = false;
        web.Settings.IsPasswordAutosaveEnabled = false;
        web.Settings.IsZoomControlEnabled = false;
        web.Settings.IsStatusBarEnabled = false;
        var loaded = false;
        web.NavigationStarting += (_, args) =>
        {
            args.Cancel = loaded || args.Uri != url;
            if (!args.Cancel) loaded = true;
        };
        web.FrameNavigationStarting += (_, args) => args.Cancel = true;
        web.NewWindowRequested += (_, args) => args.Handled = true;
        web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        web.DownloadStarting += (_, args) => args.Cancel = true;
        var ui = SynchronizationContext.Current!;
        web.WebMessageReceived += (_, args) =>
        {
            if (args.Source != url || web.Source != url) return;
            var json = args.WebMessageAsJson;
            ui.Post(_ => receive(json), null);
        };
        web.Navigate(url);
    }

    private void Send(object message)
    {
        if (ready && !quitting && IsTrustedOrigin(Browser.CoreWebView2.Source))
            Browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, Wire));
    }

    private object Snapshot() => new
    {
        profiles = config.Profiles.Select(p => new
        {
            p.Id, p.Name, p.Host, p.Port, p.User, p.Auth, p.Kind, p.DefaultPage, keyPath = Path.GetFileName(p.KeyPath), p.Rules
        }),
        config.SelectedId, config.Theme, dark, config.StartWithWindows, config.CheckUpdatesOnStartup,
        version = BuildName, updateMessage, updateAvailable = updateLink != null, checking,
        update = UpdateSnapshot(), market = MarketSnapshot(),
        connections = servers.ToDictionary(pair => pair.Key, pair => pair.Value.Snapshot())
    };

    private void Publish()
    {
        if (quitting) return;
        tray.Text = $"PortBridge · {servers.Values.Count(s => s.Online)} 台在线";
        Send(new { type = "state", state = Snapshot() });
    }

    private async Task CheckUpdates()
    {
        if (checking || UpdateBusy) return;
        checking = true;
        latestUpdate = null;
        updateLink = null;
        updateMessage = "正在检查更新…";
        Publish();
        var result = await updates.CheckAsync(Version, lifetime.Token, BuildName.Contains('-'));
        if (quitting) return;
        checking = false;
        updateMessage = result.Message;
        latestUpdate = result.Status == UpdateCheckStatus.UpdateAvailable ? result.Release : null;
        updateLink = latestUpdate?.ReleasePage;
        Publish();
    }

    internal ContextMenuStrip RebuildTray()
    {
        while (trayMenu.Items.Count > 0) trayMenu.Items[0].Dispose();
        trayMenu.Items.Add("打开 PortBridge", null, (_, _) => RestoreWindow());
        var active = servers.Values.Where(x => x.InUse).ToArray();
        if (active.Length > 0)
        {
            trayMenu.Items.Add(new ToolStripSeparator());
            foreach (var entry in active)
            {
                var p = entry.Profile;
                var name = $"断开 {p.Name} · {p.User}@{p.Host}:{p.Port}".Replace("&", "&&");
                trayMenu.Items.Add(name, null, async (_, _) => await TrayAction(() => Disconnect([entry])));
            }
            trayMenu.Items.Add("断开全部", null, async (_, _) => await TrayAction(() => Disconnect(active, true)));
        }
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("退出", null, async (_, _) => await TrayAction(ExitApp));
        return trayMenu;
    }

    private async Task TrayAction(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { RestoreWindow(); }
        catch (Exception e) { MessageBox.Show(e.Message, "PortBridge", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    internal Func<string, bool> Confirm;

    private async Task Disconnect(ServerRuntime[] targets, bool all = false, bool exit = false, Func<Task>? beforeDisconnect = null)
    {
        var impacted = targets.Where(s => s.InUse && (all || s.ActiveWork)).ToArray();
        var pending = exit && transfers.HasPending;
        if (impacted.Length > 0 || pending)
        {
            var detail = string.Join("\n", impacted.Select(s =>
                $"{s.Profile.Name} · {s.Profile.User}@{s.Profile.Host}:{s.Profile.Port}　终端 {s.Ssh?.TerminalIds.Length ?? 0}　转发 {s.Ssh?.ActiveRuleIds.Length ?? 0}　传输 {s.Files?.Transfers.Count(t => t.Status is "queued" or "running") ?? 0}"));
            var message = exit ? "确定退出 PortBridge？" : "断开以下连接将终止相应工作，确定继续？";
            if (pending) message += "\n退出将停止传输并丢弃断点。若目标离线，临时文件可能留在目标目录。";
            if (!Confirm(message + "\n\n" + detail)) throw new OperationCanceledException();
        }
        if (exit)
        {
            if (beforeDisconnect != null) await beforeDisconnect();
            else await CancelUpdateAsync();
            await StopExtensionsAsync();
            comparing?.Cancel();
            pendingPreview = null;
            await transfers.StopAsync();
            await localFiles.DisposeAsync();
        }
        await Task.WhenAll(targets.Select(s => s.DisconnectAsync()));
    }

    internal Task ExitApp() => ExitCoreAsync(null);
    private Task ExitForUpdateAsync(Func<Task> beforeDisconnect) => ExitCoreAsync(beforeDisconnect);

    private async Task ExitCoreAsync(Func<Task>? beforeDisconnect)
    {
        if (closing) throw new OperationCanceledException();
        if ((dirty && !Confirm("编辑内容尚未保存。确定放弃修改并退出？\n选择取消可以返回工作区保存。")) ||
            extensionWindows.Values.Any(window => !window.CanClose()))
        {
            RestoreWindow();
            if (beforeDisconnect != null) throw new OperationCanceledException();
            return;
        }
        closing = true;
        _ = extensionShutdown.CancelAsync();
        try
        {
            await Disconnect(servers.Values.Where(s => s.InUse).ToArray(), true, exit: true, beforeDisconnect);
            quitting = true;
            Close();
        }
        finally { closing = false; }
    }

    private void RestoreWindow()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        Browser.Focus();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.WindowsShutDown) quitting = true;
        if (!quitting)
        {
            e.Cancel = true;
            Hide();
            if (!notified)
            {
                tray.ShowBalloonTip(3000, "PortBridge 仍在运行", "终端、传输和转发会继续。请从托盘打开或退出。", ToolTipIcon.Info);
                notified = true;
            }
        }
        base.OnFormClosing(e);
    }

    [DllImport("dwmapi.dll")]
    internal static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    private void ApplyTheme()
    {
        dark = config.Theme == "dark" || (config.Theme == "system" &&
            Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0);
        var flag = dark ? 1 : 0;
        var caption = dark ? Color.FromArgb(15, 16, 17) : Color.FromArgb(245, 246, 243);
        var color = ColorTranslator.ToWin32(caption);
        BackColor = caption;
        Browser.DefaultBackgroundColor = caption;
        DwmSetWindowAttribute(Handle, 20, ref flag, sizeof(int));
        DwmSetWindowAttribute(Handle, 35, ref color, sizeof(int));
        trayMenu.BackColor = dark ? Color.FromArgb(28, 30, 32) : Color.White;
        trayMenu.ForeColor = dark ? Color.WhiteSmoke : Color.FromArgb(25, 27, 21);
        trayMenu.Renderer = new MenuRenderer(dark);
        foreach (var prompt in OwnedForms.OfType<ConnectPrompt>()) prompt.ApplyTheme(dark);
        foreach (var window in extensionWindows.Values) window.ApplyTheme(dark);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Program.RestoreWindowMessage) { RestoreWindow(); return; }
        if (m.Msg == 0x001A && ready && config.Theme == "system")
            BeginInvoke(() => { ApplyTheme(); Publish(); });
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            quitting = true;
            lifetime.Cancel();
            extensionShutdown.Cancel();
            foreach (var server in servers.Values) server.ClearSshCredential();
            foreach (var window in extensionWindows.Values.ToArray()) window.Dispose();
            monitor.Dispose();
            tray?.Dispose();
            trayMenu.Dispose();
            updates?.Dispose();
            lifetime.Dispose();
            extensionShutdown.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class MenuRenderer(bool dark) : ToolStripProfessionalRenderer
{
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected) return;
        using var brush = new SolidBrush(dark ? Color.FromArgb(49, 53, 54) : Color.FromArgb(237, 243, 218));
        e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
    }
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
}

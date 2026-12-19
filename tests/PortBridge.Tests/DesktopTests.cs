using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace PortBridge;

internal sealed partial class DesktopTests(MainForm form, string output, JsonElement fixture)
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr window, int msg, IntPtr w, IntPtr l);

    private sealed class Startup : IStartupManager
    {
        public bool IsEnabled { get; private set; }
        public void SetEnabled(bool enabled) => IsEnabled = enabled;
    }

    public static void Run(string fixturePath, string output, string? secondFixture = null)
    {
        Directory.CreateDirectory(output);
        using var manifest = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var f = manifest.RootElement;
        using var second = secondFixture == null ? null : JsonDocument.Parse(File.ReadAllText(secondFixture));
        var root = Directory.CreateTempSubdirectory("PortBridge-desktop-");
        var store = new ConfigStore(root.FullName);
        var local = root.CreateSubdirectory("Documents");
        File.WriteAllText(Path.Combine(local.FullName, "部署记录.txt"), "PortBridge");
        local.CreateSubdirectory("网站资源");
        var direct = f.TryGetProperty("sourcePort", out _);
        if (direct) SeedDirect(store, f);
        else if (second != null) SeedWorkspace(store, f, second.RootElement);
        using var window = new MainForm(store, new Startup(), startInTray: true, allowStartupUpdateCheck: false)
        {
            ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-6000, 0),
            InitialLocalFolder = local.FullName, Confirm = _ => true
        };
        Exception? failure = null;
        var checks = new DesktopTests(window, output, f);
        window.Shown += async (_, _) =>
        {
            try
            {
                if (window.Visible) throw new Exception("Login launch did not start in tray");
                await checks.Restore();
                await window.Loaded.Task.WaitAsync(TimeSpan.FromSeconds(30));
                var run = direct ? checks.ExerciseDirect() :
                    second == null ? checks.Exercise(store) : checks.ExerciseWorkspace(second.RootElement);
                await run.WaitAsync(TimeSpan.FromSeconds(180));
            }
            catch (Exception error)
            {
                failure = error;
                if (window.Loaded.Task.IsCompletedSuccessfully)
                {
                    await checks.Capture("failure");
                    Console.WriteLine(await checks.JS("document.body.innerText.slice(0,900)"));
                }
            }
            finally { window.Confirm = _ => true; await window.ExitApp(); }
        };
        Application.Run(window);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        if (!window.Loaded.Task.IsCompletedSuccessfully) throw new Exception("Workspace did not start.");
        Console.WriteLine("PASS: live WebView2 + native host, real loopback protocol sessions");
    }

    private Task<string> JS(string code) => form.Browser.CoreWebView2.ExecuteScriptAsync(code);

    private static async Task Until(Func<bool> condition, string message, int timeout = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(timeout);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new Exception(message);
            await Task.Delay(50);
        }
    }

    private async Task Restore()
    {
        if (!PostMessage(form.Handle, Program.RestoreWindowMessage, IntPtr.Zero, IntPtr.Zero))
            throw new Exception("Failed to send the second-instance message");
        await Until(() => form.Visible, "Restore from tray failed");
    }

    private async Task<ConnectPrompt> Prompt(string name, string title)
    {
        ConnectPrompt? Find() => form.OwnedForms.OfType<ConnectPrompt>().FirstOrDefault(p =>
            p.Text == title && p.Controls.OfType<Label>().Any(l => l.Text == name));
        await Until(() => Find() != null, "Missing native prompt " + title + " · " + name);
        return Find()!;
    }

    private async Task Authenticate(string name, string protocol)
    {
        var prompt = await Prompt(name, "连接 " + protocol);
        var input = prompt.Controls.OfType<TextBox>().Single();
        if (!input.UseSystemPasswordChar) throw new Exception("Clear-text password field");
        input.Text = fixture.GetProperty("password").GetString()!;
        prompt.Controls.OfType<Button>().Single(b => b.Text == "连接").PerformClick();
    }

    private async Task Wait(string expression)
    {
        var until = DateTime.UtcNow.AddSeconds(12);
        do
        {
            if (await JS("Boolean(" + expression + ")") == "true") return;
            await Task.Delay(80);
        } while (DateTime.UtcNow < until);
        throw new Exception("Timed out waiting for " + expression);
    }

    private async Task Click(string selector)
    {
        var item = $"visible({JsonSerializer.Serialize(selector)})";
        await Wait(item + " && !" + item + ".disabled");
        await JS(item + ".click()");
    }

    private async Task Capture(string label)
    {
        await Task.Delay(350);
        using var image = File.Create(Path.Combine(output, label + ".png"));
        await form.Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
    }

    private async Task<object?> Call(string action, string profileId = "", object? data = null, string sessionId = "") =>
        await form.DispatchAsync(new Command(action, "", profileId, sessionId, JsonSerializer.SerializeToElement(data ?? new { })));

    private static int ReservePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task Exercise(ConfigStore store)
    {
        await JS("""
            window.visible = selector => [...document.querySelectorAll(selector)].find(n => n.getClientRects().length)
            """);
        await Wait("document.querySelector('form.editor')");
        var web = form.Browser.CoreWebView2;
        var blocked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        web.NavigationStarting += (_, e) => blocked.TrySetResult(e.Cancel);
        web.Navigate("https://foreign.invalid/");
        if (!await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5)) || web.Source != MainForm.UiUrl)
            throw new Exception("Non-app navigation allowed");
        Console.WriteLine("PASS: startup hidden, second-instance restore, external navigation blocked.");
        await Call("app.theme", data: new { theme = "light" });
        await Capture("new-light");
        await Call("app.theme", data: new { theme = "dark" });
        await Capture("new-dark");
        var user = fixture.GetProperty("username").GetString()!;
        var port = fixture.GetProperty("sshPort").GetInt32();
        var host = "127.0.0.1";
        var input = JsonSerializer.Serialize(new[] { "开发工作站", host, port.ToString(), user });
        await JS($$"""
            document.querySelectorAll('.editor .fields input').forEach((e,i)=>{
                e.value={{input}}[i]; e.dispatchEvent(new Event('input',{bubbles:true}));
            })
            """);
        await Click(".editor .primary");
        await Wait("visible('.workspace h1')?.textContent==='开发工作站'");
        var a = store.Load().SelectedId;
        var b = (string)(await Call("profile.save", data: new
        {
            profile = new { id = "", name = "测试环境", kind = "ssh", host, port, user, auth = "password" }
        }))!;
        await Wait("visible('.workspace h1')?.textContent==='测试环境'");
        var pendingA = Call("ssh.connect", a);
        var promptA = await Prompt("开发工作站", "连接 SSH");
        var filesB = Call("file.connect", b);
        await Authenticate("测试环境", "SFTP");
        var trust = await Prompt("测试环境", "核对服务器身份");
        var fingerprint = fixture.GetProperty("fingerprint").GetString()!;
        if (!trust.Controls.OfType<Label>().Any(l => l.Text.Contains(fingerprint)))
            throw new Exception("Native prompt fingerprint mismatch");
        trust.Controls.OfType<Button>().Single(btn => btn.Text == "核对并信任").PerformClick();
        var fileB = (string)(await filesB)!;
        await Call("file.list", b, new { remote = true, path = "/" }, fileB);
        if (!promptA.Visible) throw new Exception("Connecting B dismissed A");
        await Call("profile.disconnect", a);
        try { await pendingA; throw new Exception("Cancelled connection was completed"); }
        catch (OperationCanceledException) { }
        var config = store.Load();
        if (config.TrustedHosts[$"{host}:{port}"] != fingerprint ||
            await Task.Run(() => form.VerifyHost(config.Profiles[0], $"{host}:{port}", "SHA256:changed", CancellationToken.None)))
            throw new Exception("An altered fingerprint was accepted");
        Console.WriteLine("PASS: simultaneous native SSH/SFTP prompts, trust on first use, fingerprint change rejection and scoped cancellation.");
        await Click(".workspace .empty-service .primary");
        await Authenticate("测试环境", "SSH");
        await Wait("visible('.terminal-view')?.innerText.includes('ready')");
        await Click("button[aria-label='新建终端']");
        await Wait("document.querySelectorAll('.terminal-view').length===2 && visible('.terminal-view')?.innerText.includes('ready')");
        await Call("profile.select", a);
        await Wait("visible('.workspace h1')?.textContent==='开发工作站'");
        await Click(".workspace .empty-service .primary");
        await Authenticate("开发工作站", "SSH");
        await Wait("visible('.terminal-view')?.innerText.includes('ready')");
        await Click("button[aria-label='新建终端']");
        await Wait("document.querySelectorAll('.terminal-view').length===4 && visible('.terminal-view')?.innerText.includes('ready')");
        await JS("""
            window.paste = text => {
                const clipboardData = new DataTransfer();
                clipboardData.setData('text/plain',text);
                visible('.terminal-view textarea').dispatchEvent(new ClipboardEvent('paste', {clipboardData,bubbles:true,cancelable:true}));
            };
            paste('echo 待取消\necho 不执行');
            """);
        await Wait("visible('dialog .prompt-body')?.innerText.includes('待取消')");
        await Click("dialog footer.actions button:first-child");
        await JS("""
            paste('echo 远程终端已连接\necho 正在检查服务\r');
            """);
        await Click("dialog footer.actions button.primary");
        await Wait("visible('.terminal-view').innerText.includes('正在检查服务')");
        if (await JS("visible('.terminal-view').innerText.includes('待取消')") != "false")
            throw new Exception("Cancelled paste reached the SSH stream");
        await JS("""
            const input = visible('.terminal-view textarea');
            input.value='echo 终端测试';
            input.dispatchEvent(new InputEvent('input',{inputType:'insertText',data:input.value,bubbles:true}));
            """);
        await Wait("visible('.terminal-view').innerText.includes('终端测试')");
        await Capture("terminal-dark");
        Console.WriteLine("PASS: two live servers, four xterm panes, Chinese input and multi-line paste confirm/cancel.");
        var aa = (string)(await Call("ssh.connect", a))!;
        var bb = (string)(await Call("ssh.connect", b))!;
        if (aa == bb) throw new Exception("SSH connection IDs not isolated");
        var shared = ReservePort();
        var extra = ReservePort();
        var keep = ReservePort();
        var targetPort = fixture.GetProperty("httpPort").GetInt32();
        async Task<string> AddRule(string id, string name, int localPort) => (string)(await Call("rule.save", id,
            new { rule = new { id = "", name, localPort, targetPort, targetHost = host, enabled = true, protocol = "http", path = "/" } }))!;
        await AddRule(a, "管理控制台", shared);
        var previous = await AddRule(b, "部署服务", keep);
        await AddRule(b, "调试接口", extra);
        await AddRule(b, "管理控制台", shared);
        await Call("forward.start", a, sessionId: aa);
        await Call("forward.start", b, new { ruleId = previous }, bb);
        await Click(".workspace .tabs button:nth-child(2)");
        await Authenticate("开发工作站", "SFTP");
        await Wait("visible('.file-list') && visible('.files')?.innerText.includes('连接验证.txt')");
        await Capture("files-dark");
        await Call("app.theme", data: new { theme = "light" });
        await Capture("files-light");
        var fileA = (string)(await Call("file.connect", a))!;
        var sample = "资料 &copy; " + Guid.NewGuid().ToString("N")[..5];
        await Call("file.mkdir", a, new { remote = true, parent = "/", name = sample }, fileA);
        await Click(".file-manager button[title='刷新']");
        await Wait($"visible('.files').innerText.includes({JsonSerializer.Serialize(sample)})");
        await Call("file.delete", a, new { remote = true, paths = new[] { "/" + sample } }, fileA);
        form.PickDownload = _ => form.InitialLocalFolder;
        await Click(".file-manager .file-row:has([title='连接验证.txt'])");
        await Click(".file-manager button[title='下载所选']");
        await Wait("visible('dialog .source-list')?.innerText.includes('连接验证.txt')");
        await Click("dialog .primary");
        var downloaded = Path.Combine(form.InitialLocalFolder, "连接验证.txt");
        await Until(() => File.Exists(downloaded), "Small transfer did not complete");
        await Call("file.transfer", b, new { upload = false, sources = new[] { "/慢速传输.bin" },
            destination = form.InitialLocalFolder, conflict = "skip" }, fileB);
        var large = Path.Combine(form.InitialLocalFolder, "慢速传输.bin");
        bool InProgress() => Directory.EnumerateFiles(form.InitialLocalFolder, ".portbridge-*.part").Any();
        await Until(InProgress, "Large download did not start");
        await Call("profile.select", b);
        await Wait("visible('.workspace h1')?.textContent==='测试环境'");
        await Click(".workspace .tabs button:nth-child(3)");
        await Click(".rule-tools button.primary");
        await Wait("document.querySelector('.toast')?.innerText.includes('占用')");
        await Wait("visible('.rules').querySelector('.rule-row:last-child').innerText.includes('启动失败')");
        await Capture("conflict-light");
        if (!InProgress()) throw new Exception("Conflict did not occur during transfer");
        await Click(".toast button");
        if (await JS("visible('.rules').querySelectorAll('button[aria-label=\"打开\"]:enabled').length") != "1")
            throw new Exception("Another profile's HTTP mapping could be opened");
        string? opened = null;
        form.OpenLink = url => opened = url;
        await Click(".rules button[aria-label='打开']:enabled");
        await Until(() => opened != null, "Browser dispatch skipped");
        if (opened != $"http://127.0.0.1:{keep}/" || web.Source != MainForm.UiUrl)
            throw new Exception("Forwarded web content sent to embedded UI or wrong port");
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        foreach (var local in new[] { shared, keep })
            if (await http.GetStringAsync($"http://127.0.0.1:{local}") != "PORTBRIDGE_OK") throw new Exception("Existing forwarding failed");
        using (var reclaimed = new TcpListener(IPAddress.Loopback, extra)) reclaimed.Start();
        if (!File.Exists(downloaded) || File.ReadAllText(downloaded) != "PortBridge") throw new Exception("Background download failed");
        Console.WriteLine("PASS: SFTP transfer during workspace switch, rollback only new listeners and preserve other sessions.");
        await Click(".activity-header button:first-child");
        await Wait("visible('.activity-body').innerText.includes('慢速传输.bin')");
        await Capture("transfer-light");
        await Click(".activity-header button:first-child");
        foreach (var zoom in new[] { 1.0, 1.5, 2.0 })
        {
            form.Browser.ZoomFactor = zoom;
            await Capture("scale-" + (int)(100*zoom));
            await Wait("document.documentElement.scrollWidth<=window.innerWidth");
        }
        form.Browser.ZoomFactor = 1.0;
        form.Size = form.MinimumSize;
        await Capture("compact");
        form.Size = new Size(1240,820);
        await Call("app.theme", data: new { theme = "system" });
        await Click(".workspace .tabs button:first-child");
        await Wait("visible('.terminal-view')?.innerText.includes('ready')");
        await JS("paste('echo 切换成功')");
        await Wait("visible('.terminal-view')?.innerText.includes('切换成功')");
        await Call("profile.select", a);
        await Click(".workspace .tabs button:first-child");
        await Wait("visible('.terminal-view')?.innerText.includes('终端测试')");
        if (await JS("visible('.terminal-view').innerText.includes('切换成功')") != "false")
            throw new Exception("Input crossed between profiles");
        var localData = await JS("[JSON.stringify(localStorage), JSON.stringify(sessionStorage), document.body.innerText]");
        if (localData.Contains(fixture.GetProperty("password").GetString()!)) throw new Exception("Web storage contains credentials");
        var sawImpact = false;
        form.Confirm = text => { sawImpact = text.Contains("终端 2") && text.Contains("开发工作站") && !text.Contains("测试环境"); return false; };
        try { await Call("profile.disconnect", a); throw new Exception("Ignored declined disconnect"); }
        catch (OperationCanceledException) when (sawImpact) { }
        form.Confirm = _ => true;
        await Call("app.hide");
        if (form.Visible) throw new Exception("Tray hide failed");
        var tray = form.RebuildTray();
        bool Scoped() => form.RebuildTray().Items.Cast<ToolStripItem>().Any(i => i.Text!.StartsWith("断开 开发工作站"));
        if (!Scoped()) throw new Exception("Tray omitted A");
        tray.Items.Cast<ToolStripItem>().Single(i => i.Text!.StartsWith("断开 开发工作站")).PerformClick();
        await Until(() => !Scoped(), "Tray disconnect failed");
        await Restore();
        if (await http.GetStringAsync($"http://127.0.0.1:{keep}") != "PORTBRIDGE_OK")
            throw new Exception("Disconnect A affected B");
        using (var free = new TcpListener(IPAddress.Loopback, shared)) free.Start();
        try
        {
            await Call("forward.start", b, sessionId: aa);
            throw new Exception("Stale SSH session accepted");
        }
        catch (InvalidOperationException) { }
        var next = Call("ssh.connect", a);
        await Authenticate("开发工作站", "SSH");
        if ((string)(await next)! == aa) throw new Exception("Reused SSH session ID");
        try
        {
            await Call("forward.start", a, sessionId: aa);
            throw new Exception("Old session accepted after reconnect");
        }
        catch (InvalidOperationException) { }
        var ftp = (string)(await Call("profile.save", data: new
        {
            profile = new { id = "", name = "本机文件站", kind = "ftp", host, port = fixture.GetProperty("ftpPort").GetInt32(), user, auth = "password" }
        }))!;
        await Wait("visible('.file-manager .file-tabs .active')?.innerText.includes('本机文件站')");
        await Click(".file-manager .pane-login .primary");
        var plain = await Prompt("本机文件站", "连接 FTP");
        if (!plain.Controls.OfType<Label>().Any(l => l.Text.Contains("明文传输")) ||
            plain.AcceptButton is not Button { Text: "取消" })
            throw new Exception("Missing plaintext FTP warning before login");
        plain.Controls.OfType<TextBox>().Single().Text = fixture.GetProperty("password").GetString()!;
        plain.Controls.OfType<Button>().Single(btn => btn.Text == "仍然连接").PerformClick();
        await Wait("!visible('.workspace .tabs') && visible('.files')?.innerText.includes('连接验证.txt')");
        await Capture("ftp");
        await Call("profile.disconnect", ftp);
        await Click(".side-bottom > button");
        await Wait("visible('.preferences')");
        await Click("button[aria-label='登录 Windows 后启动']");
        await Wait("visible('button[aria-label=\"登录 Windows 后启动\"]').getAttribute('aria-checked')==='true'");
        await Click("button[aria-label='启动时检查更新']");
        await Wait("visible('button[aria-label=\"启动时检查更新\"]').getAttribute('aria-checked')==='false'");
        if (store.Load() is not { StartWithWindows: true, CheckUpdatesOnStartup: false, Theme: "system" })
            throw new Exception("Settings did not persist");
        await Capture("settings");
        Console.WriteLine("PASS: plaintext FTP consent before sign-in, file-only workspace, startup and update preferences.");
        await Until(() => File.Exists(large), "B did not finish downloading after tray disconnect", 70);
        if (new FileInfo(large).Length != 16 * 1024 * 1024 || InProgress()) throw new Exception("Partial download committed");
        await Call("profile.disconnectAll");
        using (var last = new TcpListener(IPAddress.Loopback, keep)) last.Start();
        if (File.ReadAllText(store.FilePath).Contains(fixture.GetProperty("password").GetString()!))
            throw new Exception("Persisted a password");
        Console.WriteLine("PASS: zoom, system theme, tray disconnect/restore, 16 MiB transfer, stale messages and all ports released.");
    }
}

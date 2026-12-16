using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace PortBridge;

internal sealed partial class DesktopTests
{
    // Serve the actual build outputs through the release client without publishing a test release.
    private sealed class ReleaseFiles : HttpMessageHandler
    {
        private const string Releases = "https://github.com/Nortea575/PortBridge/releases";
        internal bool Published = true;
        private readonly Dictionary<string, string> assets;
        private readonly string release;

        internal ReleaseFiles(string dist)
        {
            var catalog = Path.Combine(dist, ExtensionStore.CatalogName);
            using var index = JsonDocument.Parse(File.ReadAllBytes(catalog));
            assets = index.RootElement.GetProperty("extensions").EnumerateArray()
                .Select(item => item.GetProperty("asset").GetString()!).ToDictionary(name => name, name => Path.Combine(dist, name));
            assets.Add(ExtensionStore.CatalogName, catalog);
            release = JsonSerializer.Serialize(new[] { new {
                tag_name = "v1.2.0", html_url = Releases + "/tag/v1.2.0", draft = false, prerelease = false,
                assets = assets.Keys.Select(name =>
                {
                    using var file = File.OpenRead(assets[name]);
                    return new { name, browser_download_url = Releases + "/download/v1.2.0/" + name, state = "uploaded",
                        size = file.Length, digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(file)) };
                })
            } });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            if (uri.AbsoluteUri == UpdateCheckService.ReleasesApi)
            {
                var json = Published ? release : JsonSerializer.Serialize(new[] { new {
                    tag_name = "v1.1.0", html_url = Releases + "/tag/v1.1.0", draft = false, prerelease = false, assets = Array.Empty<object>()
                } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }
            var asset = assets.Keys.Single(n => uri.AbsoluteUri == Releases + "/download/v1.2.0/" + n);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(File.OpenRead(assets[asset]))
            });
        }
    }

    internal static void RunMarket(string dist, string captures, string? fixturePath)
    {
        Directory.CreateDirectory(captures);
        var root = Directory.CreateTempSubdirectory("PortBridge-market-");
        var store = new ConfigStore(root.FullName);
        using var loop = fixturePath == null ? null : JsonDocument.Parse(File.ReadAllText(fixturePath));
        var config = new AppConfig { Theme = "light" };
        if (loop != null)
        {
            var f = loop.RootElement;
            config.Profiles.Add(new ServerProfile
            {
                Name = "工作站", Host = "127.0.0.1", Port = f.GetProperty("sshPort").GetInt32(),
                User = f.GetProperty("username").GetString()!,
                Rules = [new PortRule { Name = "数据服务", LocalPort = ReservePort(), Protocol = "tcp",
                    TargetPort = f.GetProperty("httpPort").GetInt32() }]
            });
        }
        store.Save(config);
        var files = new ReleaseFiles(dist);
        using var client = new HttpClient(files);
        using var window = new MainForm(store, new Startup(), new UpdateCheckService(client), startInTray: true,
            allowStartupUpdateCheck: false)
        {
            ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-6000, 0),
            InitialLocalFolder = root.FullName, Confirm = _ => true,
            PickPackage = _ => Directory.GetFiles(dist, "PortBridge-db-*-win-x64.zip").Single()
        };
        Exception? failure = null;
        var tests = new DesktopTests(window, captures, loop?.RootElement ?? default);
        window.Shown += async (_, _) =>
        {
            try
            {
                await tests.Restore();
                await window.Loaded.Task.WaitAsync(TimeSpan.FromSeconds(30));
                if (loop != null)
                {
                    var f = loop.RootElement;
                    window.Authentication = (_, _, _) => Task.FromResult(f.GetProperty("password").GetString()!);
                    window.VerifyHost = (_, _, key, _) => key == f.GetProperty("fingerprint").GetString();
                    var id = config.Profiles.Single().Id;
                    var session = (string)(await tests.Call("ssh.connect", id))!;
                    await tests.Call("forward.start", id, sessionId: session);
                }
                await tests.Market(root.FullName).WaitAsync(TimeSpan.FromSeconds(100));
                files.Published = false;
                await tests.Call("market.refresh");
                await tests.Wait("visible('.empty-market')");
                var confirmed = false;
                window.Confirm = prompt => { confirmed = prompt.Contains("SHA-256"); return false; };
                await tests.Call("market.import");
                if (!confirmed || Directory.Exists(Path.Combine(root.FullName, "Extensions", "db")))
                    throw new Exception("Local package consent was bypassed.");
                window.Confirm = _ => true;
                await tests.Click("#import-extension");
                await tests.Wait("visible('.open-extension')");
                await tests.Capture("local");
                await tests.Click(".market-controls .negative");
                await tests.Wait("visible('.empty-market')");
                Console.WriteLine("PASS: missing catalog, local ZIP confirmation, rejection, installation and cleanup");
            }
            catch (Exception e)
            {
                failure = e;
                Console.WriteLine(await tests.JS("document.body.innerText.slice(-500)"));
                await tests.Capture("market-failure");
            }
            finally { window.Confirm = _ => true; await window.ExitApp(); }
        };
        Application.Run(window);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task Market(string directory)
    {
        await JS("window.visible = s=>document.querySelector(s)");
        await Click(".side-bottom > button");
        await Click("#show-market");
        await Wait("visible('.install-extension')");
        await Capture("market");
        await Click(".install-extension");
        await Wait("visible('.open-extension')");
        await Capture("installed");
        await Call("market.open", data: new { id = "db" });
        var window = Application.OpenForms.OfType<ExtensionWindow>().Single();
        window.ShowInTaskbar = false;
        window.Location = new Point(-6000, 0);
        await Until(() => window.Browser.CoreWebView2 != null, "Extension WebView failed to start", 30);
        var web = window.Browser.CoreWebView2;
        Task<string> Db(string script) => web.ExecuteScriptAsync(script);
        async Task Need(string expression)
        {
            for (var i = 0; i < 180; i++)
            {
                if (await Db("Boolean(" + expression + ")") == "true") return;
                await Task.Delay(80);
            }
            throw new Exception("DB timeout: " + expression + " " + await Db("document.body.innerText.slice(-500)"));
        }
        async Task ClickDb(string selector)
        {
            var el = "document.querySelector('" + selector + "')";
            await Need(el + " && !" + el + ".disabled");
            await Db(el + ".click()");
        }
        async Task Input(string selector, string text)
        {
            await Need($"document.querySelector('{selector}')");
            await Db($"{{const input=document.querySelector('{selector}');input.value={JsonSerializer.Serialize(text)};input.dispatchEvent(new Event('input',{{bubbles:true}}))}}");
        }
        async Task Save(string label)
        {
            await Task.Delay(800);
            using var image = File.Create(Path.Combine(output, label + ".png"));
            await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
        }

        await Need("document.querySelector('#engine-sqlite') && document.documentElement.dataset.theme==='light'");
        if (fixture.ValueKind == JsonValueKind.Object)
        {
            await Need("document.querySelector('#forward').innerText.includes('工作站 · 数据服务 · 127.0.0.1:')");
            await Db("{const picker=document.querySelector('#forward');picker.selectedIndex=1;picker.dispatchEvent(new Event('change'))}");
            await Need("document.querySelector('.port input').disabled");
            Console.WriteLine("PASS: DB client selects a live loopback SSH TCP forward");
        }
        await Save("login");
        await ClickDb("#engine-sqlite");
        await Input("#database", Path.Combine(directory, "作品.db"));
        await ClickDb(".local input[type=checkbox]");
        await ClickDb("#connect");
        await Input("#sql", "CREATE TABLE albums (id INTEGER PRIMARY KEY, title TEXT NOT NULL, year INTEGER);\n" +
            "INSERT INTO albums (title, year) VALUES ('春晓', 2024), ('山海之间', 2025), ('雨后', 2026);\nSELECT * FROM albums;");
        await ClickDb("#run");
        await Need("document.querySelector('.object-list button') && document.body.innerText.includes('山海之间')");
        await Save("sql");
        await ClickDb(".object-list button");
        await ClickDb("#begin");
        await Need("document.querySelector('#rollback')");
        await ClickDb("#insert");
        await Input("#field-1", "夏夜");
        await Input("#field-2", "2026");
        await ClickDb("#save-row");
        await Need("document.body.innerText.includes('夏夜') && !document.querySelector('#save-row')");
        await ClickDb(".panel > .grid tbody tr:last-child");
        await ClickDb("#update");
        await Input("#field-1", "夏夜合奏");
        await ClickDb("#save-row");
        await Need("document.body.innerText.includes('夏夜合奏') && !document.querySelector('#save-row')");
        await Call("app.theme", data: new { theme = "dark" });
        await Need("document.documentElement.dataset.theme==='dark'");
        await Need("!document.querySelector('#rollback').disabled");
        await Save("table");
        var refused = false;
        form.Confirm = _ => { refused = true; return false; };
        await form.ExitApp();
        if (!refused || window.IsDisposed) throw new Exception("Closing with an open transaction lost work.");
        form.Confirm = _ => true;
        await ClickDb("#rollback");
        await ClickDb("#confirm");
        await Need("document.querySelector('#begin') && document.body.innerText.includes('山海之间') && !document.body.innerText.includes('夏夜合奏')");
        await ClickDb("#begin");
        await Need("document.querySelector('#commit')");
        await ClickDb(".panel > .grid tbody tr:last-child");
        await ClickDb("#delete");
        await ClickDb("#save-row");
        await Need("document.querySelectorAll('.panel > .grid tbody tr').length===2");
        await ClickDb("#commit");
        await ClickDb("#confirm");
        await Need("document.querySelector('#begin') && document.querySelectorAll('.panel > .grid tbody tr').length===2");
        await ClickDb(".panel .tabs button:first-child");
        await ClickDb("#begin");
        await Need("document.querySelector('#rollback')");
        await Input("#sql", "ROLLBACK; SELECT * FROM albums;");
        await ClickDb("#run");
        await Need("document.querySelector('#begin') && document.querySelector('#transaction-warning') && document.body.innerText.includes('山海之间')");
        await Save("transaction");
        window.Close();
        await Until(() => window.IsDisposed, "Extension did not close");
        await Click(".market-controls .negative");
        await Wait("visible('.install-extension') && !visible('.open-extension')");
        if (!File.Exists(Path.Combine(directory, "作品.db")) || Directory.Exists(Path.Combine(directory, "Extensions", "db")))
            throw new Exception("Uninstall did not preserve the database or remove the package.");
        Console.WriteLine("PASS: WebView2 market, verified ZIP, worker, SQLite query, grid CRUD, close guard, rollback, commit, themes and uninstall");
    }
}

using System.Net;
using System.Text.Json;
using Microsoft.Win32;
using PortBridge;

internal static class Program
{
    private static int assertions;
    private static void Check(bool value, string message)
    {
        assertions++;
        if (!value) throw new Exception(message);
    }
    private static void Reject(Action action, string message)
    {
        try { action(); } catch (InvalidOperationException) { assertions++; return; }
        throw new Exception(message);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            ModelTests();
            StartupManagerTests();
            UpdateServiceTests().GetAwaiter().GetResult();
            UpdateTests.RunAsync().GetAwaiter().GetResult();
            ExtensionTests.Run();
            ExtensionHostTests.Run();
            SessionTests.Run().GetAwaiter().GetResult();
            FileTests.Run().GetAwaiter().GetResult();
            SyncTests.RunAsync().GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {assertions} model, startup, import/export, origin and update assertions + session and file suites");
            if (args is ["--integration", var manifest])
            {
                SessionTests.RunIntegration(manifest).GetAwaiter().GetResult();
                Console.WriteLine("PASS: loopback SSH, PTY, multi-host rollback");
                FileTests.IntegrationAsync(manifest).GetAwaiter().GetResult();
                Console.WriteLine("PASS: loopback SFTP, FTP, explicit FTPS");
            }
            else if (args is ["--direct", var direct]) DirectTests.RunAsync(direct).GetAwaiter().GetResult();
            else if (args is ["--desktop", var fixture, var output])
                DesktopTests.Run(fixture, output);
            else if (args is ["--market", var dist, var captures, ..] && args.Length <= 4)
                DesktopTests.RunMarket(dist, captures, args.ElementAtOrDefault(3));
            else if (args is ["--workspace", var first, var second, var screenshots])
                DesktopTests.Run(first, screenshots, second);
            else if (args.Length > 0) throw new ArgumentException("Use --integration <fixture.json>, --direct <fixture.json>, --desktop <fixture.json> <output>, --market <dist> <output> [fixture.json] or --workspace <first.json> <second.json> <output>");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    private static void ModelTests()
    {
        var p = new ServerProfile { Name = "Test", Host = "example.invalid", User = "tester", Rules = new() { new PortRule() } };
        p.Validate();
        var connectionOnly = new ServerProfile { Name = "No rules yet", Host = "example.invalid", User = "tester", Rules = new() };
        connectionOnly.ValidateConnection();
        connectionOnly.Validate();
        Check(connectionOnly.DefaultPage == "auto", "Missing legacy profile default");
        connectionOnly.DefaultPage = "files";
        Check(MainForm.ParseImport(MainForm.ExportJson(connectionOnly)).DefaultPage == "files", "Lost file landing page");
        connectionOnly.Kind = "ftps";
        connectionOnly.DefaultPage = "terminal";
        Reject(() => connectionOnly.ValidateConnection(), "Non-SSH terminal landing page accepted");
        Check(!MainForm.IsTrustedOrigin("https://portbridge.local.example/index.html"), "Untrusted origin accepted");
        Check(!MainForm.IsTrustedOrigin("https://portbridge.local/other.html"), "Other page accepted");
        Check(MainForm.IsTrustedOrigin(MainForm.UiUrl), "Application origin rejected");
        var privateProfile = new ServerProfile { Name = "Private", Host = "host.invalid", User = "tester", Auth = "key",
            KeyPath = @"D:\private\sample.key", Rules = new() { new PortRule() } };
        var exported = MainForm.ExportJson(privateProfile);
        Check(!exported.Contains("KeyPath") && !exported.Contains("sample.key") && !exported.Contains("TrustedHosts"), "Unsafe export");
        var external = MainForm.ParseImport(JsonSerializer.Serialize(privateProfile));
        Check(external.KeyPath == "" && external.Id != privateProfile.Id && external.Rules[0].Id != privateProfile.Rules[0].Id, "Unsafe import");
        Check(MainForm.ParseImport(exported).Auth == "key", "Key import failed");
        p.Rules.Add(new PortRule()); Reject(p.Validate, "Duplicate local port accepted");
        p.Rules[1].Enabled = false; p.Validate();
        p.Rules[0].TargetPort = 0; Reject(p.Validate, "Invalid port accepted"); p.Rules[0].TargetPort = 8080;
        var rule = p.Rules[0]; rule.Path = "/vnc.html?path=websockify&autoconnect=1";
        Check(rule.BrowserUrl() == "http://127.0.0.1:18080/vnc.html?path=websockify&autoconnect=1", "URL changed");
        Check(rule.LocalEndpoint() == "http://127.0.0.1:18080/vnc.html?path=websockify&autoconnect=1", "Copyable web endpoint lost its query string");
        rule.Path = "//example.com"; Reject(() => rule.BrowserUrl(), "External URL accepted");
        rule.Path = "/\\example.com"; Reject(() => rule.BrowserUrl(), "Backslash URL accepted");
        rule.Protocol = "tcp"; Reject(() => rule.BrowserUrl(), "TCP opened as HTTP");
        rule.Path = "/"; rule.Protocol = "http";
        rule.Path = "//invalid"; Reject(rule.Validate, "Invalid HTTP path passed rule validation");
        rule.Path = "/";
        var dir = Path.Combine(Path.GetTempPath(), "PortBridge-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigStore(dir);
            var c = new AppConfig { Profiles = new() { p } };
            store.Save(c);
            Check(store.Load().Profiles[0].Rules.Count == 2, "Rules not persisted");
            store.Save(c);
            using var json = JsonDocument.Parse(File.ReadAllText(store.FilePath));
            var storedProfile = json.RootElement.GetProperty("Profiles")[0];
            Check(!storedProfile.EnumerateObject().Any(x => x.Name is "Password" or "Secret" or "Passphrase"), "Secret field persisted");
            File.WriteAllText(store.FilePath, "{\"Profiles\":[],\"SelectedId\":\"\",\"TrustedHosts\":{}}");
            var legacy = store.Load();
            Check(!legacy.StartWithWindows && legacy.CheckUpdatesOnStartup, "Legacy settings defaults changed");
            File.Delete(store.FilePath);
            File.WriteAllText(store.LegacyFilePath, """
                {"Profiles":[{"Id":"empty","Name":"新服务器","Host":"","User":"","Rules":[]},
                             {"Id":"kept","Name":"文件服务器","Host":"localhost","User":"demo","Rules":[]}],
                 "SelectedId":"empty","TrustedHosts":{"localhost:22":"SHA256:example"}}
                """);
            var untouched = File.ReadAllBytes(store.LegacyFilePath);
            var migrated = store.Load();
            Check(migrated.Profiles.Single().DefaultPage == "auto" && migrated.SelectedId == "kept"
                && store.Load().TrustedHosts["localhost:22"] == "SHA256:example"
                && File.ReadAllBytes(store.LegacyFilePath).SequenceEqual(untouched), "Legacy empty server broke migration");
            migrated.Profiles[0].DefaultPage = "files";
            store.Save(migrated);
            Check(store.Load().Profiles[0].DefaultPage == "files", "Default page lost on reload");
            File.WriteAllText(store.FilePath, "invalid-json");
            try { store.Load(); throw new Exception("Invalid configuration accepted"); } catch (JsonException) { assertions++; }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static void StartupManagerTests()
    {
        var subKey = $@"Software\PortBridge.Tests\{Guid.NewGuid():N}\Run";
        var exe = @"C:\Program Files\PortBridge\PortBridge.exe";
        try
        {
            var manager = new WindowsStartupManager(subKey, () => exe);
            Check(!manager.IsEnabled, "Startup entry should start disabled");
            manager.SetEnabled(true);
            using (var key = Registry.CurrentUser.OpenSubKey(subKey, writable: false))
            {
                var command = key?.GetValue(WindowsStartupManager.ValueName) as string;
                Check(command == "\"C:\\Program Files\\PortBridge\\PortBridge.exe\" --startup", "Startup command was not quoted or missing startup switch");
            }
            Check(manager.IsEnabled, "Startup manager did not recognize its command");
            manager.SetEnabled(false);
            Check(!manager.IsEnabled, "Startup entry was not removed");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(subKey[..subKey.LastIndexOf('\\')], throwOnMissingSubKey: false); }
    }

    private static async Task UpdateServiceTests()
    {
        var newer = """
        [{"tag_name":"v0.4.1","draft":false,"prerelease":false,"html_url":"https://github.com/Nortea575/PortBridge/releases/tag/v0.4.1","assets":[
          {"name":"PortBridge-0.4.1-Setup-arm64.exe","browser_download_url":"https://github.com/Nortea575/PortBridge/releases/download/v0.4.1/PortBridge-0.4.1-Setup-arm64.exe"},
          {"name":"PortBridge-0.4.1-Setup-x64.exe","browser_download_url":"https://github.com/Nortea575/PortBridge/releases/download/v0.4.1/PortBridge-0.4.1-Setup-x64.exe"},
          {"name":"PortBridge-0.4.1-Setup-x86.exe","browser_download_url":"https://github.com/Nortea575/PortBridge/releases/download/v0.4.1/PortBridge-0.4.1-Setup-x86.exe"}
        ]}]
        """;
        var available = await CheckRelease(newer);
        using (var releaseClient = new HttpClient(new ResponseHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(newer) }))))
        using (var service = TestUpdateService(releaseClient))
        {
            var stable = new Version(0, 4, 1, 0);
            Check((await service.CheckAsync(stable, isPrerelease: true)).Status == UpdateCheckStatus.UpdateAvailable,
                "Stable release of same version did not supersede candidate");
            Check((await service.CheckAsync(stable)).Status == UpdateCheckStatus.UpToDate, "Stable version offered itself");
        }
        Check(available.Status == UpdateCheckStatus.UpdateAvailable, "New stable release was not found");
        Check(available.Message.Contains("0.4.1", StringComparison.Ordinal), "Update version display was not normalized");
        Check(available.UpdateUri?.AbsoluteUri.EndsWith("PortBridge-0.4.1-Setup-x64.exe", StringComparison.Ordinal) == true, "Wrong setup architecture was selected");

        var olderAndPrerelease = """
        [
          {"tag_name":"v99.0.0-beta","draft":false,"prerelease":true,"html_url":"https://github.com/Nortea575/PortBridge/releases/tag/v99.0.0-beta","assets":[]},
          {"tag_name":"v0.2.0","draft":false,"prerelease":false,"html_url":"https://github.com/Nortea575/PortBridge/releases/tag/v0.2.0","assets":[]}
        ]
        """;
        var current = await CheckRelease(olderAndPrerelease);
        Check(current.Status == UpdateCheckStatus.UpToDate, "Older or prerelease release produced a false update alert");
        Check(current.UpdateUri == null, "Up-to-date response unexpectedly exposed a download link");

        var noX64 = """
        [{"tag_name":"v0.4.0","draft":false,"prerelease":false,"html_url":"https://github.com/Nortea575/PortBridge/releases/tag/v0.4.0","assets":[
          {"name":"PortBridge-0.4.0-Setup-arm64.exe","browser_download_url":"https://github.com/Nortea575/PortBridge/releases/download/v0.4.0/PortBridge-0.4.0-Setup-arm64.exe"}
        ]}]
        """;
        var fallback = await CheckRelease(noX64);
        Check(fallback.Status == UpdateCheckStatus.UpdateAvailable && fallback.UpdateUri?.AbsoluteUri == "https://github.com/Nortea575/PortBridge/releases/tag/v0.4.0", "Missing x64 Setup did not fall back to the release page");

        var malformed = await CheckRelease("[{\"tag_name\":\"v1.2.3-beta\",\"draft\":false,\"prerelease\":false,\"html_url\":\"https://github.com/Nortea575/PortBridge/releases/tag/v1.2.3-beta\"}]");
        Check(malformed.Status == UpdateCheckStatus.Failed, "Malformed stable release tag was accepted");
        var badJson = await CheckRelease("not json");
        Check(badJson.Status == UpdateCheckStatus.Failed, "Malformed JSON did not produce a retryable failure");

        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests })
        {
            var limited = await CheckResponse(new HttpResponseMessage(status));
            Check(limited.Status == UpdateCheckStatus.Failed, $"HTTP {(int)status} was not reported as retryable failure");
        }
        using (var offlineClient = new HttpClient(new ResponseHandler((_, _) => throw new HttpRequestException("offline"))))
        using (var service = TestUpdateService(offlineClient))
        {
            var offline = await service.CheckAsync(new Version(0, 3, 0));
            Check(offline.Status == UpdateCheckStatus.Failed && offline.Message.Contains("重试", StringComparison.Ordinal), "Offline failure did not offer retry guidance");
        }

        using (var slowClient = new HttpClient(new ResponseHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BlockingReadStream()) }))))
        using (var service = TestUpdateService(slowClient, TimeSpan.FromMilliseconds(120)))
        {
            var timedOut = await service.CheckAsync(new Version(0, 3, 0));
            Check(timedOut.Status == UpdateCheckStatus.Failed && timedOut.Message.Contains("超时", StringComparison.Ordinal), "Slow response body escaped the request timeout");
        }
    }

    private static async Task<UpdateCheckResult> CheckRelease(string body) => await CheckResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

    private static async Task<UpdateCheckResult> CheckResponse(HttpResponseMessage response)
    {
        using (response)
        using (var client = new HttpClient(new ResponseHandler((_, _) => Task.FromResult(response))))
        using (var service = TestUpdateService(client))
            return await service.CheckAsync(new Version(0, 3, 0));
    }

    private static UpdateCheckService TestUpdateService(HttpClient client, TimeSpan? timeout = null) =>
        new(client, new Uri("https://api.github.com/test/releases"), timeout ?? TimeSpan.FromSeconds(1));

    private sealed class ResponseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(Span<byte> buffer) => throw new NotSupportedException();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Wait(cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(Wait(cancellationToken));
        private static async Task<int> Wait(CancellationToken cancellationToken) { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false); return 0; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

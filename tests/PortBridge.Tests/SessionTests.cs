using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PortBridge;

internal static class SessionTests
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception(reason);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    public static Task Run()
    {
        var profile = new ServerProfile { Name = "A", Host = "one.invalid", User = "tester" };
        profile.Validate();
        var first = new PortRule();
        var second = new PortRule();
        profile.Rules.Add(first);
        profile.Rules.Add(second);
        Check(first.Id != second.Id, "Rules lost their unique identities.");
        profile.ValidateConnection();
        Reject<InvalidOperationException>(profile.Validate);
        second.Enabled = false;
        profile.Validate();
        first.Enabled = false;
        profile.Validate();
        foreach (var kind in new[] { "ftp", "ftps" })
        {
            var fileProfile = new ServerProfile { Kind = kind, Port = 21, Host = "two.invalid", User = "test" };
            fileProfile.ValidateConnection();
            fileProfile.Auth = "key";
            Reject<InvalidOperationException>(() => fileProfile.ValidateConnection(false));
        }

        var dir = Directory.CreateTempSubdirectory("portbridge-migrate-");
        try
        {
            var store = new ConfigStore(dir.FullName);
            Check(store.Load().Theme == "system", "New installs should follow the system.");
            var legacy = """
                {"Profiles":[
                    {"Id":"a","Name":"旧服务器","Host":"one.invalid","Port":2200,"User":"operator",
                     "Auth":"key","KeyPath":"unavailable-key","Rules":[{"Name":"网页","Path":"/?a=1","LocalPort":18080}]},
                    {"Id":"b","Name":"其他","Host":"two.invalid","User":"tester",
                     "Rules":[{"LocalPort":18080},{"LocalPort":18081,"Enabled":false}]}
                 ],"SelectedId":"b","TrustedHosts":{"one.invalid:2200":"SHA256:known"},
                 "StartWithWindows":true,"CheckUpdatesOnStartup":false}
                """;
            File.WriteAllText(store.LegacyFilePath, legacy);
            var migrated = store.Load();
            var a = migrated.Profiles[0];
            var b = migrated.Profiles[1];
            Check(a.Id == "a" && b.Id == "b" && migrated.SelectedId == "b", "Lost selected profile or IDs.");
            Check(migrated.Theme == "dark" && migrated.StartWithWindows && !migrated.CheckUpdatesOnStartup, "Preferences changed.");
            Check(a.Kind == "ssh" && a.Auth == "key" && a.KeyPath == "unavailable-key" && a.User == "operator"
                && migrated.TrustedHosts["one.invalid:2200"] == "SHA256:known", "Lost key settings or fingerprint.");
            Reject<InvalidOperationException>(() => a.ValidateConnection());
            Check(a.Rules[0].Path == "/?a=1" && a.Rules[0].LocalPort == b.Rules[0].LocalPort
                && b.Rules[0].Id != b.Rules[1].Id && !b.Rules[1].Enabled, "Rule migration changed addresses or flags.");
            Check(store.Load().Profiles[0].Rules[0].Id == a.Rules[0].Id, "Rule identity did not persist.");
            migrated.Theme = "light";
            store.Save(migrated);
            Check(store.Load().Theme == "light" && File.ReadAllText(store.LegacyFilePath) == legacy, "Legacy configuration was modified.");
            File.Delete(store.FilePath);
            const string placeholder = """
                {"Id":"empty","Name":"新服务器","Host":"","Port":22,"User":"","Auth":"password","KeyPath":"","Rules":[]}
                """;
            var withPlaceholder = $$"""
                {"Profiles":[{{placeholder}},
                    {"Id":"saved","Name":"工作站","Host":"work.invalid","Port":22,"User":"operator",
                     "Auth":"key","KeyPath":"missing-key","Rules":[{"LocalPort":18080},{"LocalPort":18081},
                     {"LocalPort":18082},{"LocalPort":18083},{"LocalPort":18084}]}],
                 "SelectedId":"saved","TrustedHosts":{"work.invalid:22":"SHA256:known"},
                 "StartWithWindows":false,"CheckUpdatesOnStartup":true}
                """;
            File.WriteAllText(store.LegacyFilePath, withPlaceholder);
            foreach (var loaded in new[] { store.Load(), store.Load() })
            {
                var saved = loaded.Profiles.Single();
                Check(loaded.SelectedId == "saved" && saved.Id == "saved" && saved.KeyPath == "missing-key" &&
                    loaded.TrustedHosts["work.invalid:22"] == "SHA256:known", "Placeholder migration changed server settings.");
                Check(saved.Rules.Where(r => r.Enabled).Select(r => r.LocalPort).SequenceEqual(Enumerable.Range(18080, 5)),
                    "Placeholder migration lost enabled rules.");
            }
            Check(File.ReadAllText(store.LegacyFilePath) == withPlaceholder, "Placeholder migration changed legacy data.");

            File.Delete(store.FilePath);
            File.WriteAllText(store.LegacyFilePath, $$"""{"Profiles":[{{placeholder}}],"SelectedId":"empty"}""");
            Check(store.Load() is { Profiles.Count: 0, SelectedId: "" }, "Empty legacy workspace did not reset selection.");
            File.Delete(store.FilePath);
            File.WriteAllText(store.LegacyFilePath, $$"""
                {"Profiles":[{{placeholder}},{"Id":"draft","Name":"未完成"},
                    {"Id":"rules","Rules":[{"Name":"已有映射"}]}],"SelectedId":"empty"}
                """);
            foreach (var loaded in new[] { store.Load(), store.Load() })
            {
                Check(loaded.SelectedId == "draft" && loaded.Profiles.Count == 2 &&
                    loaded.Profiles[0].Name == "未完成" && loaded.Profiles[1].Rules.Single().Name == "已有映射",
                    "An unfinished profile or its forwarding rule was discarded.");
                foreach (var draft in loaded.Profiles)
                    Reject<InvalidOperationException>(() => draft.ValidateConnection());
            }
            File.WriteAllText(store.FilePath, $$"""{"Profiles":[{{placeholder}}],"SelectedId":"empty"}""");
            Check(store.Load().Profiles.Single().Id == "empty", "Legacy placeholder filter ran on v2.");
            foreach (var broken in new[] { "{", "{}", """{"Profiles":[null]}""", """{"Profiles":null}""",
                         """{"Profiles":[{"Id":"a"},{"Id":"a"}]}""", """{"Profiles":[{"Host":null}]}""",
                         """{"Profiles":[{"Kind":"unknown"}]}""", """{"Profiles":[{"Port":0}]}""",
                         """{"Profiles":[{"Auth":"unknown"}]}""", """{"Profiles":[{"Kind":"ftp","Auth":"key"}]}""",
                         """{"Profiles":[{"Rules":[{"Id":"r"},{"Id":"r"}]}]}""" })
            {
                File.WriteAllText(store.FilePath, broken);
                Reject<JsonException>(() => store.Load());
                Check(File.ReadAllText(store.FilePath) == broken, "Overwrote malformed v2 configuration.");
            }
            File.Delete(store.FilePath);
            File.WriteAllText(store.LegacyFilePath, "{");
            Reject<JsonException>(() => store.Load());
            Check(!File.Exists(store.FilePath) && File.ReadAllText(store.LegacyFilePath) == "{", "Overwrote malformed legacy file.");
        }
        finally { dir.Delete(recursive: true); }
        return Task.CompletedTask;
    }

    public static async Task RunIntegration(string fixturePath)
    {
        using var config = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var fixture = config.RootElement;
        var password = fixture.GetProperty("password").GetString()!;
        var fingerprint = fixture.GetProperty("fingerprint").GetString()!;
        var a = new ServerProfile
        {
            Name = "A", User = fixture.GetProperty("username").GetString()!,
            Port = fixture.GetProperty("sshPort").GetInt32(), Host = "127.0.0.1"
        };
        var b = new ServerProfile
        {
            Name = "B", Host = a.Host, Port = a.Port, User = a.User,
            Auth = "key", KeyPath = fixture.GetProperty("keyPath").GetString()!,
            Rules = new() { new PortRule { Enabled = false } }
        };
        bool Trust(string endpoint, string hash) => endpoint == $"127.0.0.1:{a.Port}" && hash == fingerprint;
        using (var untrusted = new TunnelSession())
        {
            var seen = false;
            try { await untrusted.ConnectAsync(a, password, (host, hash) => { seen = Trust(host, hash); return false; }); }
            catch (Renci.SshNet.Common.SshConnectionException) when (seen) { }
            Check(seen && !untrusted.IsConnected, "Fingerprint rejection failed.");
        }
        using var first = new TunnelSession();
        using var second = new TunnelSession();
        await Task.WhenAll(first.ConnectAsync(a, password, Trust), second.ConnectAsync(b, "", Trust));
        await Task.Delay(4200);
        Check(first.Id != second.Id && first.IsConnected && second.IsConnected, "Login required active port rules.");
        Check(first.ActiveRuleIds.Length == 0 && second.ActiveRuleIds.Length == 0, "Unexpected listener at login.");

        var exec = await first.ExecuteAsync("exit 7", TimeSpan.FromSeconds(5), CancellationToken.None);
        Check(exec is { ExitStatus: 7, Stdout: "out\n", Stderr: "err\n" }, "SSH exec did not return the exit code, stdout and stderr.");
        var utf8 = await first.ExecuteAsync("utf8", TimeSpan.FromSeconds(5), CancellationToken.None);
        Check(utf8.ExitStatus == 0 && utf8.Stdout == "中文输出\n" && utf8.Stderr == "", "SSH exec corrupted UTF-8 output.");
        var echo = await first.ExecuteAsync("  spaced  ", TimeSpan.FromSeconds(5), CancellationToken.None);
        Check(echo.ExitStatus == 0 && echo.Stdout == "  spaced  \n" && echo.Stderr == "", "SSH exec altered the command text.");
        try
        {
            await first.ExecuteAsync("sleep 5", TimeSpan.FromMilliseconds(150), CancellationToken.None);
            throw new Exception("SSH exec timeout was not reported.");
        }
        catch (TimeoutException error) { Check(error.Message == "SSH 命令执行超时（150 ms）。", "SSH exec timeout message changed: " + error.Message); }
        using (var cancel = new CancellationTokenSource(150))
        {
            try
            {
                await first.ExecuteAsync("sleep 5", TimeSpan.FromSeconds(5), cancel.Token);
                throw new Exception("SSH exec cancellation was not reported.");
            }
            catch (OperationCanceledException error) { Check(cancel.IsCancellationRequested, "SSH exec cancelled without the caller's token: " + error.Message); }
        }

        var ids = new[] { "A1", "A2", "B1", "B2" };
        var output = ids.ToDictionary(id => id, _ => Channel.CreateUnbounded<byte[]>());
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        first.Error += errors.Enqueue;
        second.Error += errors.Enqueue;
        first.TerminalClosed += id => { if (id == "A1") closed.TrySetResult(); };
        first.TerminalOutput = second.TerminalOutput = (id, bytes) => output[id].Writer.WriteAsync(bytes).AsTask();
        await Task.WhenAll(ids.Select(id => (id[0] == 'A' ? first : second).OpenTerminalAsync(id, 96, 32)));
        async Task<string> Response(string id)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var bytes = new MemoryStream();
            do
            {
                var block = await output[id].Reader.ReadAsync(timeout.Token);
                bytes.Write(block);
            } while (!bytes.GetBuffer().AsSpan(0, (int)bytes.Length).EndsWith("$ "u8));
            return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
        }

        foreach (var id in ids) Check((await Response(id)).Contains("ready"), "Shell prompt lost.");
        Check(first.TerminalIds.Length == 2 && second.TerminalIds.Length == 2, "Shell ownership lost.");
        first.ResizeTerminal("A1", 110, 42);
        await first.WriteTerminalAsync("A1", "stty size\r"u8.ToArray());
        Check((await Response("A1")).Contains("42 110"), "PTY size not changed.");
        await second.WriteTerminalAsync("B1", "stty size\r"u8.ToArray());
        Check((await Response("B1")).Contains("32 96"), "Size leaked between shells.");
        await first.WriteTerminalAsync("A2", "full\r"u8.ToArray());
        Check((await Response("A2")).Contains("\x1b[?1049h\x1b[2J\x1b[H全屏测试\x1b[?1049l"), "ANSI or UTF-8 data corrupted.");
        await second.WriteTerminalAsync("B2", "stop\x03"u8.ToArray());
        Check((await Response("B2")).Contains("^C"), "Interrupted input not delivered.");

        var ports = new HashSet<int>();
        PortRule Rule()
        {
            while (true)
            {
                using var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                if (ports.Add(port)) return new PortRule { LocalPort = port, TargetPort = fixture.GetProperty("httpPort").GetInt32() };
            }
        }
        var aPort = Rule();
        var bPort = Rule();
        var batch = Rule();
        var collision = new PortRule { LocalPort = aPort.LocalPort, TargetPort = aPort.TargetPort };
        first.StartForwards([aPort]);
        second.StartForwards([bPort]);
        try
        {
            second.StartForwards([bPort, batch, collision]);
            throw new Exception("Port conflict passed.");
        }
        catch (InvalidOperationException e) { Check(e.Message.Contains(aPort.LocalPort.ToString()) && e.Message.Contains("A"), "Port owner missing."); }
        Check(first.IsForwarding(aPort.Id) && second.IsForwarding(bPort.Id)
            && !second.IsForwarding(batch.Id) && !second.IsForwarding(collision.Id), "Batch rollback affected existing forwards.");
        using (var reuse = new TcpListener(IPAddress.Loopback, batch.LocalPort))
        {
            reuse.Start();
            Reject<InvalidOperationException>(() => second.StartForwards([batch]));
        }
        second.StartForwards([batch]);
        second.StopForward(batch.Id);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
        foreach (var rule in new[] { aPort, bPort })
            Check(await http.GetStringAsync(rule.BrowserUrl()) == "PORTBRIDGE_OK", "HTTP forward interrupted.");
        var race = Rule();
        bool Claim(TunnelSession session)
        {
            try { session.StartForwards([race]); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var won = await Task.WhenAll(Task.Run(() => Claim(first)), Task.Run(() => Claim(second)));
        Check(won[0] != won[1], "Concurrent port claim must have one winner.");
        (won[0] ? first : second).StopForward(race.Id);
        await first.WriteTerminalAsync("A2", "flood\r"u8.ToArray());
        await second.WriteTerminalAsync("B2", "echo 主机乙\r"u8.ToArray());
        Check((await Response("B2")).Contains("主机乙"), "Second server frozen by first.");
        var large = await Response("A2");
        Check(large.Split("stream 0123456789 中文").Length == 25001 && large.Contains("stream-end"), "Output truncated.");
        await first.WriteTerminalAsync("A1", "exit\r"u8.ToArray());
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(first.TerminalIds.SequenceEqual(["A2"]) && first.IsForwarding(aPort.Id), "Closing one terminal closed other resources.");

        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = 0;
        first.TerminalOutput = (_, _) =>
        {
            Interlocked.Increment(ref frames);
            sent.TrySetResult();
            return blocked.Task;
        };
        await first.OpenTerminalAsync("slow", 96, 32);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await first.WriteTerminalAsync("slow", "flood\rflood\r"u8.ToArray());
        await second.WriteTerminalAsync("B2", "echo second-ready\r"u8.ToArray());
        Check((await Response("B2")).Contains("second-ready"), "Another server waited for A's render acknowledgement.");
        await Task.Delay(200);
        await Task.Run(() => first.CloseTerminal("slow")).WaitAsync(TimeSpan.FromSeconds(5));
        Check(frames == 1 && first.TerminalIds.SequenceEqual(["A2"]), "Closing a stalled shell did not cancel output.");
        blocked.TrySetResult();
        first.Dispose();
        Check(!first.IsConnected && first.ActiveRuleIds.Length == 0 && first.TerminalIds.Length == 0, "First SSH session still active.");
        using var released = new TcpListener(IPAddress.Loopback, aPort.LocalPort);
        released.Start();
        Check(second.IsConnected && second.TerminalIds.Length == 2 && await http.GetStringAsync(bPort.BrowserUrl()) == "PORTBRIDGE_OK",
            "Disconnecting A interrupted B.");
        Check(errors.IsEmpty, string.Join(Environment.NewLine, errors));
        // Host API credential lifecycle, on its own SSH connections after the existing session checks.
        var previousContext = SynchronizationContext.Current;
        ServerRuntime runtime;
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        try { runtime = new ServerRuntime(a, _ => { }, () => { }, new TransferCoordinator()); }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        var runtimeId = await runtime.ConnectAsync(false, (_, _, _) => Task.FromResult(password), (_, _, _, _) => true);
        Check(runtime.SshState == "online" && runtime.SshSessionId == runtimeId && runtime.ActiveSsh?.Id == runtimeId,
            "Host API did not expose the online SSH session.");
        Check(runtime.TryGetSshCredential(out var auth, out var secret, out var keyPath) && auth == "password" && secret == password && keyPath == "",
            "Host API did not retain the password used for the session.");
        a.Auth = "key"; a.KeyPath = "edited-after-connect.key";
        Check(runtime.TryGetSshCredential(out auth, out secret, out keyPath) && auth == "password" && secret == password && keyPath == "",
            "Host API credential followed a later profile edit.");
        a.Auth = "password"; a.KeyPath = "";
        await runtime.DisconnectAsync();
        Check(runtime.SshState == "offline" && runtime.SshSessionId == "" && runtime.ActiveSsh == null && !runtime.TryGetSshCredential(out _, out _, out _),
            "Host API credentials survived disconnect.");
        ServerRuntime keyRuntime;
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        try { keyRuntime = new ServerRuntime(b, _ => { }, () => { }, new TransferCoordinator()); }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        await keyRuntime.ConnectAsync(false, (_, _, _) => Task.FromResult(""), (_, _, _, _) => true);
        Check(keyRuntime.TryGetSshCredential(out auth, out secret, out keyPath) && auth == "key" && secret == "" && keyPath == b.KeyPath,
            "Host API did not retain the key path and empty passphrase.");
        await keyRuntime.DisconnectAsync();
        Check(!keyRuntime.TryGetSshCredential(out _, out _, out _), "Host API key credential survived disconnect.");
        var rejected = new ServerProfile { Name = "Rejected", Host = a.Host, Port = a.Port, User = a.User };
        ServerRuntime rejectedRuntime;
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        try { rejectedRuntime = new ServerRuntime(rejected, _ => { }, () => { }, new TransferCoordinator()); }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        try
        {
            await rejectedRuntime.ConnectAsync(false, (_, _, _) => Task.FromResult("definitely-not-the-password"), (_, _, _, _) => true);
            throw new Exception("Rejected password connected.");
        }
        catch (Renci.SshNet.Common.SshAuthenticationException) { }
        Check(rejectedRuntime.SshState == "failed" && rejectedRuntime.SshSessionId == "" && !rejectedRuntime.TryGetSshCredential(out _, out _, out _),
            "Host API kept credentials after a failed connection.");
    }
}

using System.Text.Json;

namespace PortBridge;

internal static class ExtensionHostTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static void Rejects<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T error) when (error.Message == message) { return; }
        catch (Exception error) { throw new Exception($"Expected {typeof(T).Name} '{message}', got {error.GetType().Name}: {error.Message}"); }
        throw new Exception($"Expected {typeof(T).Name} '{message}'.");
    }

    internal static void Run()
    {
        var password = new ServerProfile
        {
            Id = "password-server", Name = "密码服务器", Kind = "ssh", Host = "one.invalid", Port = 2222, User = "operator",
            Auth = "password", KeyPath = @"D:\private\sample.key", DefaultPage = "terminal", Rules = new() { new PortRule() }
        };
        using (var parsed = JsonDocument.Parse(JsonSerializer.Serialize(
            MainForm.ExtensionServerEntry(password, "online", "session-1"), MainForm.Wire)))
        {
            var entry = parsed.RootElement;
            Check(entry.GetProperty("id").GetString() == "password-server" && entry.GetProperty("name").GetString() == "密码服务器",
                "Server identity changed");
            Check(entry.GetProperty("kind").GetString() == "ssh" && entry.GetProperty("host").GetString() == "one.invalid"
                && entry.GetProperty("port").GetInt32() == 2222 && entry.GetProperty("user").GetString() == "operator"
                && entry.GetProperty("auth").GetString() == "password" && entry.GetProperty("defaultPage").GetString() == "terminal",
                "Server properties missing");
            Check(entry.GetProperty("sshState").GetString() == "online" && entry.GetProperty("sshSessionId").GetString() == "session-1",
                "Live SSH state missing");
            Check(entry.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[]
                { "auth", "defaultPage", "host", "id", "kind", "name", "port", "sshSessionId", "sshState", "user" }),
                "Server entry field set changed");
            Check(!entry.TryGetProperty("keyPath", out _) && !entry.TryGetProperty("password", out _)
                && !entry.GetRawText().Contains("sample.key") && !entry.GetRawText().Contains("private"), "Server entry contains credential data");
        }

        var files = new ServerProfile { Id = "files-server", Name = "文件服务器", Kind = "ftps", Host = "two.invalid", Port = 21, User = "files" };
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        try
        {
            var first = new ServerRuntime(password, _ => { }, () => { }, new TransferCoordinator());
            var second = new ServerRuntime(files, _ => { }, () => { }, new TransferCoordinator());
            using var list = JsonDocument.Parse(JsonSerializer.Serialize(MainForm.ExtensionServerList([second, first]), MainForm.Wire));
            var servers = list.RootElement.GetProperty("servers");
            Check(servers.GetArrayLength() == 2 && servers[0].GetProperty("id").GetString() == "files-server"
                && servers[1].GetProperty("id").GetString() == "password-server", "Server list order or membership changed");
            Check(servers[0].GetProperty("sshState").GetString() == "offline" && servers[0].GetProperty("sshSessionId").GetString() == ""
                && servers[1].GetProperty("sshState").GetString() == "offline" && servers[1].GetProperty("sshSessionId").GetString() == "",
                "Offline servers exposed an SSH session");
            Check(!first.TryGetSshCredential(out _, out _, out _) && !second.TryGetSshCredential(out _, out _, out _),
                "Offline server exposed credentials");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }

        Check(MainForm.ExtensionSshTimeout(Json("{}")) == 15000, "Default SSH timeout changed");
        Check(MainForm.ExtensionSshTimeout(Json("{\"timeoutMs\":1}")) == 1, "Minimum SSH timeout rejected");
        Check(MainForm.ExtensionSshTimeout(Json("{\"timeoutMs\":120000}")) == 120000, "Maximum SSH timeout rejected");
        foreach (var bad in new[] { "0", "120001", "-1", "1.5", "\"15000\"", "null", "true" })
            Rejects<InvalidDataException>(() => MainForm.ExtensionSshTimeout(Json("{\"timeoutMs\":" + bad + "}")), "timeoutMs 范围为 1–120000。");

        Check(MainForm.ExtensionCommand(Json("{\"command\":\"  echo hi  \"}")) == "  echo hi  ", "Command text was altered");
        Rejects<InvalidDataException>(() => MainForm.ExtensionCommand(Json("{}")), "命令不能为空。");
        Rejects<InvalidDataException>(() => MainForm.ExtensionCommand(Json("{\"command\":\" \\t\\n \"}")), "命令不能为空。");
        Rejects<InvalidDataException>(() => MainForm.ExtensionCommand(Json("{\"command\":5}")), "命令不能为空。");

        using (var parsed = JsonDocument.Parse(JsonSerializer.Serialize(MainForm.ExtensionCredentialResponse(
            "password", "p@ss w0rd", @"D:\unused.key", "SHA256:abc"), MainForm.Wire)))
        {
            var response = parsed.RootElement;
            Check(response.GetProperty("auth").GetString() == "password" && response.GetProperty("password").GetString() == "p@ss w0rd"
                && response.GetProperty("hostKeyFingerprint").GetString() == "SHA256:abc", "Password credential response wrong");
            Check(!response.TryGetProperty("keyPath", out _) && !response.TryGetProperty("passphrase", out _),
                "Password response contains key fields");
        }
        using (var parsed = JsonDocument.Parse(JsonSerializer.Serialize(MainForm.ExtensionCredentialResponse(
            "key", "口令", @"C:\keys\id_ed25519", ""), MainForm.Wire)))
        {
            var response = parsed.RootElement;
            Check(response.GetProperty("auth").GetString() == "key" && response.GetProperty("keyPath").GetString() == @"C:\keys\id_ed25519"
                && response.GetProperty("passphrase").GetString() == "口令" && response.GetProperty("hostKeyFingerprint").GetString() == "",
                "Key credential response wrong");
            Check(!response.TryGetProperty("password", out _), "Key response contains a password field");
        }
        using (var parsed = JsonDocument.Parse(JsonSerializer.Serialize(MainForm.ExtensionCredentialResponse(
            "key", "", @"C:\keys\id_ed25519", "SHA256:xyz"), MainForm.Wire)))
            Check(parsed.RootElement.GetProperty("passphrase").GetString() == ""
                && parsed.RootElement.GetProperty("hostKeyFingerprint").GetString() == "SHA256:xyz", "Unencrypted key or fingerprint lost");

        Console.WriteLine("PASS: extension host server list, timeout and command validation, credential response shape");
    }
}

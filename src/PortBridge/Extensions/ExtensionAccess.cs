using System.Text.Json;

namespace PortBridge;

internal sealed partial class MainForm
{
    internal const int ExtensionSshTimeoutMs = 15000;
    private readonly CancellationTokenSource extensionShutdown = new();

    internal async Task<object?> HandleExtensionHostAsync(string action, JsonElement data)
    {
        if (closing || quitting || lifetime.IsCancellationRequested)
            throw new OperationCanceledException("PortBridge 正在退出。");
        switch (action)
        {
            case "host.servers":
                return ExtensionServers();
            case "host.ssh.connect":
                return await ExtensionSshConnect(data);
            case "host.ssh.exec":
                return await ExtensionSshExec(data);
            case "host.credentials":
                return ExtensionCredentials(data);
            default:
                throw new InvalidDataException("不支持此宿主命令。");
        }
    }

    private static string? ExtensionString(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private object ExtensionServers() => ExtensionServerList(config.Profiles.Select(p => servers[p.Id]));

    internal static object ExtensionServerList(IEnumerable<ServerRuntime> runtimes) => new
    {
        servers = runtimes.Select(r => ExtensionServerEntry(r.Profile, r.SshState, r.SshSessionId)).ToArray()
    };

    internal static object ExtensionServerEntry(ServerProfile p, string sshState, string sshSessionId) => new
    {
        id = p.Id, name = p.Name, kind = p.Kind, host = p.Host, port = p.Port, user = p.User, auth = p.Auth,
        defaultPage = p.DefaultPage, sshState, sshSessionId
    };

    private async Task<object?> ExtensionSshConnect(JsonElement data)
    {
        var server = GetServer(ExtensionString(data, "serverId") ?? "");
        if (server.Profile.Kind != "ssh") throw new InvalidOperationException("该服务器不支持 SSH 会话。");
        if (server.ActiveSsh is { } active) return new { serverId = server.Profile.Id, sessionId = active.Id };
        try
        {
            if (server.SshState == "online") await server.CheckLinksAsync();
            if (closing || quitting || lifetime.IsCancellationRequested) throw new OperationCanceledException("PortBridge 正在退出。");
            var sessionId = await server.ConnectAsync(false, Authentication, VerifyHost);
            return new { serverId = server.Profile.Id, sessionId };
        }
        catch (OperationCanceledException error)
        {
            throw new OperationCanceledException(closing || quitting || lifetime.IsCancellationRequested ? "PortBridge 正在退出。" : "已取消。", error);
        }
    }

    private async Task<object?> ExtensionSshExec(JsonElement data)
    {
        var sessionId = ExtensionString(data, "sessionId") ?? "";
        var ssh = sessionId.Length == 0 ? null : servers.Values.FirstOrDefault(s => s.SshSessionId == sessionId)?.ActiveSsh;
        if (ssh == null) throw new InvalidOperationException("SSH 会话已结束或不存在。");
        var command = ExtensionCommand(data);
        var timeoutMs = ExtensionSshTimeout(data);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, extensionShutdown.Token);
        try
        {
            var result = await ssh.ExecuteAsync(command, TimeSpan.FromMilliseconds(timeoutMs), stop.Token);
            return new { exitStatus = result.ExitStatus, stdout = result.Stdout, stderr = result.Stderr };
        }
        catch (OperationCanceledException error)
        {
            throw new OperationCanceledException(stop.IsCancellationRequested ? "PortBridge 正在退出。" : "已取消。", error);
        }
    }

    internal static int ExtensionSshTimeout(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("timeoutMs", out var value)) return ExtensionSshTimeoutMs;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var timeoutMs) || timeoutMs is < 1 or > 120000)
            throw new InvalidDataException("timeoutMs 范围为 1–120000。");
        return timeoutMs;
    }

    internal static string ExtensionCommand(JsonElement data)
    {
        var command = ExtensionString(data, "command") ?? "";
        if (string.IsNullOrWhiteSpace(command)) throw new InvalidDataException("命令不能为空。");
        return command;
    }

    private object ExtensionCredentials(JsonElement data)
    {
        var server = GetServer(ExtensionString(data, "serverId") ?? "");
        if (!server.TryGetSshCredential(out var auth, out var secret, out var keyPath))
            throw new InvalidOperationException("该服务器没有活动的 SSH 会话，无法提供凭据。请先连接。");
        var profile = server.Profile;
        var fingerprint = config.TrustedHosts.GetValueOrDefault($"{profile.Host}:{profile.Port}") ?? "";
        return ExtensionCredentialResponse(auth, secret, keyPath, fingerprint);
    }

    internal static object ExtensionCredentialResponse(string auth, string secret, string keyPath, string hostKeyFingerprint) =>
        (object)(auth == "key"
            ? new { auth = "key", keyPath, passphrase = secret, hostKeyFingerprint }
            : new { auth = "password", password = secret, hostKeyFingerprint });
}

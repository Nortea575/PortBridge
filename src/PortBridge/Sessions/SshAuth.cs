using Renci.SshNet;

namespace PortBridge;

internal static class SshAuth
{
    public static ConnectionInfo Create(ServerProfile profile, string secret, out PrivateKeyFile? key)
    {
        profile.ValidateConnection();
        if (profile.Kind != "ssh") throw new InvalidOperationException("请选择 SSH / SFTP 服务器。");
        key = null;
        AuthenticationMethod auth;
        if (profile.Auth == "key")
        {
            key = string.IsNullOrEmpty(secret) ? new PrivateKeyFile(profile.KeyPath) : new PrivateKeyFile(profile.KeyPath, secret);
            auth = new PrivateKeyAuthenticationMethod(profile.User, key);
        }
        else auth = new PasswordAuthenticationMethod(profile.User, secret);
        return new ConnectionInfo(profile.Host, profile.Port, profile.User, auth) { Timeout = TimeSpan.FromSeconds(30) };
    }
}

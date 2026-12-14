using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PortBridge;

public sealed class PortRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; set; } = true;
    public string Name { get; set; } = "WebUI";
    public int LocalPort { get; set; } = 18080;
    public string TargetHost { get; set; } = "127.0.0.1";
    public int TargetPort { get; set; } = 8080;
    public string Protocol { get; set; } = "http";
    public string Path { get; set; } = "/";

    public string BrowserUrl()
    {
        if (Protocol is not ("http" or "https"))
            throw new InvalidOperationException("这是 TCP 服务，请在对应客户端中连接 127.0.0.1:" + LocalPort);
        // Relative paths only: the browser must open the local forwarded endpoint.
        var path = string.IsNullOrWhiteSpace(Path) ? "/" : Path;
        if (!path.StartsWith('/') || path.StartsWith("//") || path.Contains('\\') || path.Any(char.IsControl))
            throw new InvalidOperationException("网页路径必须以单个 / 开头，不能包含反斜杠或控制字符。");
        return $"{Protocol}://127.0.0.1:{LocalPort}{path}";
    }

    public string LocalEndpoint() => Protocol is "http" or "https"
        ? BrowserUrl()
        : $"127.0.0.1:{LocalPort}";

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) throw new InvalidOperationException("请填写服务名称。");
        CheckPort(LocalPort); CheckPort(TargetPort);
        if (string.IsNullOrWhiteSpace(TargetHost)) throw new InvalidOperationException("请填写远端主机。");
        if (Protocol is not ("http" or "https" or "tcp")) throw new InvalidOperationException("协议请选择 HTTP、HTTPS 或 TCP。");
        if (Protocol != "tcp") _ = BrowserUrl();
    }

    private static void CheckPort(int port)
    {
        if (port is < 1 or > 65535) throw new InvalidOperationException("端口范围为 1–65535。");
    }
}

public sealed class ServerProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "ssh";
    public string DefaultPage { get; set; } = "auto";
    public string Name { get; set; } = "新服务器";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    public string Auth { get; set; } = "password";
    public string KeyPath { get; set; } = "";
    public BindingList<PortRule> Rules { get; set; } = new();
    public override string ToString() => Name;

    internal void ValidateSettings()
    {
        if (Port is < 1 or > 65535) throw new InvalidOperationException("端口范围为 1–65535。");
        if (Kind is not ("ssh" or "ftp" or "ftps")) throw new InvalidOperationException("请选择连接协议。");
        if (DefaultPage is not ("auto" or "terminal" or "files" or "forward") ||
            Kind != "ssh" && DefaultPage is not ("auto" or "files"))
            throw new InvalidOperationException("默认页与连接协议不匹配。");
        if (Auth is not ("password" or "key")) throw new InvalidOperationException("未知的认证方式。");
        if (Kind != "ssh" && Auth == "key") throw new InvalidOperationException("FTP 和显式 FTPS 请使用密码认证。");
    }

    public void ValidateConnection(bool requireKey = true)
    {
        if (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Host) || string.IsNullOrWhiteSpace(User))
            throw new InvalidOperationException("请填写服务器名称、主机和用户名。");
        ValidateSettings();
        if (requireKey && Auth == "key" && !File.Exists(KeyPath)) throw new InvalidOperationException("请重新选择存在的私钥文件。");
    }

    public void Validate()
    {
        ValidateConnection();
        ValidateForwards(Rules.Where(rule => rule.Enabled));
    }

    internal static void ValidateForwards(IEnumerable<PortRule> rules)
    {
        var ports = new HashSet<int>();
        foreach (var rule in rules)
        {
            rule.Validate();
            if (!ports.Add(rule.LocalPort)) throw new InvalidOperationException($"重复的本地端口 {rule.LocalPort}。");
        }
    }
}

public sealed class AppConfig
{
    [JsonRequired]
    public List<ServerProfile> Profiles { get; set; } = new();
    public string Theme { get; set; } = "system";
    public string SelectedId { get; set; } = "";
    public Dictionary<string, string> TrustedHosts { get; set; } = new();
    public bool StartWithWindows { get; set; }
    public bool CheckUpdatesOnStartup { get; set; } = true;
}

public sealed class ConfigStore
{
    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public string DirectoryPath { get; }
    public string FilePath => Path.Combine(DirectoryPath, "settings.v2.json");
    public string LegacyFilePath => Path.Combine(DirectoryPath, "settings.json");
    public ConfigStore(string? directory = null) => DirectoryPath = directory ?? System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PortBridge");

    public AppConfig Load()
    {
        if (File.Exists(FilePath)) return Read(FilePath);
        if (!File.Exists(LegacyFilePath)) return new AppConfig();

        var config = Read(LegacyFilePath);
        // Older versions could persist an untouched placeholder alongside saved servers.
        config.Profiles.RemoveAll(p => p is
        {
            Name: "新服务器", Kind: "ssh", Host: "", Port: 22, User: "",
            Auth: "password", KeyPath: "", Rules.Count: 0
        });
        if (!config.Profiles.Any(p => p.Id == config.SelectedId))
            config.SelectedId = config.Profiles.FirstOrDefault()?.Id ?? "";
        config.Theme = "dark";
        Save(config, verifyMigration: true);
        return config;
    }

    private static AppConfig Read(string path)
    {
        try
        {
            var config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), Json);
            if (config?.Profiles == null || config.TrustedHosts == null || config.Theme is not ("system" or "light" or "dark"))
                throw new JsonException("配置结构或外观设置无效。");
            var ids = new HashSet<string>();
            foreach (var profile in config.Profiles)
            {
                if (profile == null || string.IsNullOrWhiteSpace(profile.Id) || !ids.Add(profile.Id) || profile.Rules == null ||
                    profile.Name == null || profile.Host == null || profile.User == null)
                    throw new JsonException("服务器档案或标识无效。");
                profile.ValidateSettings();
                var rules = new HashSet<string>();
                foreach (var rule in profile.Rules)
                {
                    if (rule == null || string.IsNullOrWhiteSpace(rule.Id) || !rules.Add(rule.Id))
                        throw new JsonException("端口映射或标识无效。");
                }
            }
            return config;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new JsonException($"无法读取配置 {path}。{e.Message}", e);
        }
    }

    public void Save(AppConfig config) => Save(config, verifyMigration: false);

    private void Save(AppConfig config, bool verifyMigration)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temp = FilePath + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(config, Json));
            if (verifyMigration) _ = Read(temp);
            File.Move(temp, FilePath, overwrite: !verifyMigration);
        }
        finally { File.Delete(temp); }
    }
}

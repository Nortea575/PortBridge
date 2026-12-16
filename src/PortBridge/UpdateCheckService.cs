using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PortBridge;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed
}

public sealed record StableRelease(Version Version, string TagName, Uri ReleasePage, Uri? SetupAsset)
{
    internal IReadOnlyDictionary<string, ReleaseAsset> Assets { get; init; } = new Dictionary<string, ReleaseAsset>();
    internal ReleaseAsset? Setup => Assets.GetValueOrDefault($"PortBridge-{UpdateCheckService.DisplayVersion(Version)}-Setup-x64.exe");
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, string Message, StableRelease? Release = null)
{
    public Uri? UpdateUri => Status == UpdateCheckStatus.UpdateAvailable ? Release?.SetupAsset ?? Release?.ReleasePage : null;
}

public sealed partial class UpdateCheckService : IDisposable
{
    public const string ReleasesApi = "https://api.github.com/repos/Nortea575/PortBridge/releases?per_page=30";
    private const string Repository = "https://github.com/Nortea575/PortBridge/releases";

    private readonly HttpClient client;
    private readonly bool ownsClient;
    private readonly Uri releasesApi;
    private readonly TimeSpan requestTimeout;

    public UpdateCheckService(HttpClient? client = null, Uri? releasesApi = null, TimeSpan? requestTimeout = null)
    {
        ownsClient = client == null;
        this.client = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        this.releasesApi = releasesApi ?? new Uri(ReleasesApi);
        this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(8);
        if (!this.client.DefaultRequestHeaders.UserAgent.Any())
            this.client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PortBridge",
                DisplayVersion(typeof(UpdateCheckService).Assembly.GetName().Version!)));
    }

    public async Task<UpdateCheckResult> CheckAsync(Version currentVersion, CancellationToken cancellationToken = default,
        bool isPrerelease = false)
    {
        try
        {
            var latest = await GetLatestAsync(cancellationToken).ConfigureAwait(false);
            var installed = Normalize(currentVersion);
            if (latest.Version > installed || (isPrerelease && latest.Version == installed))
            {
                var message = $"发现新版本 {DisplayVersion(latest.Version)}。";
                if (latest.Setup == null) message += "缺少可校验的 x64 安装包，请查看发布页。";
                return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, message, latest);
            }
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate,
                isPrerelease ? "暂无比当前候选版更新的稳定版。" : "当前已是最新稳定版。", latest);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidDataException or HttpRequestException)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, ex.Message);
        }
    }

    internal async Task<StableRelease> GetLatestAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, releasesApi);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException(response.StatusCode switch
                {
                    HttpStatusCode.NotFound => "暂未找到稳定版发布，请稍后重试。",
                    HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "GitHub 暂时限制了更新检查，请稍后重试。",
                    _ => $"更新检查失败（HTTP {(int)response.StatusCode}），请稍后重试。"
                });
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();
            return FindLatestStable(document.RootElement) ?? throw new InvalidDataException("暂未找到可用的稳定版发布，请稍后重试。");
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("连接 GitHub 超时，请检查网络后重试。", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new HttpRequestException("无法连接 GitHub，请检查网络后重试。", ex);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("GitHub 返回的更新信息无法识别，请稍后重试。", ex);
        }
    }

    private static StableRelease? FindLatestStable(JsonElement releases)
    {
        StableRelease? latest = null;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object || !IsFalse(release, "draft") || !IsFalse(release, "prerelease")) continue;
            if (!TryGetString(release, "tag_name", out var tag) || !TryParseVersion(tag, out var version)) continue;
            if (latest != null && latest.Version >= version) continue;
            if (!TryGetString(release, "html_url", out var page) || page != $"{Repository}/tag/{tag}") continue;

            Uri? setupAsset = null;
            var verified = new Dictionary<string, ReleaseAsset>(StringComparer.Ordinal);
            if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                var expectedSetupName = $"PortBridge-{DisplayVersion(version)}-Setup-x64.exe";
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object || !TryGetString(asset, "name", out var name)
                        || !TryGetString(asset, "browser_download_url", out var url)
                        || !ValidAssetUrl(url, name, tag)) continue;
                    var uri = new Uri(url);
                    if (name == expectedSetupName) setupAsset = uri;
                    if (!TryGetString(asset, "state", out var state) || state != "uploaded"
                        || !asset.TryGetProperty("size", out var length) || length.ValueKind != JsonValueKind.Number
                        || !length.TryGetInt64(out var size) || size <= 0
                        || !TryGetString(asset, "digest", out var digest) || digest.Length != 71
                        || !digest.StartsWith("sha256:", StringComparison.Ordinal)
                        || !digest[7..].All(char.IsAsciiHexDigit)) continue;
                    if (!verified.TryAdd(name, new ReleaseAsset(name, uri, size, digest[7..].ToLowerInvariant())))
                        throw new InvalidDataException("GitHub 发布中包含重名文件，请稍后重试。");
                }
            }
            latest = new StableRelease(version, tag, new Uri(page), setupAsset) { Assets = verified };
        }
        return latest;
    }

    private static bool IsFalse(JsonElement value, string property) =>
        value.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.False;

    private static bool TryGetString(JsonElement value, string property, out string text)
    {
        text = "";
        if (!value.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String) return false;
        text = element.GetString() ?? "";
        return !string.IsNullOrWhiteSpace(text);
    }

    private static bool ValidAssetUrl(string url, string name, string tag) =>
        name is not ("" or "." or "..") && name.Length <= 255
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
        && url == $"{Repository}/download/{tag}/{name}";

    public static string DisplayVersion(Version version) =>
        $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";

    private static bool TryParseVersion(string tag, out Version version)
    {
        version = new Version(0, 0);
        var number = tag;
        if (number.StartsWith('v') || number.StartsWith('V')) number = number[1..];
        if (!Version.TryParse(number, out var parsed) || parsed.Revision > 0 || number != parsed.ToString()) return false;
        version = Normalize(parsed);
        return true;
    }

    private static Version Normalize(Version version) => new(
        Math.Max(0, version.Major), Math.Max(0, version.Minor), Math.Max(0, version.Build), Math.Max(0, version.Revision));

    public void Dispose()
    {
        if (ownsClient) client.Dispose();
    }
}

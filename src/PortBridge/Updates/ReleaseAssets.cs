using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;

namespace PortBridge;

internal sealed record ReleaseAsset(string Name, Uri Url, long Size, string Sha256);

public sealed partial class UpdateCheckService
{
    internal async Task DownloadAsync(ReleaseAsset asset, string destination, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!asset.Url.IsAbsoluteUri || asset.Url.Segments is not [.., var tagPart, _]
            || !TryParseVersion(tagPart.TrimEnd('/'), out _) || !ValidAssetUrl(asset.Url.OriginalString, asset.Name, tagPart.TrimEnd('/')))
            throw new InvalidDataException("只允许下载 PortBridge 官方稳定版中的文件。");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var idleLimit = TimeSpan.FromSeconds(45);
        timeout.CancelAfter(idleLimit);
        var temp = $"{destination}.{Guid.NewGuid():N}.part";
        try
        {
            using var response = await OpenAssetAsync(asset.Url, timeout.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long length && length != asset.Size)
                throw new InvalidDataException("服务器返回的文件大小与 GitHub 发布信息不一致。");
            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            var interval = Stopwatch.StartNew();
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                while (true)
                {
                    timeout.CancelAfter(idleLimit);
                    var count = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    received += count;
                    if (received > asset.Size) throw new InvalidDataException("下载内容超出 GitHub 公布的大小。");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                    if (interval.ElapsedMilliseconds >= 150 && received < asset.Size)
                    {
                        progress?.Report(received);
                        interval.Restart();
                    }
                }
            }

            if (received != asset.Size || Convert.ToHexStringLower(hash.GetHashAndReset()) != asset.Sha256)
                throw new InvalidDataException("下载文件未通过大小或 SHA-256 校验，已丢弃。请重新检查更新。");
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, destination);
            progress?.Report(received);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("下载超时，请检查网络后重试。", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException("从 GitHub 下载失败，请检查网络后重试。", ex);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private async Task<HttpResponseMessage> OpenAssetAsync(Uri url, CancellationToken token)
    {
        var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Found)
        {
            var target = response.Headers.Location;
            response.Dispose();
            if (target is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "",
                    Host: "release-assets.githubusercontent.com" or "objects.githubusercontent.com" })
                throw new InvalidDataException("下载被重定向到非 GitHub 发布服务器，操作已取消。");
            response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        if (response.StatusCode == HttpStatusCode.OK) return response;
        response.Dispose();
        throw new InvalidDataException($"无法下载发布文件（HTTP {(int)response.StatusCode}），请重新检查更新。");
    }
}

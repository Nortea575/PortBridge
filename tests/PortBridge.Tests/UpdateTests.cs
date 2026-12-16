using System.ComponentModel;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace PortBridge;

internal static class UpdateTests
{
    private const string Repository = "https://github.com/Nortea575/PortBridge/releases";
    private const string Setup = "PortBridge-1.3.0-Setup-x64.exe";
    private const string Catalog = "PortBridge-extensions.json";
    private const string Extension = "PortBridge-db-1.0.0.zip";
    private static readonly byte[] Payload = "PortBridge test asset"u8.ToArray();
    private static readonly string Digest = Convert.ToHexStringLower(SHA256.HashData(Payload));

    internal static async Task RunAsync()
    {
        object Asset(string name, string? url = null, long? size = null, string? digest = null, string state = "uploaded") =>
            new { name, browser_download_url = url ?? $"{Repository}/download/v1.3.0/{name}",
                state, size = size ?? Payload.Length, digest = digest ?? "sha256:" + Digest };
        string Releases(params object[] assets) => JsonSerializer.Serialize(new object[]
        {
            new { tag_name = "v9.0.0", html_url = $"{Repository}/tag/v9.0.0", draft = true, prerelease = false },
            new { tag_name = "v8.0.0", html_url = $"{Repository}/tag/v8.0.0", draft = false, prerelease = true },
            new { tag_name = "v7.0.0", html_url = "https://github.com/other/repo/releases/tag/v7.0.0", draft = false, prerelease = false },
            new { tag_name = "v1.3.0.1", html_url = $"{Repository}/tag/v1.3.0.1", draft = false, prerelease = false },
            new { tag_name = "v1.3.0", html_url = $"{Repository}/tag/v1.3.0", draft = false, prerelease = false, assets },
            new { tag_name = "v1.2.0", html_url = $"{Repository}/tag/v1.2.0", draft = false, prerelease = false }
        });
        var releases = Releases(Asset(Setup), Asset(Catalog), Asset(Extension),
            Asset("../malformed.zip"), Asset("wrong.zip", $"{Repository}/download/v1.3.0/wrong.zip?other=1"));
        var redirect = new Uri("https://release-assets.githubusercontent.com/releases/test?signature=example");
        var body = Payload;
        InterruptedStream? stalled = null;
        var apiRequests = 0;
        var downloads = 0;
        using var http = new HttpClient(new Handler(url =>
        {
            if (url.AbsoluteUri == UpdateCheckService.ReleasesApi)
            {
                apiRequests++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releases) };
            }
            downloads++;
            if (url.Host == "github.com")
                return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = redirect } };
            if (url.Host != "release-assets.githubusercontent.com") throw new Exception("Unexpected redirect " + url.Host);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = stalled == null ? new ByteArrayContent(body) : new StreamContent(stalled)
            };
        }));
        using var updates = new UpdateCheckService(http);
        var result = await updates.CheckAsync(new Version(1, 2, 0));
        if (result is not { Status: UpdateCheckStatus.UpdateAvailable, Release: { TagName: "v1.3.0", Assets.Count: 3, Setup: { } setup } release }
            || setup.Name != Setup || setup.Sha256 != Digest || setup.Size != Payload.Length)
            throw new Exception("Incorrect stable release or asset selected.");

        var root = Directory.CreateTempSubdirectory("PortBridge-updates-");
        try
        {
            var path = Path.Combine(root.FullName, "test.bin");
            foreach (var asset in new[] { setup, release.Assets[Catalog], release.Assets[Extension] })
            {
                var progress = new ByteCount();
                await updates.DownloadAsync(asset, path, progress);
                if (progress.Value != asset.Size || !Payload.SequenceEqual(File.ReadAllBytes(path)))
                    throw new Exception("Incorrect bytes or progress.");
                File.Delete(path);
            }
            if (apiRequests != 1 || downloads != 6) throw new Exception("Unexpected release or asset requests.");

            await Reject<InvalidDataException>(() => updates.DownloadAsync(setup with { Url = new Uri("https://example.org/") }, path));
            redirect = new Uri("https://release-assets.githubusercontent.com.example.org/invalid");
            await Reject<InvalidDataException>(() => updates.DownloadAsync(setup, path));
            redirect = new Uri("https://release-assets.githubusercontent.com/file");
            body = Payload[..^1];
            await Reject<InvalidDataException>(() => updates.DownloadAsync(setup, path));
            body = new byte[Payload.Length];
            await Reject<InvalidDataException>(() => updates.DownloadAsync(setup, path));
            using var cancel = new CancellationTokenSource();
            stalled = new InterruptedStream();
            var download = updates.DownloadAsync(setup, path, cancellationToken: cancel.Token);
            await stalled.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (File.Exists(path) || !Directory.EnumerateFiles(root.FullName, "*.part").Any())
                throw new Exception("Partially downloaded file was not staged.");
            cancel.Cancel();
            await Reject<OperationCanceledException>(() => download);
            stalled = null;
            if (Directory.EnumerateFiles(root.FullName).Any()) throw new Exception("Rejected package left on disk.");

            await File.WriteAllBytesAsync(path, body);
            body = Payload;
            await Reject<IOException>(() => updates.DownloadAsync(setup, path));
            await using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            await Reject<InvalidDataException>(() => UpdateInstaller.VerifyAsync(locked, setup, "1.3.0", default));
        }
        finally { root.Delete(true); }

        foreach (var asset in new[]
        {
            Asset(Setup, state: "new"), Asset(Setup, digest: ""), Asset(Setup, size: 0),
            Asset(Setup, digest: "sha256:" + new string('z', 64)), Asset(Setup, digest: "sha512:" + Digest),
            Asset(Setup, $"{Repository}/download/v1.2.0/{Setup}"), Asset(Setup, $"https://github.com/other/repo/releases/download/v1.3.0/{Setup}")
        })
        {
            releases = Releases(asset);
            var latest = await updates.GetLatestAsync();
            if (latest.Setup != null || latest.Assets.Count != 0) throw new Exception("Unsafe installer offered.");
        }
        releases = Releases(Asset(Setup), Asset(Setup));
        if ((await updates.CheckAsync(new Version(1, 2))).Status != UpdateCheckStatus.Failed)
            throw new Exception("Duplicate assets not rejected.");

        var disconnected = false;
        await Reject<Win32Exception>(() => UpdateInstaller.RunAsync(Guid.NewGuid(), async start =>
        {
            await start();
            disconnected = true;
        }, default));
        if (disconnected) throw new Exception("A failed installer launch must preserve sessions.");
        Console.WriteLine("PASS: stable GitHub assets, SHA-256, cancellation, staging and failed installer startup.");
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private sealed class Handler(Func<Uri, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(handle(request.RequestUri!));
    }

    private sealed class ByteCount : IProgress<long>
    {
        public long Value { get; private set; }
        public void Report(long value) => Value = value;
    }

    private sealed class InterruptedStream() : MemoryStream(Payload)
    {
        public readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return Read(buffer.Span[..4]);
            Blocked.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}

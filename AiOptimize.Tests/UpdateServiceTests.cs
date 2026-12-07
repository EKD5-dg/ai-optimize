using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiOptimize.Services;
using AiOptimize.ViewModels;

namespace AiOptimize.Tests;

public class UpdateServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "AiOptimizeUpdateTests_" + Guid.NewGuid().ToString("N"));

    public UpdateServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task UpdateCheck_NoNewerVersion_ReturnsNoUpdate()
    {
        using var client = CreateClient((_, _) => Task.FromResult(
            JsonResponse(ReleaseJson("1.0.0"))));

        var result = await client.CheckLatestAsync(new Version(1, 0, 0));

        Assert.Equal(UpdateCheckStatus.NoUpdate, result.Status);
        Assert.Null(result.Update);
    }

    [Fact]
    public async Task UpdateCheck_HttpFailure_ReturnsFailedNotNoUpdate()
    {
        using var client = CreateClient((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

        var result = await client.CheckLatestAsync(new Version(1, 0, 0));

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Null(result.Update);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public async Task UpdateCheck_UserCancellation_ReturnsCanceled()
    {
        var requestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = CreateClient(async (_, cancellationToken) =>
        {
            requestStarted.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return JsonResponse(ReleaseJson("2.0.0"));
        });
        using var cts = new CancellationTokenSource();

        var check = client.CheckLatestAsync(new Version(1, 0, 0), cts.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        var result = await check;

        Assert.Equal(UpdateCheckStatus.Canceled, result.Status);
        Assert.Null(result.Update);
    }

    [Fact]
    public async Task UpdateCheck_WrongOrUnicodeAssetName_ReturnsFailedAndOffersNothing()
    {
        var release = ReleaseJson("2.0.0",
            Asset("AiOptimize-Setup-2.0.0.exe.bak", Sha256("ignored")),
            Asset("AiOptimize-Setup-2.0.0-中文版.exe", Sha256("ignored")),
            Asset("other.exe", Sha256("ignored")));
        using var client = CreateClient((_, _) => Task.FromResult(JsonResponse(release)));

        var result = await client.CheckLatestAsync(new Version(1, 0, 0));

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Null(result.Update);
        Assert.Contains("AiOptimize-Setup-2.0.0.exe", result.ErrorMessage);
    }

    [Fact]
    public async Task UpdateCheck_MissingSha256Trust_ReturnsFailedAndOffersNothing()
    {
        var release = ReleaseJson("2.0.0", Asset("AiOptimize-Setup-2.0.0.exe"));
        using var client = CreateClient((_, _) => Task.FromResult(JsonResponse(release)));

        var result = await client.CheckLatestAsync(new Version(1, 0, 0));

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Null(result.Update);
        Assert.Contains("SHA-256", result.ErrorMessage);
    }

    [Fact]
    public async Task UpdateCheck_AssetDigestTakesPriorityOverSidecar()
    {
        var payload = Encoding.ASCII.GetBytes("signed-by-hash-not-by-certificate");
        var expectedHash = Sha256(payload);
        var assetName = "AiOptimize-Setup-2.0.0.exe";
        var release = ReleaseJson("2.0.0",
            Asset(assetName, "sha256:" + expectedHash),
            Asset(assetName + ".sha256"));
        var sidecarRequests = 0;
        using var client = CreateClient((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref sidecarRequests);
                return Task.FromResult(TextResponse(Sha256("wrong") + "  " + assetName));
            }
            return Task.FromResult(JsonResponse(release));
        });

        var result = await client.CheckLatestAsync(new Version(1, 0, 0));

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(expectedHash, result.Update!.ExpectedSha256);
        Assert.Equal(0, sidecarRequests);
    }

    [Fact]
    public async Task UpdateCheck_SidecarSuppliesHashWhenAssetDigestIsMissing()
    {
        var expectedHash = Sha256("payload");
        var assetName = "AiOptimize-Setup-2.0.0.exe";
        var release = ReleaseJson("2.0.0", Asset(assetName), Asset(assetName + ".sha256"));
        using var client = CreateClient((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal)
                ? TextResponse($"{expectedHash}  {assetName}\n")
                : JsonResponse(release)));

        var result = await client.CheckLatestAsync(new Version(1, 0, 0));

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(expectedHash, result.Update!.ExpectedSha256);
        Assert.Equal(assetName, result.Update.AssetName);
    }

    [Fact]
    public async Task UpdateDownload_TamperedPayload_FailsAndCleansAttemptDirectory()
    {
        var payload = Encoding.ASCII.GetBytes("expected-installer-payload");
        var tampered = Encoding.ASCII.GetBytes("tampered-installer-payload");
        Assert.Equal(payload.Length, tampered.Length);
        var update = CreateUpdate(payload);
        using var client = CreateClient((_, _) => Task.FromResult(BytesResponse(tampered)));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadInstallerAsync(update));

        Assert.Empty(Directory.EnumerateFileSystemEntries(_dir));
    }

    [Fact]
    public async Task UpdateDownload_TruncatedPayload_FailsAndCleansPartialFiles()
    {
        var payload = Encoding.ASCII.GetBytes("a-complete-installer-payload");
        var update = CreateUpdate(payload);
        using var client = CreateClient((_, _) =>
        {
            var response = BytesResponse(payload[..^5]);
            response.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(response);
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadInstallerAsync(update));

        Assert.Empty(Directory.EnumerateFileSystemEntries(_dir));
        Assert.Empty(Directory.GetFiles(_dir, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task UpdateDownload_MissingTrust_FailsBeforeAnyHttpRequest()
    {
        var update = CreateUpdate("payload"u8.ToArray()) with { ExpectedSha256 = "" };
        var requests = 0;
        using var client = CreateClient((_, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(BytesResponse("payload"u8.ToArray()));
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadInstallerAsync(update));

        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task UpdateViewModel_CancelThenRetry_UsesIndependentCancellationAndSucceeds()
    {
        var payload = Encoding.ASCII.GetBytes("retry-installer-payload");
        var update = CreateUpdate(payload);
        var requests = 0;
        var firstRequestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = CreateClient(async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                firstRequestStarted.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return BytesResponse(payload);
        });
        var launches = 0;
        var viewModel = new UpdateViewModel(update, client, _ => Interlocked.Increment(ref launches));

        var firstDownload = viewModel.StartDownloadAsync();
        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        viewModel.CancelDownload();
        await firstDownload.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(viewModel.IsAvailable);
        Assert.False(viewModel.IsDownloading);
        Assert.False(viewModel.IsDownloaded);
        Assert.Empty(Directory.GetFiles(_dir, "*.part", SearchOption.AllDirectories));

        await viewModel.StartDownloadAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(viewModel.IsDownloaded);
        Assert.False(viewModel.IsAvailable);
        Assert.Equal(2, requests);
        Assert.Single(Directory.GetFiles(_dir, "*.exe", SearchOption.AllDirectories));
        Assert.Equal(0, launches);
    }

    [Fact]
    public async Task UpdateViewModel_LocalReplacementBeforeInstall_IsRejectedAndNeverLaunched()
    {
        var payload = Encoding.ASCII.GetBytes("original-installer-payload");
        // 同长度篡改：仅翻转首字节，确保长度一致而哈希不同
        var replacement = (byte[])payload.Clone();
        replacement[0] ^= 0xFF;
        Assert.Equal(payload.Length, replacement.Length);
        var update = CreateUpdate(payload);
        using var client = CreateClient((_, _) => Task.FromResult(BytesResponse(payload)));
        var launches = 0;
        var viewModel = new UpdateViewModel(update, client, _ => Interlocked.Increment(ref launches));
        await viewModel.StartDownloadAsync();
        Assert.True(viewModel.IsDownloaded);
        var installerPath = Assert.Single(Directory.GetFiles(_dir, "*.exe", SearchOption.AllDirectories));

        await File.WriteAllBytesAsync(installerPath, replacement);
        var installed = await viewModel.InstallNowAsync();

        Assert.False(installed);
        Assert.Equal(0, launches);
        Assert.True(viewModel.IsAvailable);
        Assert.False(viewModel.IsDownloaded);
        Assert.False(File.Exists(installerPath));
        Assert.Contains("校验失败", viewModel.StatusText);
    }

    [Fact]
    public async Task UpdateViewModel_ValidInstaller_RechecksHashThenLaunchesInjectedStarter()
    {
        var payload = Encoding.ASCII.GetBytes("valid-installer-payload");
        var update = CreateUpdate(payload);
        using var client = CreateClient((_, _) => Task.FromResult(BytesResponse(payload)));
        string? launchedPath = null;
        var viewModel = new UpdateViewModel(update, client, path => launchedPath = path);
        await viewModel.StartDownloadAsync();

        var installed = await viewModel.InstallNowAsync();

        Assert.True(installed);
        Assert.NotNull(launchedPath);
        Assert.True(File.Exists(launchedPath));
        Assert.Equal(Sha256(payload), Sha256(await File.ReadAllBytesAsync(launchedPath!)));
    }

    [Fact]
    public async Task UpdateDownload_ContinuousSlowReads_AreNotKilledByTotalDuration()
    {
        var payload = Encoding.ASCII.GetBytes("12345678");
        var update = CreateUpdate(payload);
        using var client = CreateClient((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new SlowReadStream(payload, 1, TimeSpan.FromMilliseconds(80)))
                }),
            TimeSpan.FromMilliseconds(400)); // 总耗时约 640ms，但单次读取远低于 400ms

        var path = await client.DownloadInstallerAsync(update).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(File.Exists(path));
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
    }

    private UpdateClient CreateClient(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler,
        TimeSpan? readIdleTimeout = null)
        => new(new StubHttpMessageHandler(handler), _dir, readIdleTimeout);

    private static UpdateInfo CreateUpdate(byte[] payload)
    {
        var version = new Version(2, 0, 0);
        var assetName = $"AiOptimize-Setup-{version}.exe";
        return new UpdateInfo(version, "https://assets.test/" + assetName, "notes",
            Sha256(payload), assetName);
    }

    private static string ReleaseJson(string version, params object[] assets)
        => JsonSerializer.Serialize(new { tag_name = "v" + version, body = "notes", assets });

    private static object Asset(string name, string? digest = null)
        => new { name, browser_download_url = "https://assets.test/" + name, digest };

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage TextResponse(string text)
        => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.ASCII, "text/plain") };

    private static HttpResponseMessage BytesResponse(byte[] bytes)
        => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static string Sha256(string value) => Sha256(Encoding.ASCII.GetBytes(value));

    private static string Sha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    private sealed class SlowReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunkSize;
        private readonly TimeSpan _delay;
        private int _position;

        public SlowReadStream(byte[] data, int chunkSize, TimeSpan delay)
        {
            _data = data;
            _chunkSize = chunkSize;
            _delay = delay;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var bytes = Math.Min(Math.Min(count, _chunkSize), _data.Length - _position);
            Array.Copy(_data, _position, buffer, offset, bytes);
            _position += bytes;
            return bytes;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            await Task.Delay(_delay, cancellationToken);
            return Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(_delay, cancellationToken);
            var bytes = Math.Min(Math.Min(buffer.Length, _chunkSize), _data.Length - _position);
            _data.AsMemory(_position, bytes).CopyTo(buffer);
            _position += bytes;
            return bytes;
        }
    }
}

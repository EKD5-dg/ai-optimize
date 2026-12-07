using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiOptimize.Services;

/// <summary>可供安全下载的 GitHub Releases 更新。</summary>
public sealed record UpdateInfo(
    Version LatestVersion,
    string DownloadUrl,
    string ReleaseNotes,
    string ExpectedSha256,
    string AssetName);

public enum UpdateCheckStatus
{
    Available,
    NoUpdate,
    Failed,
    Canceled
}

/// <summary>手动检查需要区分结果；后台检查仍可只读取 Update。</summary>
public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    UpdateInfo? Update = null,
    string? ErrorMessage = null)
{
    internal static UpdateCheckResult Available(UpdateInfo update) => new(UpdateCheckStatus.Available, update);
    internal static UpdateCheckResult NoUpdate() => new(UpdateCheckStatus.NoUpdate);
    internal static UpdateCheckResult Failed(string message) => new(UpdateCheckStatus.Failed, ErrorMessage: message);
    internal static UpdateCheckResult Canceled() => new(UpdateCheckStatus.Canceled);
}

internal interface IUpdateClient
{
    Task<UpdateCheckResult> CheckLatestAsync(Version currentVersion, CancellationToken cancellationToken = default);
    Task<string> DownloadInstallerAsync(UpdateInfo update, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);
    Task VerifyInstallerAsync(UpdateInfo update, string path, CancellationToken cancellationToken = default);
}

/// <summary>
/// 更新检查：只接受 AiOptimize-Setup-{version}.exe，并要求 GitHub asset digest
/// 或同名 .sha256 资产提供 SHA-256。后台检查沿用静默的 null 返回方式。
/// </summary>
public static class UpdateService
{
    private static readonly UpdateClient DefaultClient = new();

    internal static IUpdateClient Client => DefaultClient;

    /// <summary>后台静默检查：无更新、失败或取消均返回 null。</summary>
    public static async Task<UpdateInfo?> CheckLatestAsync(Version currentVersion,
        CancellationToken cancellationToken = default)
    {
        var result = await CheckLatestDetailedAsync(currentVersion, cancellationToken);
        return result.Status == UpdateCheckStatus.Available ? result.Update : null;
    }

    /// <summary>手动检查：明确返回有更新、无更新、失败或取消。</summary>
    public static Task<UpdateCheckResult> CheckLatestDetailedAsync(Version currentVersion,
        CancellationToken cancellationToken = default)
        => DefaultClient.CheckLatestAsync(currentVersion, cancellationToken);

    public static Task<string> DownloadInstallerAsync(UpdateInfo update, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
        => DefaultClient.DownloadInstallerAsync(update, progress, cancellationToken);

    public static Task VerifyInstallerAsync(UpdateInfo update, string path,
        CancellationToken cancellationToken = default)
        => DefaultClient.VerifyInstallerAsync(update, path, cancellationToken);
}

/// <summary>可注入 HttpMessageHandler 的实际更新客户端，测试不会访问真实网络。</summary>
internal sealed class UpdateClient : IUpdateClient, IDisposable
{
    private const string ApiUrl = "https://api.github.com/repos/EKD5-dg/ai-optimize/releases/latest";
    private const int MaxChecksumCharacters = 4096;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient;
    private readonly string _stagingRoot;
    private readonly TimeSpan _readIdleTimeout;

    public UpdateClient()
        : this(null, null, null)
    {
    }

    internal UpdateClient(HttpMessageHandler? httpMessageHandler, string? stagingRoot = null,
        TimeSpan? readIdleTimeout = null)
    {
        _httpClient = CreateHttpClient(httpMessageHandler);
        _stagingRoot = stagingRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AiOptimize", "Updates", "Staging");
        _readIdleTimeout = readIdleTimeout ?? TimeSpan.FromSeconds(30);
        if (_readIdleTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(readIdleTimeout));
    }

    public async Task<UpdateCheckResult> CheckLatestAsync(Version currentVersion,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(CheckTimeout);

            using var response = await _httpClient.GetAsync(ApiUrl, cts.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return UpdateCheckResult.NoUpdate(); // 仓库尚未发布任何 Release
            response.EnsureSuccessStatusCode();

            var release = JsonSerializer.Deserialize<GitHubRelease>(
                await response.Content.ReadAsStringAsync(cts.Token));
            if (release is null
                || !Version.TryParse(release.TagName?.Trim().TrimStart('v', 'V'), out var latestVersion))
            {
                return UpdateCheckResult.Failed("发布信息中的版本号无效。");
            }

            if (latestVersion <= currentVersion)
                return UpdateCheckResult.NoUpdate();

            var assetName = GetInstallerAssetName(latestVersion);
            var asset = release.Assets?.FirstOrDefault(
                a => string.Equals(a.Name, assetName, StringComparison.Ordinal));
            if (asset is null)
            {
                return UpdateCheckResult.Failed(
                    $"新版本缺少必需的安装包资产 {assetName}，已阻止更新。");
            }

            if (!IsHttpsUrl(asset.BrowserDownloadUrl))
                return UpdateCheckResult.Failed("安装包下载地址无效或不是 HTTPS，已阻止更新。");

            string? expectedSha256 = null;
            if (TryNormalizeSha256(asset.Digest, out var assetDigest))
                expectedSha256 = assetDigest; // 优先信任 GitHub 自己计算的 asset digest

            if (expectedSha256 is null)
            {
                var checksumAssetName = assetName + ".sha256";
                var checksumAsset = release.Assets?.FirstOrDefault(
                    a => string.Equals(a.Name, checksumAssetName, StringComparison.Ordinal));
                if (checksumAsset is null || !IsHttpsUrl(checksumAsset.BrowserDownloadUrl))
                {
                    return UpdateCheckResult.Failed(
                        "新版本缺少可信的 SHA-256 校验信息，已阻止下载和安装。");
                }

                expectedSha256 = await DownloadChecksumAsync(
                    checksumAsset.BrowserDownloadUrl!, assetName, cts.Token);
            }

            var update = new UpdateInfo(latestVersion, asset.BrowserDownloadUrl!, release.Body ?? "",
                expectedSha256, assetName);
            return UpdateCheckResult.Available(update);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return UpdateCheckResult.Canceled();
        }
        catch (OperationCanceledException)
        {
            return UpdateCheckResult.Failed("检查更新超时，请检查网络后重试。");
        }
        catch (Exception ex)
        {
            return UpdateCheckResult.Failed(ex.Message);
        }
    }

    public async Task<string> DownloadInstallerAsync(UpdateInfo update, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ValidateUpdateTrust(update, requireDownloadUrl: true);
        Directory.CreateDirectory(_stagingRoot);
        CleanupStaleAttempts();

        // 每次尝试都有随机目录和随机文件名，避免固定路径被预先放置或覆盖。
        var attemptDirectory = Path.Combine(_stagingRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(attemptDirectory);
        var partialPath = Path.Combine(attemptDirectory, Guid.NewGuid().ToString("N") + ".part");
        var finalPath = Path.Combine(attemptDirectory,
            Guid.NewGuid().ToString("N") + "-" + update.AssetName);
        var completed = false;

        try
        {
            using var response = await GetWithIdleTimeoutAsync(update.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1;
            long downloaded = 0;

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            {
                await using var target = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[81920];
                while (true)
                {
                    var bytes = await ReadWithIdleTimeoutAsync(source, buffer, cancellationToken);
                    if (bytes == 0) break;

                    await target.WriteAsync(buffer.AsMemory(0, bytes), cancellationToken);
                    downloaded += bytes;
                    if (total >= 0 && downloaded > total)
                        throw new InvalidDataException("安装包下载内容超过声明长度，已停止更新。");
                    if (total > 0)
                        progress?.Report((int)Math.Min(99, downloaded * 100 / total));
                }
            }

            if (total >= 0 && downloaded != total)
                throw new InvalidDataException("安装包下载不完整，已删除残留文件。");

            // 下载完成后先校验；未通过时不会生成可执行的 .exe 文件。
            await VerifyInstallerAsync(update, partialPath, cancellationToken);
            File.Move(partialPath, finalPath);
            completed = true;
            progress?.Report(100);
            return finalPath;
        }
        finally
        {
            if (!completed)
                TryDeleteDirectory(attemptDirectory); // 取消、截断、篡改均不留下半截安装包
        }
    }

    public async Task VerifyInstallerAsync(UpdateInfo update, string path,
        CancellationToken cancellationToken = default)
    {
        var expectedHash = Convert.FromHexString(GetExpectedSha256(update));
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var actualHash = await SHA256.HashDataAsync(stream, cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
            throw new InvalidDataException("安装包 SHA-256 校验失败，文件可能已损坏或被本地替换。");
    }

    private async Task<string> DownloadChecksumAsync(string url, string installerAssetName,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxChecksumCharacters)
            throw new InvalidDataException("SHA-256 校验文件过大，已阻止更新。");

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        if (content.Length > MaxChecksumCharacters)
            throw new InvalidDataException("SHA-256 校验文件过大，已阻止更新。");
        return ParseChecksum(content, installerAssetName);
    }

    private async Task<HttpResponseMessage> GetWithIdleTimeoutAsync(string url,
        HttpCompletionOption completionOption, CancellationToken cancellationToken)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(_readIdleTimeout);
        try
        {
            return await _httpClient.GetAsync(url, completionOption, idleCts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested
                                                   && idleCts.IsCancellationRequested)
        {
            throw new TimeoutException("等待安装包服务器响应超时，请重试。", ex);
        }
    }

    private async Task<int> ReadWithIdleTimeoutAsync(Stream source, Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        // 超时针对单次无数据读取；每次收到数据都会重新计时，不会误杀持续慢下载。
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(_readIdleTimeout);
        try
        {
            return await source.ReadAsync(buffer, idleCts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested
                                                   && idleCts.IsCancellationRequested)
        {
            throw new TimeoutException("下载安装包时长时间未收到数据，请重试。", ex);
        }
    }

    private static string ParseChecksum(string content, string installerAssetName)
    {
        var lines = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().Trim('\uFEFF'))
            .Where(line => line.Length > 0)
            .ToArray();
        if (lines.Length != 1)
            throw new InvalidDataException("SHA-256 校验文件必须且只能包含一条校验记录。");

        var parts = lines[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2 || !TryNormalizeSha256(parts[0], out var hash))
            throw new InvalidDataException("SHA-256 校验文件格式无效。");
        if (parts.Length == 2
            && !string.Equals(parts[1].TrimStart('*'), installerAssetName, StringComparison.Ordinal))
        {
            throw new InvalidDataException("SHA-256 校验文件指向的安装包名称不匹配。");
        }
        return hash;
    }

    private static void ValidateUpdateTrust(UpdateInfo update, bool requireDownloadUrl)
    {
        _ = GetExpectedSha256(update);
        var expectedAssetName = GetInstallerAssetName(update.LatestVersion);
        if (!string.Equals(update.AssetName, expectedAssetName, StringComparison.Ordinal))
            throw new InvalidDataException($"安装包资产名必须精确为 {expectedAssetName}。");
        if (requireDownloadUrl && !IsHttpsUrl(update.DownloadUrl))
            throw new InvalidDataException("安装包下载地址无效或不是 HTTPS。");
    }

    private static string GetExpectedSha256(UpdateInfo update)
    {
        if (!TryNormalizeSha256(update.ExpectedSha256, out var hash))
            throw new InvalidDataException("缺少可信的 SHA-256 校验信息，已阻止更新。");
        return hash;
    }

    private static bool TryNormalizeSha256(string? value, out string hash)
    {
        hash = "";
        if (value is null) return false;
        value = value.Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            value = value["sha256:".Length..];
        if (value.Length != 64 || value.Any(c => !Uri.IsHexDigit(c)))
            return false;
        hash = value.ToLowerInvariant();
        return true;
    }

    private static string GetInstallerAssetName(Version version)
        => $"AiOptimize-Setup-{version}.exe";

    private static bool IsHttpsUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private void CleanupStaleAttempts()
    {
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_stagingRoot))
            {
                if (Directory.GetCreationTimeUtc(directory) < DateTime.UtcNow.AddDays(-1))
                    TryDeleteDirectory(directory);
            }
        }
        catch
        {
            // 清理历史残留失败不应阻断本次下载；本次临时目录仍会在 finally 中清理。
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 文件仍被占用时下一次性清理会再次尝试。
        }
    }

    private static HttpClient CreateHttpClient(HttpMessageHandler? handler)
    {
        var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AiOptimize");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("assets")] public List<GitHubAsset>? Assets { get; set; }
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("browser_download_url")] public string? BrowserDownloadUrl { get; set; }
        [JsonPropertyName("digest")] public string? Digest { get; set; }
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.UI.Services;

public sealed class UpdateService : IDisposable
{
    private static readonly Uri LatestReleaseUri = new("https://api.github.com/repos/devF3stus/Spaceguard/releases/latest");
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private readonly HttpClient _httpClient;
    private readonly ILoggerService _logger;
    private readonly SafeDeleter _safeDeleter;
    private readonly string _statePath;
    private readonly Version _currentVersion;
    private string? _pendingInstallerPath;
    public bool LastCheckHadError { get; private set; }

    public string CurrentVersion => _currentVersion.ToString(3);
    public bool HasPendingUpdate => !string.IsNullOrWhiteSpace(_pendingInstallerPath) && File.Exists(_pendingInstallerPath);

    public UpdateService(ILoggerService logger, string? statePath = null, HttpMessageHandler? handler = null, SafeDeleter? safeDeleter = null)
    {
        _logger = logger;
        _safeDeleter = safeDeleter ?? new SafeDeleter(logger);
        _statePath = statePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpaceGuard", "update-check.json");
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("SpaceGuard");
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        var versionText = typeof(UpdateService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        _currentVersion = Version.TryParse(versionText, out var parsed) ? parsed : new Version(1, 0, 0);
    }

    public async Task<UpdateRelease?> CheckAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        LastCheckHadError = false;
        var cached = await ReadStateAsync(cancellationToken).ConfigureAwait(false);
        if (!force && cached?.LastCheck is { } checkedAt && DateTimeOffset.UtcNow - checkedAt < CheckInterval)
            return ToNewerRelease(cached.Release);

        try
        {
            using var response = await _httpClient.GetAsync(LatestReleaseUri, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("GitHub update check was rate limited; using the cached result.");
                await WriteStateAsync(new UpdateState(DateTimeOffset.UtcNow, cached?.Release), cancellationToken).ConfigureAwait(false);
                return ToNewerRelease(cached?.Release);
            }
            response.EnsureSuccessStatusCode();
            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            var releaseVersion = NormalizeVersion(root.GetProperty("tag_name").GetString());
            var assets = root.GetProperty("assets").EnumerateArray().ToArray();
            var installer = assets.FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), "SpaceGuard-Setup.exe", StringComparison.OrdinalIgnoreCase));
            var checksum = assets.FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), "SpaceGuard-Setup.exe.sha256", StringComparison.OrdinalIgnoreCase));
            if (installer.ValueKind == JsonValueKind.Undefined || checksum.ValueKind == JsonValueKind.Undefined)
                throw new InvalidDataException("The latest release is missing the installer or its SHA256 file.");

            var release = new UpdateRelease(
                releaseVersion,
                root.TryGetProperty("body", out var body) ? body.GetString() ?? "No release notes were provided." : "No release notes were provided.",
                installer.GetProperty("browser_download_url").GetString()!,
                checksum.GetProperty("browser_download_url").GetString()!);
            await WriteStateAsync(new UpdateState(DateTimeOffset.UtcNow, release), cancellationToken).ConfigureAwait(false);
            return ToNewerRelease(release);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastCheckHadError = true;
            _logger.LogError("Unable to check for SpaceGuard updates.", ex);
            return ToNewerRelease(cached?.Release);
        }
    }

    public async Task<string> DownloadAndVerifyAsync(UpdateRelease release, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var installerPath = Path.Combine(Path.GetTempPath(), $"SpaceGuard-Setup-{release.Version}.exe");
        var checksumPath = installerPath + ".sha256";
        try
        {
            await DownloadAsync(release.DownloadUrl, installerPath, progress, cancellationToken).ConfigureAwait(false);
            await DownloadAsync(release.ChecksumUrl, checksumPath, null, cancellationToken).ConfigureAwait(false);
            var checksumText = await File.ReadAllTextAsync(checksumPath, cancellationToken).ConfigureAwait(false);
            var expected = Regex.Match(checksumText, @"\b[0-9a-fA-F]{64}\b").Value;
            if (expected.Length != 64) throw new InvalidDataException("The release checksum file does not contain a SHA256 hash.");

            await using var stream = File.OpenRead(installerPath);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)))
                throw new InvalidDataException("The downloaded installer failed SHA256 verification.");

            _pendingInstallerPath = installerPath;
            _logger.LogAudit("Update download", installerPath, "Verified", $"Version {release.Version}; SHA256 matched.");
            return installerPath;
        }
        catch (Exception ex)
        {
            TryDelete(installerPath);
            _logger.LogError("SpaceGuard update download or verification failed.", ex);
            throw;
        }
        finally
        {
            TryDelete(checksumPath);
        }
    }

    public bool ApplyPendingUpdate()
    {
        if (!HasPendingUpdate) return false;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _pendingInstallerPath!,
                Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(_pendingInstallerPath)!
            });
            _logger.LogAudit("Apply update", _pendingInstallerPath!, "Started", "Silent per-user installer launched on app close.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError("Unable to launch the verified SpaceGuard update installer.", ex);
            return false;
        }
    }

    private UpdateRelease? ToNewerRelease(UpdateRelease? release)
    {
        if (release is null || !Version.TryParse(release.Version, out var version) || version <= _currentVersion) return null;
        return release;
    }

    private async Task DownloadAsync(string url, string path, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long received = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            received += count;
            if (length is > 0) progress?.Report(Math.Clamp(received * 100d / length.Value, 0, 100));
        }
        progress?.Report(100);
    }

    private async Task<UpdateState?> ReadStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(_statePath)) return null;
            await using var stream = File.OpenRead(_statePath);
            return await JsonSerializer.DeserializeAsync<UpdateState>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning($"Could not read cached update state: {ex.Message}");
            return null;
        }
    }

    private async Task WriteStateAsync(UpdateState state, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            await using var stream = File.Create(_statePath);
            await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning($"Could not save update-check cache: {ex.Message}");
        }
    }

    private static string NormalizeVersion(string? tag)
    {
        var value = (tag ?? string.Empty).Trim();
        if (value.StartsWith('v') || value.StartsWith('V')) value = value[1..];
        if (!Version.TryParse(value, out var version)) throw new InvalidDataException("The release tag is not a valid version.");
        return version.ToString(3);
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                _safeDeleter.Delete(path, category: "Updater", tier: SafetyTier.Safe);
        }
        catch { }
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed record UpdateState(DateTimeOffset LastCheck, UpdateRelease? Release);
}

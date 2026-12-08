using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Scanning;

public interface IInstalledAppsProvider
{
    IReadOnlyCollection<string> GetInstalledApplicationNames();
}

public sealed class WindowsInstalledAppsProvider : IInstalledAppsProvider
{
    public IReadOnlyCollection<string> GetInstalledApplicationNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ReadFromHive(RegistryHive.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall", names);
        ReadFromHive(RegistryHive.LocalMachine, @"Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall", names);
        ReadFromHive(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall", names);
        return names.ToArray();
    }

    private static void ReadFromHive(RegistryHive hive, string subKey, HashSet<string> names)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using RegistryKey? key = baseKey.OpenSubKey(subKey);
            if (key == null) return;

            foreach (string childName in key.GetSubKeyNames())
            {
                try
                {
                    using RegistryKey? child = key.OpenSubKey(childName);
                    string? displayName = child?.GetValue("DisplayName")?.ToString();
                    if (!string.IsNullOrWhiteSpace(displayName))
                        names.Add(displayName.Trim());
                }
                catch { }
            }
        }
        catch { }
    }
}

public sealed class InstallerScannerOptions
{
    public string DownloadsDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public string LocalAppDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string ProgramDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
}

/// <summary>
/// Scans Downloads and common installer cache folders for .exe, .msi, .iso, .zip, and .7z files.
/// All items default to <see cref="SafetyTier.Caution"/> and annotate whether a matching program is installed.
/// </summary>
public sealed partial class InstallerScanner : IScanner
{
    private static readonly HashSet<string> InstallerExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".msixbundle", ".iso", ".zip", ".7z"
    };

    private static readonly HashSet<string> NoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "setup", "installer", "install", "win", "win64", "win32", "x64", "x86", "amd64", "arm64", "release", "latest"
    };

    private readonly TierClassifier _classifier;
    private readonly IInstalledAppsProvider _installedApps;
    private readonly ILoggerService _logger;
    private readonly InstallerScannerOptions _options;
    private readonly ScanScheduler _scheduler;

    public InstallerScanner(
        TierClassifier classifier,
        ILoggerService logger,
        IInstalledAppsProvider? installedApps = null,
        InstallerScannerOptions? options = null,
        ScanScheduler? scheduler = null)
    {
        _classifier = classifier ?? throw new ArgumentNullException(nameof(classifier));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _installedApps = installedApps ?? new WindowsInstalledAppsProvider();
        _options = options ?? new InstallerScannerOptions();
        _scheduler = scheduler ?? ScanScheduler.Default;
    }

    public string Id => "installers";
    public string Name => "Installers & Archives";
    public string Subtitle => "Downloads & installer caches · .exe, .msi, .iso, .zip, .7z";
    public string Description => "Inspect setup packages, disk images, and archives in Downloads and installer caches. Use the 90+ days filter to focus on older installers.";
    public string EstimatedDuration => "~3–10 sec";
    public ScanRiskBadge RiskBadge => ScanRiskBadge.Medium;
    public bool ShowWindowsSafetyBanner => false;
    public bool RequiresRootSelection => false;

    public async IAsyncEnumerable<CleanupItem> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using IDisposable userScope = _scheduler.BeginUserScanScope();

        IReadOnlyCollection<string> installedNames = await Task.Run(_installedApps.GetInstalledApplicationNames, cancellationToken).ConfigureAwait(false);
        string[] roots = BuildRoots();

        int foldersChecked = 0;
        int itemsFound = 0;
        long bytesFound = 0;

        var enumerationOptions = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            ReturnSpecialDirectories = false
        };

        foreach (string root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root))
                continue;

            progress?.Report(new ScanProgress
            {
                StatusText = $"Scanning installers in {root}…",
                FoldersChecked = foldersChecked,
                ItemsFound = itemsFound,
                BytesFound = bytesFound
            });

            var found = await _scheduler.RunWorkItemAsync(root, ScanPriority.User, () =>
            {
                var items = new List<CleanupItem>();
                try
                {
                    foreach (FileInfo file in new DirectoryInfo(root).EnumerateFiles("*", enumerationOptions))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            if (SafeFileEnumerator.IsReparseOrPlaceholder(file.Attributes))
                                continue;

                            if (!InstallerExtensions.Contains(file.Extension))
                                continue;

                            long size = Math.Max(0, file.Length);
                            if (size == 0)
                                continue;

                            TierClassification classification = _classifier.Classify(file.FullName, new ClassificationContext(IsDirectory: false));
                            SafetyTier tier = classification.Tier == SafetyTier.Protected ? SafetyTier.Protected : SafetyTier.Caution;

                            string? matchedApp = FindMatchingInstalledApp(file.Name, installedNames);
                            string installStatus = matchedApp != null
                                ? $"Related program appears installed ({matchedApp})."
                                : "No matching installed program detected.";

                            string ageNote = (DateTime.UtcNow - file.LastWriteTimeUtc).TotalDays >= request.OldInstallerDays
                                ? $"Older than {request.OldInstallerDays} days."
                                : "Downloaded recently.";

                            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["InstalledMatch"] = matchedApp ?? string.Empty
                            };

                            items.Add(new CleanupItem
                            {
                                Id = CleanupItem.BuildId("Installers & Archives", file.FullName),
                                Name = file.Name,
                                Path = file.FullName,
                                SizeBytes = size,
                                IsDirectory = false,
                                Category = "Installers & Archives",
                                Tier = tier,
                                Reason = $"{file.Extension.ToUpperInvariant().TrimStart('.')} installer/archive · {installStatus} {ageNote}",
                                RiskNotes = classification.RiskNotes,
                                LastModifiedUtc = file.LastWriteTimeUtc,
                                FileCount = 1,
                                Metadata = metadata
                            });
                        }
                        catch { }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning($"Installer scan failed for '{root}': {ex.Message}");
                }
                return items;
            }, cancellationToken).ConfigureAwait(false);

            foldersChecked++;
            foreach (CleanupItem item in found)
            {
                cancellationToken.ThrowIfCancellationRequested();
                itemsFound++;
                bytesFound = StorageMetrics.AddSaturated(bytesFound, item.SizeBytes);
                yield return item;
            }
        }

        progress?.Report(new ScanProgress
        {
            StatusText = $"Installer scan complete · {itemsFound:N0} file(s) found",
            FoldersChecked = foldersChecked,
            ItemsFound = itemsFound,
            BytesFound = bytesFound,
            PercentComplete = 100
        });
    }

    private string[] BuildRoots()
    {
        var raw = new[]
        {
            _options.DownloadsDirectory,
            CombineSafe(_options.LocalAppDataDirectory, "Package Cache"),
            CombineSafe(_options.LocalAppDataDirectory, "Downloaded Installations"),
            CombineSafe(_options.ProgramDataDirectory, "Package Cache")
        };

        return raw.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
            .Select(p => Path.GetFullPath(p).TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? FindMatchingInstalledApp(string fileName, IReadOnlyCollection<string> installedNames)
    {
        if (installedNames.Count == 0)
            return null;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string[] tokens = TokenSplitRegex().Split(stem)
            .Where(t => t.Length >= 3 && !NoiseTokens.Contains(t) && !VersionTokenRegex().IsMatch(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (tokens.Length == 0)
            return null;

        foreach (string appName in installedNames)
        {
            int matched = tokens.Count(tok => appName.Contains(tok, StringComparison.OrdinalIgnoreCase));
            if (matched >= 1 && (tokens.Length == 1 ? tokens[0].Length >= 4 : matched >= Math.Min(2, tokens.Length)))
                return appName;
        }

        return null;
    }

    private static string CombineSafe(string root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root))
            return string.Empty;

        string path = root;
        foreach (string part in parts)
            path = Path.Combine(path, part);
        return path;
    }

    [GeneratedRegex(@"[^a-zA-Z0-9]+")]
    private static partial Regex TokenSplitRegex();

    [GeneratedRegex(@"^v?\d+(\.\d+)*$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionTokenRegex();
}

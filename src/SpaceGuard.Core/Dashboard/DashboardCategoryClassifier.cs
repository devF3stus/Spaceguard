using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SpaceGuard.Core.Dashboard;

public sealed class DashboardClassifierOptions
{
    public string WindowsDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public string ProgramFilesDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86Directory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public string ProgramDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public string UserProfileDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string LocalAppDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string RoamingAppDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public string UserTempDirectory { get; init; } = Path.GetTempPath();
    public string? DownloadsDirectory { get; init; }
}

public readonly record struct DashboardFileClassification(string Category, bool IsSafeReclaimable);

/// <summary>
/// Maps files on a drive into the 10 dashboard categories and identifies Safe-tier reclaimable bytes.
/// </summary>
public sealed class DashboardCategoryClassifier
{
    private static readonly HashSet<string> PhotoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif",
        ".tif", ".tiff", ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".svg", ".psd"
    };

    private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".flv", ".m4v", ".mpg", ".mpeg", ".ts"
    };

    private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".opus", ".aiff"
    };

    private static readonly HashSet<string> DocumentExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".csv",
        ".rtf", ".odt", ".ods", ".epub", ".json", ".xml", ".cs", ".ts", ".js", ".py",
        ".rs", ".go", ".java", ".cpp", ".h"
    };

    private static readonly HashSet<string> InstallerExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".msixbundle", ".iso"
    };

    private static readonly string[] SafeDeveloperSegments =
    {
        "\\node_modules\\",
        "\\.next\\",
        "\\.nuxt\\",
        "\\.venv\\",
        "\\venv\\",
        "\\__pycache__\\",
        "\\.turbo\\",
        "\\.parcel-cache\\",
        "\\target\\",
        "\\obj\\",
        "\\bin\\"
    };

    private static readonly string[] SystemRootNames =
    {
        "System Volume Information",
        "$Recycle.Bin",
        "Recovery",
        "Boot",
        "EFI",
        "Windows.old",
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys"
    };

    private readonly string _windowsDir;
    private readonly string _windowsTempDir;
    private readonly string _programFilesDir;
    private readonly string _programFilesX86Dir;
    private readonly string _programDataDir;
    private readonly string _programDataMicrosoftDir;
    private readonly string _localAppDataDir;
    private readonly string _roamingAppDataDir;
    private readonly string _userTempDir;
    private readonly string _localTempDir;
    private readonly string _downloadsDir;
    private readonly string _explorerDir;
    private readonly string _crashDumpsDir;
    private readonly string _userWerDir;
    private readonly string _localProgramsDir;
    private readonly string[] _browserUserDataRoots;
    private readonly string[] _globalDevCacheRoots;
    private readonly string[] _installerCacheRoots;

    public DashboardCategoryClassifier(DashboardClassifierOptions? options = null)
    {
        var opts = options ?? new DashboardClassifierOptions();

        _windowsDir = Normalize(opts.WindowsDirectory);
        _windowsTempDir = CombineSafe(_windowsDir, "Temp");
        _programFilesDir = Normalize(opts.ProgramFilesDirectory);
        _programFilesX86Dir = Normalize(opts.ProgramFilesX86Directory);
        _programDataDir = Normalize(opts.ProgramDataDirectory);
        _programDataMicrosoftDir = CombineSafe(_programDataDir, "Microsoft");
        string userProfile = Normalize(opts.UserProfileDirectory);
        _localAppDataDir = Normalize(opts.LocalAppDataDirectory);
        _roamingAppDataDir = Normalize(opts.RoamingAppDataDirectory);
        _userTempDir = Normalize(opts.UserTempDirectory);
        _localTempDir = CombineSafe(_localAppDataDir, "Temp");
        _downloadsDir = !string.IsNullOrWhiteSpace(opts.DownloadsDirectory)
            ? Normalize(opts.DownloadsDirectory)
            : CombineSafe(userProfile, "Downloads");

        _explorerDir = CombineSafe(_localAppDataDir, "Microsoft", "Windows", "Explorer");
        _crashDumpsDir = CombineSafe(_localAppDataDir, "CrashDumps");
        _userWerDir = CombineSafe(_localAppDataDir, "Microsoft", "Windows", "WER");
        _localProgramsDir = CombineSafe(_localAppDataDir, "Programs");

        _browserUserDataRoots = new[]
        {
            CombineSafe(_localAppDataDir, "Google", "Chrome", "User Data"),
            CombineSafe(_localAppDataDir, "Microsoft", "Edge", "User Data"),
            CombineSafe(_localAppDataDir, "BraveSoftware", "Brave-Browser", "User Data"),
            CombineSafe(_roamingAppDataDir, "Mozilla", "Firefox", "Profiles")
        }.Where(p => !string.IsNullOrEmpty(p)).ToArray();

        _globalDevCacheRoots = new[]
        {
            CombineSafe(_localAppDataDir, "npm-cache"),
            CombineSafe(_roamingAppDataDir, "npm-cache"),
            CombineSafe(_localAppDataDir, "Yarn", "Cache"),
            CombineSafe(userProfile, ".cache", "yarn"),
            CombineSafe(_localAppDataDir, "pnpm", "store"),
            CombineSafe(_localAppDataDir, "pnpm-store"),
            CombineSafe(userProfile, ".pnpm-store"),
            CombineSafe(_localAppDataDir, "pip", "Cache"),
            CombineSafe(userProfile, ".cache", "pip"),
            CombineSafe(userProfile, ".nuget", "packages"),
            CombineSafe(_localAppDataDir, "NuGet"),
            CombineSafe(userProfile, ".gradle", "caches"),
            CombineSafe(userProfile, ".m2", "repository"),
            CombineSafe(userProfile, ".cargo", "registry"),
            CombineSafe(_localAppDataDir, "Docker"),
            CombineSafe(_localAppDataDir, "ms-playwright"),
            CombineSafe(userProfile, ".cache", "puppeteer")
        }.Where(p => !string.IsNullOrEmpty(p)).ToArray();

        _installerCacheRoots = new[]
        {
            CombineSafe(_localAppDataDir, "Package Cache"),
            CombineSafe(_programDataDir, "Package Cache"),
            CombineSafe(_localAppDataDir, "Downloaded Installations")
        }.Where(p => !string.IsNullOrEmpty(p)).ToArray();
    }

    public DashboardFileClassification ClassifyFile(string fullPath, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return new DashboardFileClassification(DashboardCategories.Other, false);

        // 1. Temp & Caches (Safe reclaimable)
        if (IsDescendant(fullPath, _userTempDir) ||
            IsDescendant(fullPath, _localTempDir) ||
            IsDescendant(fullPath, _windowsTempDir) ||
            IsDescendant(fullPath, _crashDumpsDir) ||
            IsDescendant(fullPath, _userWerDir) ||
            IsBrowserCachePath(fullPath) ||
            IsThumbnailCache(fullPath, fileName))
        {
            return new DashboardFileClassification(DashboardCategories.TempAndCaches, IsSafeReclaimable: true);
        }

        // 2. Developer files (global caches vs regenerable project artifact trees)
        if (_globalDevCacheRoots.Any(root => IsSameOrDescendant(fullPath, root)))
        {
            return new DashboardFileClassification(DashboardCategories.DeveloperFiles, IsSafeReclaimable: false);
        }

        bool isUnderSystemApps = IsSameOrDescendant(fullPath, _windowsDir) ||
                                 IsSameOrDescendant(fullPath, _programFilesDir) ||
                                 IsSameOrDescendant(fullPath, _programFilesX86Dir) ||
                                 IsSameOrDescendant(fullPath, _programDataMicrosoftDir);

        if (!isUnderSystemApps && SafeDeveloperSegments.Any(seg => fullPath.Contains(seg, StringComparison.OrdinalIgnoreCase)))
        {
            return new DashboardFileClassification(DashboardCategories.DeveloperFiles, IsSafeReclaimable: true);
        }

        // 3. Windows & System
        if (IsSameOrDescendant(fullPath, _windowsDir) ||
            IsSameOrDescendant(fullPath, _programDataMicrosoftDir) ||
            IsPerDriveSystemPath(fullPath))
        {
            return new DashboardFileClassification(DashboardCategories.WindowsAndSystem, IsSafeReclaimable: false);
        }

        // 4. Apps & Programs
        if (IsSameOrDescendant(fullPath, _programFilesDir) ||
            IsSameOrDescendant(fullPath, _programFilesX86Dir) ||
            IsSameOrDescendant(fullPath, _localProgramsDir) ||
            IsSameOrDescendant(fullPath, _programDataDir))
        {
            return new DashboardFileClassification(DashboardCategories.AppsAndPrograms, IsSafeReclaimable: false);
        }

        string ext = Path.GetExtension(fileName);

        // 5. Downloads & Installers
        if (IsDescendant(fullPath, _downloadsDir) ||
            (InstallerExts.Contains(ext) && _installerCacheRoots.Any(r => IsDescendant(fullPath, r))))
        {
            return new DashboardFileClassification(DashboardCategories.DownloadsAndInstallers, IsSafeReclaimable: false);
        }

        // 6-9. Media & Documents by extension
        if (!string.IsNullOrEmpty(ext))
        {
            if (PhotoExts.Contains(ext))
                return new DashboardFileClassification(DashboardCategories.Photos, false);
            if (VideoExts.Contains(ext))
                return new DashboardFileClassification(DashboardCategories.Videos, false);
            if (AudioExts.Contains(ext))
                return new DashboardFileClassification(DashboardCategories.Audio, false);
            if (DocumentExts.Contains(ext))
                return new DashboardFileClassification(DashboardCategories.Documents, false);
        }

        return new DashboardFileClassification(DashboardCategories.Other, false);
    }

    private bool IsBrowserCachePath(string fullPath)
    {
        foreach (string root in _browserUserDataRoots)
        {
            if (!IsDescendant(fullPath, root))
                continue;

            if (fullPath.Contains("\\Cache\\", StringComparison.OrdinalIgnoreCase) ||
                fullPath.Contains("\\Code Cache\\", StringComparison.OrdinalIgnoreCase) ||
                fullPath.Contains("\\GPUCache\\", StringComparison.OrdinalIgnoreCase) ||
                fullPath.Contains("\\ShaderCache\\", StringComparison.OrdinalIgnoreCase) ||
                fullPath.Contains("\\cache2\\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private bool IsThumbnailCache(string fullPath, string fileName) =>
        IsDescendant(fullPath, _explorerDir) &&
        (fileName.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) ||
         fileName.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase)) &&
        fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase);

    private static bool IsPerDriveSystemPath(string fullPath)
    {
        if (fullPath.Length < 4 || fullPath[1] != ':' || fullPath[2] != '\\')
            return false;

        string root = fullPath[..3];
        foreach (string name in SystemRootNames)
        {
            string target = root + name;
            if (IsSameOrDescendant(fullPath, target))
                return true;
        }
        return false;
    }

    private static bool IsSameOrDescendant(string candidate, string root) =>
        !string.IsNullOrEmpty(root) &&
        (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase) || IsDescendant(candidate, root));

    private static bool IsDescendant(string candidate, string root)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(root))
            return false;

        string prefix = root.EndsWith('\\') ? root : root + "\\";
        return candidate.Length > prefix.Length &&
               candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string CombineSafe(string root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root))
            return string.Empty;

        string path = root;
        foreach (string part in parts)
            path = Path.Combine(path, part);
        return Normalize(path);
    }

    private static string Normalize(string? path) =>
        string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().Replace('/', '\\').TrimEnd('\\');
}

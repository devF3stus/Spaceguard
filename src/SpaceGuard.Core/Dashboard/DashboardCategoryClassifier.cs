using System;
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

public readonly record struct DirectoryClassificationContext(
    bool IsUniform,
    DashboardFileClassification UniformClassification,
    bool CheckThumbnailCache,
    bool CheckDriveRootSystemFiles,
    bool IsInstallerCacheDir);

/// <summary>
/// Maps files on a drive into the 10 dashboard categories and identifies Safe-tier reclaimable bytes.
/// Pre-normalizes prefixes and uses allocation-free <see cref="ReadOnlySpan{T}"/> matching and
/// per-directory uniform classification to avoid per-file string churn.
/// </summary>
public sealed class DashboardCategoryClassifier
{
    private readonly record struct PathPrefix(string Exact, string WithSlash)
    {
        public bool IsEmpty => string.IsNullOrEmpty(Exact);

        public static PathPrefix From(string normalized)
        {
            if (string.IsNullOrEmpty(normalized))
                return default;

            string withSlash = normalized.EndsWith('\\') ? normalized : normalized + "\\";
            return new PathPrefix(normalized, withSlash);
        }

        public bool IsSameOrDescendant(ReadOnlySpan<char> path)
        {
            if (IsEmpty)
                return false;

            return path.Equals(Exact, StringComparison.OrdinalIgnoreCase) || IsDescendant(path);
        }

        public bool IsDescendant(ReadOnlySpan<char> path)
        {
            if (IsEmpty)
                return false;

            return path.Length >= WithSlash.Length &&
                   path.StartsWith(WithSlash, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static readonly string[] SafeDeveloperSegmentNames =
    {
        "node_modules",
        ".next",
        ".nuxt",
        ".venv",
        "venv",
        "__pycache__",
        ".turbo",
        ".parcel-cache",
        "target",
        "obj",
        "bin"
    };

    private static readonly string[] BrowserCacheSegmentNames =
    {
        "Cache",
        "Code Cache",
        "GPUCache",
        "ShaderCache",
        "cache2"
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

    private static readonly string[] SystemRootDirNames =
    {
        "System Volume Information",
        "$Recycle.Bin",
        "Recovery",
        "Boot",
        "EFI",
        "Windows.old"
    };

    private readonly PathPrefix _windowsDir;
    private readonly PathPrefix _windowsTempDir;
    private readonly PathPrefix _programFilesDir;
    private readonly PathPrefix _programFilesX86Dir;
    private readonly PathPrefix _programDataDir;
    private readonly PathPrefix _programDataMicrosoftDir;
    private readonly PathPrefix _localAppDataDir;
    private readonly PathPrefix _roamingAppDataDir;
    private readonly PathPrefix _userTempDir;
    private readonly PathPrefix _localTempDir;
    private readonly PathPrefix _downloadsDir;
    private readonly PathPrefix _explorerDir;
    private readonly PathPrefix _crashDumpsDir;
    private readonly PathPrefix _userWerDir;
    private readonly PathPrefix _localProgramsDir;
    private readonly PathPrefix[] _browserUserDataRoots;
    private readonly PathPrefix[] _globalDevCacheRoots;
    private readonly PathPrefix[] _installerCacheRoots;

    public DashboardCategoryClassifier(DashboardClassifierOptions? options = null)
    {
        var opts = options ?? new DashboardClassifierOptions();

        _windowsDir = PathPrefix.From(Normalize(opts.WindowsDirectory));
        _windowsTempDir = PathPrefix.From(CombineSafe(_windowsDir.Exact, "Temp"));
        _programFilesDir = PathPrefix.From(Normalize(opts.ProgramFilesDirectory));
        _programFilesX86Dir = PathPrefix.From(Normalize(opts.ProgramFilesX86Directory));
        _programDataDir = PathPrefix.From(Normalize(opts.ProgramDataDirectory));
        _programDataMicrosoftDir = PathPrefix.From(CombineSafe(_programDataDir.Exact, "Microsoft"));
        string userProfile = Normalize(opts.UserProfileDirectory);
        _localAppDataDir = PathPrefix.From(Normalize(opts.LocalAppDataDirectory));
        _roamingAppDataDir = PathPrefix.From(Normalize(opts.RoamingAppDataDirectory));
        _userTempDir = PathPrefix.From(Normalize(opts.UserTempDirectory));
        _localTempDir = PathPrefix.From(CombineSafe(_localAppDataDir.Exact, "Temp"));
        _downloadsDir = PathPrefix.From(!string.IsNullOrWhiteSpace(opts.DownloadsDirectory)
            ? Normalize(opts.DownloadsDirectory)
            : CombineSafe(userProfile, "Downloads"));

        _explorerDir = PathPrefix.From(CombineSafe(_localAppDataDir.Exact, "Microsoft", "Windows", "Explorer"));
        _crashDumpsDir = PathPrefix.From(CombineSafe(_localAppDataDir.Exact, "CrashDumps"));
        _userWerDir = PathPrefix.From(CombineSafe(_localAppDataDir.Exact, "Microsoft", "Windows", "WER"));
        _localProgramsDir = PathPrefix.From(CombineSafe(_localAppDataDir.Exact, "Programs"));

        _browserUserDataRoots = new[]
        {
            CombineSafe(_localAppDataDir.Exact, "Google", "Chrome", "User Data"),
            CombineSafe(_localAppDataDir.Exact, "Microsoft", "Edge", "User Data"),
            CombineSafe(_localAppDataDir.Exact, "BraveSoftware", "Brave-Browser", "User Data"),
            CombineSafe(_roamingAppDataDir.Exact, "Mozilla", "Firefox", "Profiles")
        }.Where(p => !string.IsNullOrEmpty(p)).Select(PathPrefix.From).ToArray();

        _globalDevCacheRoots = new[]
        {
            CombineSafe(_localAppDataDir.Exact, "npm-cache"),
            CombineSafe(_roamingAppDataDir.Exact, "npm-cache"),
            CombineSafe(_localAppDataDir.Exact, "Yarn", "Cache"),
            CombineSafe(userProfile, ".cache", "yarn"),
            CombineSafe(_localAppDataDir.Exact, "pnpm", "store"),
            CombineSafe(_localAppDataDir.Exact, "pnpm-store"),
            CombineSafe(userProfile, ".pnpm-store"),
            CombineSafe(_localAppDataDir.Exact, "pip", "Cache"),
            CombineSafe(userProfile, ".cache", "pip"),
            CombineSafe(userProfile, ".nuget", "packages"),
            CombineSafe(_localAppDataDir.Exact, "NuGet"),
            CombineSafe(userProfile, ".gradle", "caches"),
            CombineSafe(userProfile, ".m2", "repository"),
            CombineSafe(userProfile, ".cargo", "registry"),
            CombineSafe(_localAppDataDir.Exact, "Docker"),
            CombineSafe(_localAppDataDir.Exact, "ms-playwright"),
            CombineSafe(userProfile, ".cache", "puppeteer")
        }.Where(p => !string.IsNullOrEmpty(p)).Select(PathPrefix.From).ToArray();

        _installerCacheRoots = new[]
        {
            CombineSafe(_localAppDataDir.Exact, "Package Cache"),
            CombineSafe(_programDataDir.Exact, "Package Cache"),
            CombineSafe(_localAppDataDir.Exact, "Downloaded Installations")
        }.Where(p => !string.IsNullOrEmpty(p)).Select(PathPrefix.From).ToArray();
    }

    public DirectoryClassificationContext ClassifyDirectory(ReadOnlySpan<char> directoryPath)
    {
        directoryPath = TrimDirectorySpan(directoryPath);
        if (directoryPath.IsEmpty)
            return default;

        // 1. Temp & Caches (Safe reclaimable)
        if (_userTempDir.IsSameOrDescendant(directoryPath) ||
            _localTempDir.IsSameOrDescendant(directoryPath) ||
            _windowsTempDir.IsSameOrDescendant(directoryPath) ||
            _crashDumpsDir.IsSameOrDescendant(directoryPath) ||
            _userWerDir.IsSameOrDescendant(directoryPath) ||
            IsBrowserCacheDirectory(directoryPath))
        {
            return new DirectoryClassificationContext(
                IsUniform: true,
                new DashboardFileClassification(DashboardCategories.TempAndCaches, IsSafeReclaimable: true),
                CheckThumbnailCache: false,
                CheckDriveRootSystemFiles: false,
                IsInstallerCacheDir: false);
        }

        // 2. Developer files (global caches vs regenerable project artifact trees)
        for (int i = 0; i < _globalDevCacheRoots.Length; i++)
        {
            if (_globalDevCacheRoots[i].IsSameOrDescendant(directoryPath))
            {
                return new DirectoryClassificationContext(
                    IsUniform: true,
                    new DashboardFileClassification(DashboardCategories.DeveloperFiles, IsSafeReclaimable: false),
                    CheckThumbnailCache: false,
                    CheckDriveRootSystemFiles: false,
                    IsInstallerCacheDir: false);
            }
        }

        bool isUnderSystemApps = _windowsDir.IsSameOrDescendant(directoryPath) ||
                                 _programFilesDir.IsSameOrDescendant(directoryPath) ||
                                 _programFilesX86Dir.IsSameOrDescendant(directoryPath) ||
                                 _programDataMicrosoftDir.IsSameOrDescendant(directoryPath);

        if (!isUnderSystemApps && ContainsAnySegment(directoryPath, SafeDeveloperSegmentNames))
        {
            return new DirectoryClassificationContext(
                IsUniform: true,
                new DashboardFileClassification(DashboardCategories.DeveloperFiles, IsSafeReclaimable: true),
                CheckThumbnailCache: false,
                CheckDriveRootSystemFiles: false,
                IsInstallerCacheDir: false);
        }

        // 3. Windows & System
        if (_windowsDir.IsSameOrDescendant(directoryPath) ||
            _programDataMicrosoftDir.IsSameOrDescendant(directoryPath) ||
            IsPerDriveSystemDirectory(directoryPath))
        {
            return new DirectoryClassificationContext(
                IsUniform: true,
                new DashboardFileClassification(DashboardCategories.WindowsAndSystem, IsSafeReclaimable: false),
                CheckThumbnailCache: false,
                CheckDriveRootSystemFiles: false,
                IsInstallerCacheDir: false);
        }

        // 4. Apps & Programs
        if (_programFilesDir.IsSameOrDescendant(directoryPath) ||
            _programFilesX86Dir.IsSameOrDescendant(directoryPath) ||
            _localProgramsDir.IsSameOrDescendant(directoryPath) ||
            _programDataDir.IsSameOrDescendant(directoryPath))
        {
            return new DirectoryClassificationContext(
                IsUniform: true,
                new DashboardFileClassification(DashboardCategories.AppsAndPrograms, IsSafeReclaimable: false),
                CheckThumbnailCache: false,
                CheckDriveRootSystemFiles: false,
                IsInstallerCacheDir: false);
        }

        // 5. Downloads & Installers
        if (_downloadsDir.IsSameOrDescendant(directoryPath))
        {
            return new DirectoryClassificationContext(
                IsUniform: true,
                new DashboardFileClassification(DashboardCategories.DownloadsAndInstallers, IsSafeReclaimable: false),
                CheckThumbnailCache: false,
                CheckDriveRootSystemFiles: false,
                IsInstallerCacheDir: false);
        }

        bool checkThumb = _explorerDir.IsSameOrDescendant(directoryPath);
        bool isDriveRoot = directoryPath.Length == 3 && directoryPath[1] == ':' && directoryPath[2] == '\\';
        bool isInstallerCache = false;
        for (int i = 0; i < _installerCacheRoots.Length; i++)
        {
            if (_installerCacheRoots[i].IsSameOrDescendant(directoryPath))
            {
                isInstallerCache = true;
                break;
            }
        }

        return new DirectoryClassificationContext(
            IsUniform: false,
            UniformClassification: default,
            CheckThumbnailCache: checkThumb,
            CheckDriveRootSystemFiles: isDriveRoot,
            IsInstallerCacheDir: isInstallerCache);
    }

    public DashboardFileClassification ClassifyFileInDirectory(in DirectoryClassificationContext dirCtx, ReadOnlySpan<char> fileName)
    {
        if (dirCtx.IsUniform)
            return dirCtx.UniformClassification;

        if (dirCtx.CheckThumbnailCache && IsThumbnailCacheFileName(fileName))
            return new DashboardFileClassification(DashboardCategories.TempAndCaches, IsSafeReclaimable: true);

        if (dirCtx.CheckDriveRootSystemFiles && IsSystemRootFileName(fileName))
            return new DashboardFileClassification(DashboardCategories.WindowsAndSystem, IsSafeReclaimable: false);

        ReadOnlySpan<char> ext = GetExtensionSpan(fileName);

        if (dirCtx.IsInstallerCacheDir && IsInstallerExtension(ext))
            return new DashboardFileClassification(DashboardCategories.DownloadsAndInstallers, IsSafeReclaimable: false);

        if (!ext.IsEmpty)
        {
            if (IsPhotoExtension(ext))
                return new DashboardFileClassification(DashboardCategories.Photos, false);
            if (IsVideoExtension(ext))
                return new DashboardFileClassification(DashboardCategories.Videos, false);
            if (IsAudioExtension(ext))
                return new DashboardFileClassification(DashboardCategories.Audio, false);
            if (IsDocumentExtension(ext))
                return new DashboardFileClassification(DashboardCategories.Documents, false);
        }

        return new DashboardFileClassification(DashboardCategories.Other, false);
    }

    public DashboardFileClassification ClassifyFile(string fullPath, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return new DashboardFileClassification(DashboardCategories.Other, false);

        ReadOnlySpan<char> pathSpan = fullPath.AsSpan().Trim();
        if (pathSpan.Contains('/'))
            pathSpan = fullPath.Trim().Replace('/', '\\').AsSpan();

        int lastSep = pathSpan.LastIndexOf('\\');
        if (lastSep <= 0)
            return ClassifyFileInDirectory(default, fileName.AsSpan());

        ReadOnlySpan<char> dirSpan = lastSep == 2 && pathSpan.Length > 2 && pathSpan[1] == ':'
            ? pathSpan[..3]
            : pathSpan[..lastSep];

        DirectoryClassificationContext dirCtx = ClassifyDirectory(dirSpan);
        ReadOnlySpan<char> nameSpan = string.IsNullOrEmpty(fileName)
            ? pathSpan[(lastSep + 1)..]
            : fileName.AsSpan();

        return ClassifyFileInDirectory(in dirCtx, nameSpan);
    }

    private bool IsBrowserCacheDirectory(ReadOnlySpan<char> directoryPath)
    {
        for (int i = 0; i < _browserUserDataRoots.Length; i++)
        {
            if (!_browserUserDataRoots[i].IsDescendant(directoryPath))
                continue;

            ReadOnlySpan<char> relative = directoryPath[_browserUserDataRoots[i].WithSlash.Length..];
            if (ContainsAnySegment(relative, BrowserCacheSegmentNames))
                return true;
        }

        return false;
    }

    private static bool IsPerDriveSystemDirectory(ReadOnlySpan<char> directoryPath)
    {
        if (directoryPath.Length < 4 || directoryPath[1] != ':' || directoryPath[2] != '\\')
            return false;

        ReadOnlySpan<char> afterRoot = directoryPath[3..];
        int slash = afterRoot.IndexOf('\\');
        ReadOnlySpan<char> topFolder = slash >= 0 ? afterRoot[..slash] : afterRoot;

        for (int i = 0; i < SystemRootDirNames.Length; i++)
        {
            if (topFolder.Equals(SystemRootDirNames[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsSystemRootFileName(ReadOnlySpan<char> fileName)
    {
        for (int i = 0; i < SystemRootNames.Length; i++)
        {
            if (fileName.Equals(SystemRootNames[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsThumbnailCacheFileName(ReadOnlySpan<char> fileName) =>
        fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase) &&
        (fileName.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) ||
         fileName.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsAnySegment(ReadOnlySpan<char> path, string[] segmentNames)
    {
        int start = 0;
        while (start <= path.Length)
        {
            int relSep = path[start..].IndexOf('\\');
            ReadOnlySpan<char> segment = relSep >= 0 ? path.Slice(start, relSep) : path[start..];

            if (!segment.IsEmpty)
            {
                for (int i = 0; i < segmentNames.Length; i++)
                {
                    if (segment.Equals(segmentNames[i], StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            if (relSep < 0)
                break;
            start += relSep + 1;
        }

        return false;
    }

    private static ReadOnlySpan<char> TrimDirectorySpan(ReadOnlySpan<char> path)
    {
        path = path.Trim();
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];

        if (path.Length > 3 && path[^1] == '\\')
            path = path.TrimEnd('\\');

        if (path.Length == 2 && path[1] == ':')
        {
            // Normalizing bare "C:" rarely happens; return stack-safe? Fall back cleanly only in that edge case.
            return string.Concat(path, "\\").AsSpan();
        }

        return path;
    }

    private static ReadOnlySpan<char> GetExtensionSpan(ReadOnlySpan<char> fileName)
    {
        int dot = fileName.LastIndexOf('.');
        if (dot < 0 || dot == fileName.Length - 1)
            return ReadOnlySpan<char>.Empty;

        return fileName[dot..];
    }

    private static bool IsInstallerExtension(ReadOnlySpan<char> ext) => ext.Length switch
    {
        4 => ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".msi", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".iso", StringComparison.OrdinalIgnoreCase),
        5 => ext.Equals(".msix", StringComparison.OrdinalIgnoreCase),
        11 => ext.Equals(".msixbundle", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static bool IsPhotoExtension(ReadOnlySpan<char> ext) => ext.Length switch
    {
        4 => ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".gif", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".tif", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".raw", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".cr2", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".cr3", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".nef", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".arw", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".dng", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".svg", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".psd", StringComparison.OrdinalIgnoreCase),
        5 => ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".heif", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static bool IsVideoExtension(ReadOnlySpan<char> ext) => ext.Length switch
    {
        3 => ext.Equals(".ts", StringComparison.OrdinalIgnoreCase),
        4 => ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".mkv", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".avi", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".wmv", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".flv", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".mpg", StringComparison.OrdinalIgnoreCase),
        5 => ext.Equals(".webm", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".mpeg", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static bool IsAudioExtension(ReadOnlySpan<char> ext) => ext.Length switch
    {
        4 => ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".aac", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".wma", StringComparison.OrdinalIgnoreCase),
        5 => ext.Equals(".flac", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".opus", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".aiff", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private static bool IsDocumentExtension(ReadOnlySpan<char> ext) => ext.Length switch
    {
        2 => ext.Equals(".h", StringComparison.OrdinalIgnoreCase),
        3 => ext.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".ts", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".js", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".py", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".rs", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".go", StringComparison.OrdinalIgnoreCase),
        4 => ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".doc", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".xls", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".ppt", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".rtf", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".odt", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".ods", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".xml", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".cpp", StringComparison.OrdinalIgnoreCase),
        5 => ext.Equals(".docx", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".epub", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
             ext.Equals(".java", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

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

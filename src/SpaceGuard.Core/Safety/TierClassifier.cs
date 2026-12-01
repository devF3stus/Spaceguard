using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SpaceGuard.Core.Safety;

public sealed record TierClassification(
    SafetyTier Tier,
    string Reason,
    string? RiskNotes = null,
    string? ReinstallHint = null);

public sealed record ClassificationContext(
    bool IsDirectory = false,
    bool IsProjectArtifact = false,
    bool? HasLockfile = null,
    string? ProjectKind = null);

public sealed class TierClassifierOptions
{
    public string WindowsDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public string UserProfileDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string LocalAppDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string RoamingAppDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public string ProgramDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public string UserTempDirectory { get; init; } = Path.GetTempPath();
    public string? DownloadsDirectory { get; init; }
}

/// <summary>
/// Allowlist-first safety classifier.
/// Any path blocked by <see cref="PathGuard"/> is always <see cref="SafetyTier.Protected"/>,
/// and any unrecognized location defaults to <see cref="SafetyTier.Caution"/>, never <see cref="SafetyTier.Safe"/>.
/// </summary>
public sealed class TierClassifier
{
    private sealed record ArtifactRule(string Reason, string ReinstallHint, bool IsDependencyTree = false);

    private static readonly Dictionary<string, ArtifactRule> ArtifactRules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["node_modules"] = new("Regenerable Node.js project dependencies.", "Reinstall with npm install / equivalent.", IsDependencyTree: true),
        [".next"] = new("Regenerable Next.js build output.", "Rebuild project to regenerate (npm run build / next build)."),
        [".nuxt"] = new("Regenerable Nuxt build output.", "Rebuild project to regenerate (nuxt build)."),
        ["dist"] = new("Regenerable distribution build output.", "Rebuild project to regenerate."),
        ["build"] = new("Regenerable project build output.", "Rebuild project to regenerate."),
        ["out"] = new("Regenerable project output folder.", "Rebuild project to regenerate."),
        [".venv"] = new("Regenerable Python virtual environment.", "Recreate with python -m venv .venv and reinstall requirements.", IsDependencyTree: true),
        ["venv"] = new("Regenerable Python virtual environment.", "Recreate with python -m venv venv and reinstall requirements.", IsDependencyTree: true),
        ["__pycache__"] = new("Regenerable Python bytecode cache.", "Regenerated automatically when Python runs."),
        ["target"] = new("Regenerable Rust/JVM build output.", "Rebuild with cargo build / mvn compile."),
        ["bin"] = new("Regenerable .NET compiled binary output.", "Rebuild with dotnet build."),
        ["obj"] = new("Regenerable .NET intermediate build output.", "Rebuild with dotnet build."),
        [".gradle"] = new("Regenerable project-local Gradle build cache.", "Regenerated automatically on next Gradle build."),
        [".turbo"] = new("Regenerable Turborepo build cache.", "Regenerated automatically on next turbo run."),
        [".parcel-cache"] = new("Regenerable Parcel bundler cache.", "Regenerated automatically on next Parcel build.")
    };

    private static readonly HashSet<string> InstallerAndArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".msixbundle", ".iso", ".zip", ".7z", ".cab"
    };

    private static readonly string[] ChromiumCacheLeaves =
    {
        "Cache",
        "Cache_Data",
        "Code Cache",
        "GPUCache",
        "GrShaderCache",
        "ShaderCache"
    };

    private static readonly string[] RestorePointHints =
    {
        "SystemRestore",
        "ShadowCopy",
        "RestorePoint"
    };

    private readonly PathGuard _pathGuard;
    private readonly string _windowsTempDir;
    private readonly string _softwareDistDownloadDir;
    private readonly string _userTempDir;
    private readonly string _localTempDir;
    private readonly string _downloadsDir;
    private readonly string _explorerDir;
    private readonly string _crashDumpsDir;
    private readonly string _userWerArchiveDir;
    private readonly string _userWerQueueDir;
    private readonly string _firefoxProfilesDir;
    private readonly string[] _chromiumUserDataRoots;
    private readonly List<(string Path, string Reason)> _globalCautionRoots;
    private readonly string[] _installerCacheRoots;

    public TierClassifier(PathGuard pathGuard, TierClassifierOptions? options = null)
    {
        _pathGuard = pathGuard ?? throw new ArgumentNullException(nameof(pathGuard));
        var opts = options ?? new TierClassifierOptions();

        string windows = Normalize(opts.WindowsDirectory);
        string userProfile = Normalize(opts.UserProfileDirectory);
        string localAppData = Normalize(opts.LocalAppDataDirectory);
        string roamingAppData = Normalize(opts.RoamingAppDataDirectory);
        string programData = Normalize(opts.ProgramDataDirectory);

        _windowsTempDir = CombineIfPresent(windows, "Temp");
        _softwareDistDownloadDir = CombineIfPresent(windows, "SoftwareDistribution", "Download");
        _userTempDir = Normalize(opts.UserTempDirectory);
        _localTempDir = CombineIfPresent(localAppData, "Temp");
        _downloadsDir = !string.IsNullOrWhiteSpace(opts.DownloadsDirectory)
            ? Normalize(opts.DownloadsDirectory)
            : CombineIfPresent(userProfile, "Downloads");

        _explorerDir = CombineIfPresent(localAppData, "Microsoft", "Windows", "Explorer");
        _crashDumpsDir = CombineIfPresent(localAppData, "CrashDumps");
        _userWerArchiveDir = CombineIfPresent(localAppData, "Microsoft", "Windows", "WER", "ReportArchive");
        _userWerQueueDir = CombineIfPresent(localAppData, "Microsoft", "Windows", "WER", "ReportQueue");
        _firefoxProfilesDir = CombineIfPresent(roamingAppData, "Mozilla", "Firefox", "Profiles");

        _chromiumUserDataRoots = new[]
        {
            CombineIfPresent(localAppData, "Google", "Chrome", "User Data"),
            CombineIfPresent(localAppData, "Microsoft", "Edge", "User Data"),
            CombineIfPresent(localAppData, "BraveSoftware", "Brave-Browser", "User Data"),
            CombineIfPresent(roamingAppData, "Opera Software", "Opera Stable"),
            CombineIfPresent(localAppData, "Vivaldi", "User Data")
        }.Where(p => !string.IsNullOrEmpty(p)).ToArray();

        _globalCautionRoots = new List<(string Path, string Reason)>();
        AddGlobalCaution(CombineIfPresent(localAppData, "npm-cache"), "Global npm cache; clearing may slow down future npm installs.");
        AddGlobalCaution(CombineIfPresent(roamingAppData, "npm-cache"), "Global npm cache; clearing may slow down future npm installs.");
        AddGlobalCaution(CombineIfPresent(localAppData, "Yarn", "Cache"), "Global Yarn cache; packages will be re-downloaded on next install.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".cache", "yarn"), "Global Yarn cache; packages will be re-downloaded on next install.");
        AddGlobalCaution(CombineIfPresent(localAppData, "pnpm", "store"), "Global pnpm content-addressable store; clearing requires re-downloading packages.");
        AddGlobalCaution(CombineIfPresent(localAppData, "pnpm-store"), "Global pnpm store; clearing requires re-downloading packages.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".pnpm-store"), "Global pnpm store; clearing requires re-downloading packages.");
        AddGlobalCaution(CombineIfPresent(localAppData, "pip", "Cache"), "Global Python pip cache; packages will be re-downloaded on next install.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".cache", "pip"), "Global Python pip cache; packages will be re-downloaded on next install.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".nuget", "packages"), "Global NuGet package cache; builds will restore packages again.");
        AddGlobalCaution(CombineIfPresent(localAppData, "NuGet", "v3-cache"), "NuGet HTTP cache; next restore will re-fetch package metadata.");
        AddGlobalCaution(CombineIfPresent(localAppData, "NuGet", "plugins-cache"), "NuGet credential/plugin cache; next restore may re-authenticate or re-download.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".gradle", "caches"), "Global Gradle dependency cache; builds will re-download dependencies.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".gradle", "wrapper"), "Global Gradle wrapper distribution cache; Gradle will re-download versions.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".m2", "repository"), "Global Maven local repository; builds will re-download artifacts.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".cargo", "registry"), "Global Rust Cargo crate registry cache; builds will re-download crates.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".cargo", "git"), "Global Rust Cargo git cache; builds will re-clone git dependencies.");
        AddGlobalCaution(CombineIfPresent(localAppData, "Docker"), "Docker Desktop local data/images; removing may discard container images or volumes.");
        AddGlobalCaution(CombineIfPresent(programData, "DockerDesktop"), "Docker Desktop shared data; review carefully before removing.");
        AddGlobalCaution(CombineIfPresent(localAppData, "Android", "Sdk"), "Android SDK installation; removing breaks Android builds until reinstalled.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".android", "avd"), "Android Virtual Device emulator images; removing deletes emulator state.");
        AddGlobalCaution(CombineIfPresent(localAppData, "Microsoft", "VisualStudio"), "Visual Studio component/cache data; clearing may require repair or re-sign-in.");
        AddGlobalCaution(CombineIfPresent(roamingAppData, "Code", "Cache"), "VS Code cache; clearing may slow next launch or require extension re-indexing.");
        AddGlobalCaution(CombineIfPresent(roamingAppData, "Code", "CachedData"), "VS Code cached bytecode; regenerated on next launch.");
        AddGlobalCaution(CombineIfPresent(roamingAppData, "Code", "CachedExtensionVSIXs"), "VS Code cached extension installers; extensions remain installed.");
        AddGlobalCaution(CombineIfPresent(localAppData, "ms-playwright"), "Playwright browser binaries; tests will re-download browsers.");
        AddGlobalCaution(CombineIfPresent(userProfile, ".cache", "puppeteer"), "Puppeteer browser binaries; scripts will re-download browsers.");

        _installerCacheRoots = new[]
        {
            _downloadsDir,
            CombineIfPresent(localAppData, "Package Cache"),
            CombineIfPresent(programData, "Package Cache"),
            CombineIfPresent(localAppData, "Downloaded Installations")
        }.Where(p => !string.IsNullOrEmpty(p)).ToArray();

        void AddGlobalCaution(string candidate, string reason)
        {
            if (!string.IsNullOrEmpty(candidate))
                _globalCautionRoots.Add((candidate, reason));
        }
    }

    public TierClassification Classify(string path, ClassificationContext? context = null)
    {
        // 1. Structural protection always wins and maps to Protected.
        PathGuardResult guard = _pathGuard.Check(path);
        if (!guard.IsAllowed)
        {
            return new TierClassification(SafetyTier.Protected, guard.Reason);
        }

        string candidate = guard.NormalizedPath;

        // 2. Explicit Caution rules checked BEFORE Safe allowlist.
        if (IsStrictDescendant(candidate, _softwareDistDownloadDir))
        {
            return new TierClassification(
                SafetyTier.Caution,
                "Windows Update download cache; pending or paused updates may need to be downloaded again.",
                RiskNotes: "Review whether a Windows Update install or reboot is pending.");
        }

        if (IsWindowsOldPath(candidate))
        {
            return new TierClassification(
                SafetyTier.Caution,
                "Previous Windows installation (Windows.old); removing deletes the option to roll back Windows.",
                RiskNotes: "Irreversible for Windows rollback once emptied from the Recycle Bin.");
        }

        if (RestorePointHints.Any(hint => candidate.Contains(hint, StringComparison.OrdinalIgnoreCase)))
        {
            return new TierClassification(
                SafetyTier.Caution,
                "Restore-point or shadow-copy related data; removing may affect system recovery options.",
                RiskNotes: "Review carefully before removing.");
        }

        foreach (var (globalRoot, reason) in _globalCautionRoots)
        {
            if (IsSameOrDescendant(candidate, globalRoot))
            {
                return new TierClassification(
                    SafetyTier.Caution,
                    reason,
                    RiskNotes: "Next install or build may re-download packages or tools.");
            }
        }

        if (IsInstallerOrArchiveCandidate(candidate))
        {
            return new TierClassification(
                SafetyTier.Caution,
                "Installer or archive file; verify you no longer need it before removing.",
                RiskNotes: "Downloaded installers or archives may be personal or needed for future reinstalls.");
        }

        // 3. Explicit Safe allowlist.
        if (IsStrictDescendant(candidate, _userTempDir) || IsStrictDescendant(candidate, _localTempDir))
        {
            return new TierClassification(
                SafetyTier.Safe,
                "User temporary files created by applications; safe to remove when not in use.");
        }

        if (IsStrictDescendant(candidate, _windowsTempDir))
        {
            return new TierClassification(
                SafetyTier.Safe,
                "Windows temporary files; safe to remove when not in use.");
        }

        if (IsKnownBrowserCache(candidate))
        {
            return new TierClassification(
                SafetyTier.Safe,
                "Browser cache files; websites and web apps re-download cached assets automatically.");
        }

        if (IsExplorerThumbnailOrIconCache(candidate))
        {
            return new TierClassification(
                SafetyTier.Safe,
                "Windows Explorer thumbnail or icon cache; regenerated automatically as needed.");
        }

        if (IsStrictDescendant(candidate, _crashDumpsDir) ||
            IsStrictDescendant(candidate, _userWerArchiveDir) ||
            IsStrictDescendant(candidate, _userWerQueueDir))
        {
            return new TierClassification(
                SafetyTier.Safe,
                "Application crash dump or Windows Error Reporting diagnostic log; safe to remove.");
        }

        if (TryClassifyProjectArtifact(candidate, context, out TierClassification? artifactResult))
        {
            return artifactResult!;
        }

        // 4. Default conservative rule: anything unrecognized is NEVER Safe.
        return new TierClassification(
            SafetyTier.Caution,
            "Unrecognized location; SpaceGuard only preselects known safe locations—review before removing.");
    }

    private bool IsKnownBrowserCache(string candidate)
    {
        foreach (string userDataRoot in _chromiumUserDataRoots)
        {
            if (!IsStrictDescendant(candidate, userDataRoot))
                continue;

            string relative = candidate[(userDataRoot.Length + 1)..];
            string[] segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                // Matches <UserData>\<Profile>\<CacheFolder> or descendants inside it.
                for (int i = 1; i < segments.Length; i++)
                {
                    if (ChromiumCacheLeaves.Contains(segments[i], StringComparer.OrdinalIgnoreCase))
                        return true;
                }
            }
        }

        if (!string.IsNullOrEmpty(_firefoxProfilesDir) && IsStrictDescendant(candidate, _firefoxProfilesDir))
        {
            string relative = candidate[(_firefoxProfilesDir.Length + 1)..];
            string[] segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2 && string.Equals(segments[1], "cache2", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private bool IsExplorerThumbnailOrIconCache(string candidate)
    {
        if (string.IsNullOrEmpty(_explorerDir) || !IsStrictDescendant(candidate, _explorerDir))
            return false;

        string fileName = Path.GetFileName(candidate);
        return (fileName.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase)) &&
               fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsInstallerOrArchiveCandidate(string candidate)
    {
        string ext = Path.GetExtension(candidate);
        if (string.IsNullOrEmpty(ext) || !InstallerAndArchiveExtensions.Contains(ext))
            return false;

        return _installerCacheRoots.Any(root => IsStrictDescendant(candidate, root));
    }

    private static bool TryClassifyProjectArtifact(
        string candidate,
        ClassificationContext? context,
        out TierClassification? classification)
    {
        string leaf = Path.GetFileName(candidate);
        bool allowLeafMatch = context?.IsProjectArtifact == true || context == null || context.IsDirectory;

        if (allowLeafMatch && ArtifactRules.TryGetValue(leaf, out ArtifactRule? rule))
        {
            string? riskNotes = null;
            if (rule.IsDependencyTree &&
                string.Equals(leaf, "node_modules", StringComparison.OrdinalIgnoreCase) &&
                context?.HasLockfile == false)
            {
                riskNotes = "No lockfile detected (package-lock.json, yarn.lock, or pnpm-lock.yaml); reinstalling may resolve newer dependency versions.";
            }

            classification = new TierClassification(
                SafetyTier.Safe,
                rule.Reason,
                RiskNotes: riskNotes,
                ReinstallHint: rule.ReinstallHint);
            return true;
        }

        if (context?.IsProjectArtifact == true)
        {
            classification = new TierClassification(
                SafetyTier.Safe,
                "Regenerable project build or dependency artifact.",
                ReinstallHint: "Reinstall dependencies or rebuild the project to regenerate.");
            return true;
        }

        classification = null;
        return false;
    }

    private static bool IsWindowsOldPath(string candidate)
    {
        string? root = Path.GetPathRoot(candidate);
        if (string.IsNullOrEmpty(root))
            return false;

        string windowsOld = Normalize(Path.Combine(root, "Windows.old"));
        return IsSameOrDescendant(candidate, windowsOld);
    }

    private static string CombineIfPresent(string root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root))
            return string.Empty;

        string combined = root;
        foreach (string part in parts)
            combined = Path.Combine(combined, part);

        return Normalize(combined);
    }

    private static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        string cleaned = path.Trim().Replace('/', '\\');
        if (cleaned.Length == 3 && cleaned[1] == ':' && cleaned[2] == '\\')
            return cleaned;

        string trimmed = cleaned.TrimEnd('\\');
        return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + "\\" : trimmed;
    }

    private static bool IsSameOrDescendant(string candidate, string root) =>
        !string.IsNullOrEmpty(root) &&
        (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase) || IsStrictDescendant(candidate, root));

    private static bool IsStrictDescendant(string candidate, string root)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(root))
            return false;

        string prefix = root.EndsWith('\\') ? root : root + "\\";
        return candidate.Length > prefix.Length &&
               candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

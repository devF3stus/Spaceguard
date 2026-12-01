using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SpaceGuard.Core.Safety;

public enum PathGuardBlockReason
{
    None,
    InvalidOrUnresolvable,
    NonFixedDrive,
    ProtectedSystemPath,
    ProtectedRoot,
    SymlinkOrJunctionToProtected,
    UserExcluded
}

public sealed record PathGuardResult(
    bool IsAllowed,
    PathGuardBlockReason BlockReason,
    string NormalizedPath,
    string? ResolvedPath,
    string Reason);

public sealed class PathGuardOptions
{
    public string WindowsDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public string ProgramFilesDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86Directory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public string ProgramDataDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public string UserProfileDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string AppDataRoamingDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public string AppDataLocalDirectory { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string? SystemDriveRoot { get; init; }
}

/// <summary>
/// Structural path protection enforced before every deletion.
/// Fails closed if any path cannot be normalized or resolved.
/// </summary>
public sealed class PathGuard
{
    private static readonly string[] PerDriveProtectedNames =
    {
        "System Volume Information",
        "$Recycle.Bin",
        "Recovery",
        "Boot",
        "EFI",
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys"
    };

    private readonly IPathSystem _pathSystem;
    private readonly object _exclusionsLock = new();
    private readonly List<string> _userExclusions = new();

    private readonly string _windowsDir;
    private readonly string _windowsTempDir;
    private readonly string _softwareDistDownloadDir;
    private readonly string _winSxSDir;
    private readonly string _driversDir;
    private readonly string _programFilesDir;
    private readonly string _programFilesX86Dir;
    private readonly string _programDataDir;
    private readonly string _programDataMicrosoftDir;
    private readonly string _userProfileDir;
    private readonly string _usersRootDir;
    private readonly string _appDataRootDir;
    private readonly string _appDataRoamingDir;
    private readonly string _appDataLocalDir;

    public PathGuard(IPathSystem? pathSystem = null, PathGuardOptions? options = null, IEnumerable<string>? userExclusions = null)
    {
        _pathSystem = pathSystem ?? new WindowsPathSystem();
        var opts = options ?? new PathGuardOptions();

        _windowsDir = NormalizeDirectory(opts.WindowsDirectory);
        _windowsTempDir = string.IsNullOrEmpty(_windowsDir) ? string.Empty : NormalizeDirectory(Path.Combine(_windowsDir, "Temp"));
        _softwareDistDownloadDir = string.IsNullOrEmpty(_windowsDir) ? string.Empty : NormalizeDirectory(Path.Combine(_windowsDir, "SoftwareDistribution", "Download"));
        _winSxSDir = string.IsNullOrEmpty(_windowsDir) ? string.Empty : NormalizeDirectory(Path.Combine(_windowsDir, "WinSxS"));
        _driversDir = string.IsNullOrEmpty(_windowsDir) ? string.Empty : NormalizeDirectory(Path.Combine(_windowsDir, "System32", "drivers"));

        _programFilesDir = NormalizeDirectory(opts.ProgramFilesDirectory);
        _programFilesX86Dir = NormalizeDirectory(opts.ProgramFilesX86Directory);
        _programDataDir = NormalizeDirectory(opts.ProgramDataDirectory);
        _programDataMicrosoftDir = string.IsNullOrEmpty(_programDataDir) ? string.Empty : NormalizeDirectory(Path.Combine(_programDataDir, "Microsoft"));

        _userProfileDir = NormalizeDirectory(opts.UserProfileDirectory);
        string? systemRoot = !string.IsNullOrEmpty(opts.SystemDriveRoot)
            ? NormalizeRoot(opts.SystemDriveRoot)
            : (!string.IsNullOrEmpty(_windowsDir) ? NormalizeRoot(Path.GetPathRoot(_windowsDir)) : null);
        _usersRootDir = !string.IsNullOrEmpty(systemRoot) ? NormalizeDirectory(Path.Combine(systemRoot, "Users")) : string.Empty;

        _appDataRoamingDir = NormalizeDirectory(opts.AppDataRoamingDirectory);
        _appDataLocalDir = NormalizeDirectory(opts.AppDataLocalDirectory);
        _appDataRootDir = !string.IsNullOrEmpty(_userProfileDir)
            ? NormalizeDirectory(Path.Combine(_userProfileDir, "AppData"))
            : NormalizeDirectory(Path.GetDirectoryName(_appDataLocalDir));

        if (userExclusions != null)
            SetUserExclusions(userExclusions);
    }

    public IReadOnlyList<string> GetUserExclusions()
    {
        lock (_exclusionsLock)
            return _userExclusions.ToArray();
    }

    public void SetUserExclusions(IEnumerable<string> paths)
    {
        var normalized = new List<string>();
        foreach (string raw in paths ?? Array.Empty<string>())
        {
            string norm = NormalizeDirectory(raw);
            if (!string.IsNullOrEmpty(norm) && !normalized.Contains(norm, StringComparer.OrdinalIgnoreCase))
                normalized.Add(norm);
        }

        lock (_exclusionsLock)
        {
            _userExclusions.Clear();
            _userExclusions.AddRange(normalized);
        }
    }

    public bool AddUserExclusion(string path)
    {
        string norm = NormalizeDirectory(path);
        if (string.IsNullOrEmpty(norm))
            return false;

        lock (_exclusionsLock)
        {
            if (_userExclusions.Contains(norm, StringComparer.OrdinalIgnoreCase))
                return false;
            _userExclusions.Add(norm);
            return true;
        }
    }

    public bool RemoveUserExclusion(string path)
    {
        string norm = NormalizeDirectory(path);
        if (string.IsNullOrEmpty(norm))
            return false;

        lock (_exclusionsLock)
            return _userExclusions.RemoveAll(e => string.Equals(e, norm, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    public bool IsProtected(string? path, out string reason)
    {
        var result = Check(path);
        reason = result.Reason;
        return !result.IsAllowed && result.BlockReason is PathGuardBlockReason.ProtectedSystemPath
            or PathGuardBlockReason.ProtectedRoot
            or PathGuardBlockReason.SymlinkOrJunctionToProtected
            or PathGuardBlockReason.InvalidOrUnresolvable;
    }

    public PathGuardResult Check(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Fail(PathGuardBlockReason.InvalidOrUnresolvable, string.Empty, null, "Path is empty or missing.");

        string trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return Fail(PathGuardBlockReason.InvalidOrUnresolvable, trimmed, null, "Device namespace paths are refused.");
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            return Fail(PathGuardBlockReason.NonFixedDrive, trimmed, null, "Network (UNC) paths cannot be sent to the Recycle Bin.");

        string normalized;
        try
        {
            if (!Path.IsPathFullyQualified(trimmed))
                return Fail(PathGuardBlockReason.InvalidOrUnresolvable, trimmed, null, "Relative or unrooted paths are refused.");

            normalized = NormalizeDirectory(Path.GetFullPath(trimmed));
        }
        catch
        {
            return Fail(PathGuardBlockReason.InvalidOrUnresolvable, trimmed, null, "Path format could not be normalized.");
        }

        if (string.IsNullOrEmpty(normalized))
            return Fail(PathGuardBlockReason.InvalidOrUnresolvable, trimmed, null, "Path could not be normalized.");

        // Fail closed if canonical final path cannot be resolved.
        string? resolvedRaw = _pathSystem.ResolveFinalPath(normalized);
        if (string.IsNullOrWhiteSpace(resolvedRaw))
            return Fail(PathGuardBlockReason.InvalidOrUnresolvable, normalized, null, "Path could not be resolved safely.");

        string resolved;
        try
        {
            resolved = NormalizeDirectory(Path.GetFullPath(resolvedRaw));
        }
        catch
        {
            return Fail(PathGuardBlockReason.InvalidOrUnresolvable, normalized, resolvedRaw, "Resolved target path could not be normalized.");
        }

        if (string.IsNullOrEmpty(resolved))
            return Fail(PathGuardBlockReason.InvalidOrUnresolvable, normalized, resolvedRaw, "Resolved target path is invalid.");

        // Check drive type on both the input path and its resolved target.
        string? normRoot = Path.GetPathRoot(normalized);
        string? resRoot = Path.GetPathRoot(resolved);

        if (string.IsNullOrEmpty(normRoot) || _pathSystem.GetDriveType(normRoot) != DriveType.Fixed)
            return Fail(PathGuardBlockReason.NonFixedDrive, normalized, resolved, $"Drive '{normRoot ?? normalized}' is not a fixed local drive; Recycle Bin deletion is refused.");

        if (string.IsNullOrEmpty(resRoot) || _pathSystem.GetDriveType(resRoot) != DriveType.Fixed)
            return Fail(PathGuardBlockReason.NonFixedDrive, normalized, resolved, $"Resolved target drive '{resRoot ?? resolved}' is not a fixed local drive; deletion is refused.");

        // Evaluate structural protection on the canonical resolved path FIRST so junctions/symlinks
        // pointing into protected locations are always caught as protected.
        var resolvedCheck = EvaluateProtection(resolved);
        var normalizedCheck = EvaluateProtection(normalized);

        if (!resolvedCheck.IsProtected && normalizedCheck.IsProtected)
            return Fail(normalizedCheck.ReasonKind, normalized, resolved, normalizedCheck.Message);

        if (resolvedCheck.IsProtected)
        {
            if (!normalizedCheck.IsProtected && !string.Equals(normalized, resolved, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    PathGuardBlockReason.SymlinkOrJunctionToProtected,
                    normalized,
                    resolved,
                    $"Path resolves through a symlink or junction to protected location '{resolved}': {resolvedCheck.Message}");
            }

            return Fail(resolvedCheck.ReasonKind, normalized, resolved, resolvedCheck.Message);
        }

        // User exclusions apply to both logical and resolved paths.
        if (IsUserExcluded(normalized, out string excludedRule) || IsUserExcluded(resolved, out excludedRule))
        {
            return Fail(
                PathGuardBlockReason.UserExcluded,
                normalized,
                resolved,
                $"Path is protected by user exclusion rule '{excludedRule}'.");
        }

        return new PathGuardResult(true, PathGuardBlockReason.None, normalized, resolved, "Allowed");
    }

    private (bool IsProtected, PathGuardBlockReason ReasonKind, string Message) EvaluateProtection(string candidate)
    {
        string? root = NormalizeRoot(Path.GetPathRoot(candidate));
        if (string.IsNullOrEmpty(root))
            return (true, PathGuardBlockReason.InvalidOrUnresolvable, "Missing drive root.");

        // 1. Drive roots (e.g. C:\, D:\)
        if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
            return (true, PathGuardBlockReason.ProtectedRoot, $"Drive root '{root}' cannot be deleted.");

        // 2. Per-drive protected OS folders & system paging/hibernation files
        foreach (string name in PerDriveProtectedNames)
        {
            string protectedTarget = NormalizeDirectory(Path.Combine(root, name));
            if (IsSameOrDescendant(candidate, protectedTarget))
            {
                return (true, PathGuardBlockReason.ProtectedSystemPath,
                    $"'{protectedTarget}' is a protected Windows system volume/boot location.");
            }
        }

        // 3. Windows directory (with narrow strict-descendant exceptions: Temp\* and SoftwareDistribution\Download\*)
        if (!string.IsNullOrEmpty(_windowsDir) && IsSameOrDescendant(candidate, _windowsDir))
        {
            if (IsStrictDescendant(candidate, _windowsTempDir) ||
                IsStrictDescendant(candidate, _softwareDistDownloadDir))
            {
                return (false, PathGuardBlockReason.None, string.Empty);
            }

            if (string.Equals(candidate, _windowsTempDir, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate, _softwareDistDownloadDir, StringComparison.OrdinalIgnoreCase))
            {
                return (true, PathGuardBlockReason.ProtectedRoot,
                    $"Container folder '{candidate}' cannot be deleted; only items inside it may be cleaned.");
            }

            if (!string.IsNullOrEmpty(_winSxSDir) && IsSameOrDescendant(candidate, _winSxSDir))
                return (true, PathGuardBlockReason.ProtectedSystemPath, "WinSxS contains Windows component store files required for system updates and stability.");

            if (!string.IsNullOrEmpty(_driversDir) && IsSameOrDescendant(candidate, _driversDir))
                return (true, PathGuardBlockReason.ProtectedSystemPath, "Windows device drivers are required for hardware and OS boot.");

            return (true, PathGuardBlockReason.ProtectedSystemPath, "Deleting Windows system files can stop Windows from booting or working.");
        }

        // 4. Program Files & Program Files (x86)
        if (!string.IsNullOrEmpty(_programFilesDir) && IsSameOrDescendant(candidate, _programFilesDir))
            return (true, PathGuardBlockReason.ProtectedSystemPath, "Program Files is protected; use app uninstallers rather than file deletion.");

        if (!string.IsNullOrEmpty(_programFilesX86Dir) && IsSameOrDescendant(candidate, _programFilesX86Dir))
            return (true, PathGuardBlockReason.ProtectedSystemPath, "Program Files (x86) is protected; use app uninstallers rather than file deletion.");

        // 5. ProgramData root & ProgramData\Microsoft tree
        if (!string.IsNullOrEmpty(_programDataMicrosoftDir) && IsSameOrDescendant(candidate, _programDataMicrosoftDir))
            return (true, PathGuardBlockReason.ProtectedSystemPath, "ProgramData\\Microsoft contains core Windows and Defender data.");

        if (!string.IsNullOrEmpty(_programDataDir) && string.Equals(candidate, _programDataDir, StringComparison.OrdinalIgnoreCase))
            return (true, PathGuardBlockReason.ProtectedRoot, "ProgramData root folder is protected.");

        // 6. User profile roots and AppData roots
        if (!string.IsNullOrEmpty(_usersRootDir))
        {
            if (string.Equals(candidate, _usersRootDir, StringComparison.OrdinalIgnoreCase))
                return (true, PathGuardBlockReason.ProtectedRoot, "The Users root folder cannot be deleted.");

            if (IsImmediateChild(candidate, _usersRootDir))
                return (true, PathGuardBlockReason.ProtectedRoot, $"User profile root '{candidate}' cannot be deleted.");
        }

        if (!string.IsNullOrEmpty(_userProfileDir) && string.Equals(candidate, _userProfileDir, StringComparison.OrdinalIgnoreCase))
            return (true, PathGuardBlockReason.ProtectedRoot, "User profile root folder cannot be deleted.");

        if (!string.IsNullOrEmpty(_appDataRootDir) && string.Equals(candidate, _appDataRootDir, StringComparison.OrdinalIgnoreCase))
            return (true, PathGuardBlockReason.ProtectedRoot, "AppData root folder cannot be deleted.");

        if (!string.IsNullOrEmpty(_appDataRoamingDir) && string.Equals(candidate, _appDataRoamingDir, StringComparison.OrdinalIgnoreCase))
            return (true, PathGuardBlockReason.ProtectedRoot, "AppData\\Roaming root folder cannot be deleted.");

        if (!string.IsNullOrEmpty(_appDataLocalDir) && string.Equals(candidate, _appDataLocalDir, StringComparison.OrdinalIgnoreCase))
            return (true, PathGuardBlockReason.ProtectedRoot, "AppData\\Local root folder cannot be deleted.");

        return (false, PathGuardBlockReason.None, string.Empty);
    }

    private bool IsUserExcluded(string candidate, out string matchedRule)
    {
        List<string> snapshot;
        lock (_exclusionsLock)
        {
            if (_userExclusions.Count == 0)
            {
                matchedRule = string.Empty;
                return false;
            }
            snapshot = new List<string>(_userExclusions);
        }

        foreach (string rule in snapshot)
        {
            if (IsSameOrDescendant(candidate, rule))
            {
                matchedRule = rule;
                return true;
            }
        }

        matchedRule = string.Empty;
        return false;
    }

    private static PathGuardResult Fail(PathGuardBlockReason reasonKind, string normalized, string? resolved, string message) =>
        new(false, reasonKind, normalized, resolved, message);

    private static string NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        string cleaned = path.Trim().Replace('/', '\\');
        if (cleaned.Length == 3 && cleaned[1] == ':' && cleaned[2] == '\\')
            return cleaned;

        string trimmed = cleaned.TrimEnd('\\');
        if (trimmed.Length == 2 && trimmed[1] == ':')
            return trimmed + "\\";

        return trimmed;
    }

    private static string NormalizeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
            return string.Empty;

        string cleaned = root.Trim().Replace('/', '\\').TrimEnd('\\');
        return cleaned.Length == 2 && cleaned[1] == ':' ? cleaned + "\\" : cleaned;
    }

    private static bool IsSameOrDescendant(string candidate, string root)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(root))
            return false;

        if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
            return true;

        return IsStrictDescendant(candidate, root);
    }

    private static bool IsStrictDescendant(string candidate, string root)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(root))
            return false;

        string prefix = root.EndsWith('\\') ? root : root + "\\";
        return candidate.Length > prefix.Length &&
               candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsImmediateChild(string candidate, string parent)
    {
        if (!IsStrictDescendant(candidate, parent))
            return false;

        string prefix = parent.EndsWith('\\') ? parent : parent + "\\";
        string remainder = candidate[prefix.Length..];
        return !remainder.Contains('\\');
    }
}

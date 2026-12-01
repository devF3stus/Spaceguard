using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SpaceGuard.Core.Scanning;

public sealed record ProjectInspectionResult(
    string ProjectPath,
    string ProjectName,
    string ProjectKind,
    bool? HasLockfile,
    string? LockfileName,
    string ReinstallHint,
    DateTime LastTouchedUtc,
    IReadOnlyList<string> ArtifactDirectories,
    IReadOnlyList<string> SubdirectoriesToTraverse);

/// <summary>
/// Fast single-directory inspector that identifies software projects by marker files,
/// finds regenerable artifact folders, and prevents traversal inside artifacts or pruned system trees.
/// </summary>
public static class ProjectDetector
{
    private static readonly HashSet<string> ExactMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json",
        ".git",
        "Cargo.toml",
        "pom.xml",
        "build.gradle",
        "build.gradle.kts",
        "requirements.txt",
        "pyproject.toml",
        "go.mod",
        "composer.json"
    };

    private static readonly HashSet<string> JsLockfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json",
        "yarn.lock",
        "pnpm-lock.yaml",
        "bun.lockb",
        "bun.lock"
    };

    private static readonly HashSet<string> OtherLockfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cargo.lock",
        "poetry.lock",
        "Pipfile.lock",
        "uv.lock",
        "composer.lock",
        "go.sum",
        "packages.lock.json"
    };

    private static readonly HashSet<string> ArtifactFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        ".next",
        ".nuxt",
        "dist",
        "build",
        "out",
        ".venv",
        "venv",
        "__pycache__",
        "target",
        "bin",
        "obj",
        ".gradle",
        ".turbo",
        ".parcel-cache"
    };

    private static readonly HashSet<string> PrunedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows",
        "Program Files",
        "Program Files (x86)",
        "ProgramData",
        "$Recycle.Bin",
        "$SysReset",
        "System Volume Information",
        "Recovery",
        "Boot",
        "EFI",
        "PerfLogs",
        "Config.Msi",
        "MSOCache",
        ".git",
        ".hg",
        ".svn"
    };

    public static bool IsArtifactFolderName(string name) =>
        !string.IsNullOrWhiteSpace(name) && ArtifactFolderNames.Contains(name);

    public static bool IsPrunedDirectoryName(string name) =>
        !string.IsNullOrWhiteSpace(name) && PrunedDirectoryNames.Contains(name);

    public static ProjectInspectionResult? InspectDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
            return null;

        IReadOnlyList<FileSystemInfo> entries = SafeFileEnumerator.EnumerateTopLevelSafe(directoryPath);
        if (entries.Count == 0)
            return null;

        bool hasPackageJson = false;
        bool hasCargo = false;
        bool hasPython = false;
        bool hasDotNet = false;
        bool hasJava = false;
        bool hasGo = false;
        bool hasPhp = false;
        bool hasGit = false;

        string? jsLockfile = null;
        string? otherLockfile = null;
        DateTime latestTouchedUtc = DateTime.MinValue;

        var artifacts = new List<string>();
        var traversableSubdirs = new List<string>();

        foreach (FileSystemInfo entry in entries)
        {
            string name = entry.Name;

            if (entry is DirectoryInfo dir)
            {
                if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase))
                {
                    hasGit = true;
                    if (dir.LastWriteTimeUtc > latestTouchedUtc)
                        latestTouchedUtc = dir.LastWriteTimeUtc;
                    continue;
                }

                if (IsArtifactFolderName(name))
                {
                    artifacts.Add(dir.FullName);
                    continue;
                }

                if (!IsPrunedDirectoryName(name))
                {
                    traversableSubdirs.Add(dir.FullName);
                }

                continue;
            }

            if (entry is FileInfo file)
            {
                if (file.LastWriteTimeUtc > latestTouchedUtc)
                    latestTouchedUtc = file.LastWriteTimeUtc;

                if (ExactMarkers.Contains(name))
                {
                    if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase)) hasPackageJson = true;
                    else if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)) hasGit = true;
                    else if (name.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase)) hasCargo = true;
                    else if (name.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase)) hasPython = true;
                    else if (name.Equals("pom.xml", StringComparison.OrdinalIgnoreCase) ||
                             name.StartsWith("build.gradle", StringComparison.OrdinalIgnoreCase)) hasJava = true;
                    else if (name.Equals("go.mod", StringComparison.OrdinalIgnoreCase)) hasGo = true;
                    else if (name.Equals("composer.json", StringComparison.OrdinalIgnoreCase)) hasPhp = true;
                }
                else
                {
                    string ext = file.Extension;
                    if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
                    {
                        hasDotNet = true;
                    }
                }

                if (jsLockfile == null && JsLockfiles.Contains(name))
                    jsLockfile = name;
                else if (otherLockfile == null && OtherLockfiles.Contains(name))
                    otherLockfile = name;
            }
        }

        bool isProject = hasPackageJson || hasCargo || hasPython || hasDotNet || hasJava || hasGo || hasPhp || hasGit;

        string projectKind = hasPackageJson ? "Node.js"
            : hasDotNet ? ".NET"
            : hasCargo ? "Rust"
            : hasPython ? "Python"
            : hasJava ? "Java / Gradle"
            : hasGo ? "Go"
            : hasPhp ? "PHP"
            : hasGit ? "Git"
            : string.Empty;

        string reinstallHint = hasPackageJson ? "Reinstall with npm install / equivalent."
            : hasDotNet ? "Rebuild with dotnet restore && dotnet build."
            : hasCargo ? "Rebuild with cargo build."
            : hasPython ? "Recreate venv and install with pip install -r requirements.txt."
            : hasJava ? "Rebuild with gradle build / mvn compile."
            : hasGo ? "Rebuild with go build."
            : hasPhp ? "Reinstall with composer install."
            : "Rebuild or reinstall dependencies in this project.";

        string? foundLockfile = jsLockfile ?? otherLockfile;
        bool? hasLockfile = null;
        if (hasPackageJson || hasCargo || hasPhp)
            hasLockfile = foundLockfile != null;
        else if (foundLockfile != null)
            hasLockfile = true;

        if (latestTouchedUtc == DateTime.MinValue)
        {
            try { latestTouchedUtc = Directory.GetLastWriteTimeUtc(directoryPath); }
            catch { latestTouchedUtc = DateTime.UtcNow; }
        }

        string projectName = Path.GetFileName(directoryPath.TrimEnd('\\'));
        if (string.IsNullOrWhiteSpace(projectName))
            projectName = directoryPath;

        return new ProjectInspectionResult(
            ProjectPath: directoryPath,
            ProjectName: isProject ? projectName : string.Empty,
            ProjectKind: projectKind,
            HasLockfile: hasLockfile,
            LockfileName: foundLockfile,
            ReinstallHint: reinstallHint,
            LastTouchedUtc: latestTouchedUtc,
            ArtifactDirectories: artifacts,
            SubdirectoriesToTraverse: traversableSubdirs);
    }
}

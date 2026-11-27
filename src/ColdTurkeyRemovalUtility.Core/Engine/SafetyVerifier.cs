using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ColdTurkeyRemovalUtility.Core.Abstractions;
using ColdTurkeyRemovalUtility.Core.Common;
using ColdTurkeyRemovalUtility.Core.Models;

namespace ColdTurkeyRemovalUtility.Core.Engine;

public class SafetyVerifier : ISafetyVerifier
{
    private readonly ILoggerService _logger;

    public SafetyVerifier(ILoggerService logger)
    {
        _logger = logger;
    }

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        string cleaned = path.Trim().Trim('\"', '\'');
        try
        {
            return Path.GetFullPath(cleaned).TrimEnd('\\');
        }
        catch
        {
            return cleaned.Replace('/', '\\').TrimEnd('\\');
        }
    }

    public static bool IsPathInDirectory(string filePath, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(directoryPath))
            return false;

        string normFile = NormalizePath(filePath);
        string normDir = NormalizePath(directoryPath);

        return normFile.StartsWith(normDir + "\\", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normFile, normDir, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUnderProtectedSystemDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string normPath = NormalizePath(path);

        string winDir = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        string sysDir = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.System));

        if (!string.IsNullOrEmpty(winDir) && (normPath.StartsWith(winDir + "\\", StringComparison.OrdinalIgnoreCase) || string.Equals(normPath, winDir, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (!string.IsNullOrEmpty(sysDir) && (normPath.StartsWith(sysDir + "\\", StringComparison.OrdinalIgnoreCase) || string.Equals(normPath, sysDir, StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    public VerifiedComponent VerifyInstallationDirectory(string path, ISystemOperations ops)
    {
        var component = new VerifiedComponent
        {
            Id = path,
            Name = "Cold Turkey Installation Directory",
            Type = ComponentType.InstallationDirectory,
            Path = path,
            Confidence = ConfidenceLevel.Low
        };

        if (string.IsNullOrWhiteSpace(path) || !ops.DirectoryExists(path))
        {
            component.ErrorMessage = "Directory does not exist";
            return component;
        }

        // Safety check: Never delete a system directory
        if (IsUnderProtectedSystemDirectory(path))
        {
            component.ErrorMessage = "Path is within protected Windows system directory";
            return component;
        }

        var files = ops.GetDirectoryFiles(path);
        var fileNames = files.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        int matchedSignatures = 0;
        foreach (var known in Constants.KnownBinaryNames)
        {
            if (fileNames.Contains(known))
            {
                matchedSignatures++;
                component.Evidence.Add($"Found verified Cold Turkey binary: '{known}'");
            }
        }

        // Require at least 2 known signatures to be HIGH confidence
        if (matchedSignatures >= 2)
        {
            component.Confidence = ConfidenceLevel.High;
            component.Details = $"{matchedSignatures} known Cold Turkey components verified in directory";
        }
        else if (matchedSignatures == 1)
        {
            component.Confidence = ConfidenceLevel.Medium;
            component.Details = $"Only 1 known Cold Turkey binary found ({matchedSignatures}/2 needed for high confidence)";
        }
        else
        {
            component.Details = "No known Cold Turkey executable signatures found in directory";
        }

        return component;
    }

    public VerifiedComponent VerifyProgramDataDirectory(string path, ISystemOperations ops)
    {
        var component = new VerifiedComponent
        {
            Id = path,
            Name = "Cold Turkey ProgramData Directory",
            Type = ComponentType.ProgramDataDirectory,
            Path = path,
            Confidence = ConfidenceLevel.Low
        };

        if (string.IsNullOrWhiteSpace(path) || !ops.DirectoryExists(path))
        {
            component.ErrorMessage = "Directory does not exist";
            return component;
        }

        if (IsUnderProtectedSystemDirectory(path))
        {
            component.ErrorMessage = "Path is within protected Windows system directory";
            return component;
        }

        var files = ops.GetDirectoryFiles(path);
        var fileNames = files.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Expected files in ProgramData: data-app.db, data-browser.db, data-helper.db, data-service.db, locked
        string[] expected = new[] { "data-app.db", "data-browser.db", "data-helper.db", "data-service.db", "locked" };
        int matched = 0;
        foreach (var exp in expected)
        {
            if (fileNames.Contains(exp))
            {
                matched++;
                component.Evidence.Add($"Found Cold Turkey database/lock file: '{exp}'");
            }
        }

        if (matched >= 2 || (path.EndsWith(@"Cold Turkey", StringComparison.OrdinalIgnoreCase) && matched >= 1))
        {
            component.Confidence = ConfidenceLevel.High;
            component.Details = $"Found {matched} Cold Turkey database/lock files";
        }
        else
        {
            component.Details = "Insufficient signature database files in ProgramData directory";
        }

        return component;
    }

    public VerifiedComponent VerifyProcess(ProcessInfo proc, IReadOnlyList<string> verifiedInstallDirs)
    {
        var component = new VerifiedComponent
        {
            Id = proc.Pid.ToString(),
            Name = proc.Name,
            Type = ComponentType.Process,
            Path = proc.ExecutablePath,
            Confidence = ConfidenceLevel.Low,
            Details = $"PID: {proc.Pid}, ParentPID: {proc.ParentPid}, CommandLine: {proc.CommandLine}"
        };

        // SAFETY: Reject any process whose executable path is in Windows System32
        if (IsUnderProtectedSystemDirectory(proc.ExecutablePath))
        {
            component.ErrorMessage = "Process executable resides in protected Windows directory";
            return component;
        }

        // 1. Primary rule: Path points into a verified Cold Turkey installation directory
        bool pathVerified = verifiedInstallDirs.Any(dir => IsPathInDirectory(proc.ExecutablePath, dir));
        if (pathVerified && !string.IsNullOrEmpty(proc.ExecutablePath))
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Executable path '{proc.ExecutablePath}' is inside verified Cold Turkey installation directory");
            return component;
        }

        // 2. Check if process name and file name match known Cold Turkey binaries
        string fileName = Path.GetFileName(proc.ExecutablePath);
        bool isKnownBinary = Constants.KnownBinaryNames.Contains(fileName, StringComparer.OrdinalIgnoreCase);
        bool isKnownName = Constants.KnownProcessNames.Contains(proc.Name, StringComparer.OrdinalIgnoreCase);

        if (isKnownBinary && !string.IsNullOrEmpty(proc.ExecutablePath))
        {
            // If path contains "Cold Turkey", high confidence
            if (proc.ExecutablePath.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase))
            {
                component.Confidence = ConfidenceLevel.High;
                component.Evidence.Add($"Known binary '{fileName}' in path containing 'Cold Turkey'");
                return component;
            }

            component.Confidence = ConfidenceLevel.Medium;
            component.Evidence.Add($"Matches binary signature '{fileName}' but path is not in primary install directory");
            return component;
        }

        // If process name matches but has no path (e.g., Session 0 service process before elevation):
        if (isKnownName && string.IsNullOrEmpty(proc.ExecutablePath))
        {
            if (proc.Name.Equals("ServiceHub.Power", StringComparison.OrdinalIgnoreCase) ||
                proc.Name.Equals("ServiceHub.Helper", StringComparison.OrdinalIgnoreCase))
            {
                component.Confidence = ConfidenceLevel.High;
                component.Evidence.Add($"Unique signature process name '{proc.Name}' associated with Cold Turkey service/helper");
                return component;
            }
        }

        component.ErrorMessage = "Ownership could not be verified (Process path does not match Cold Turkey)";
        return component;
    }

    public VerifiedComponent VerifyService(ServiceInfo service, IReadOnlyList<string> verifiedInstallDirs)
    {
        var component = new VerifiedComponent
        {
            Id = service.ServiceName,
            Name = service.DisplayName,
            Type = ComponentType.Service,
            Path = service.BinaryPath,
            Confidence = ConfidenceLevel.Low,
            Details = $"Name: {service.ServiceName}, State: {service.CurrentState}, Startup: {service.StartupType}, Account: {service.ServiceAccount}"
        };

        // SAFETY: Critical check for Windows built-in services like "Power" (svchost.exe)
        // Extract raw executable path from binary path (which may have quotes or arguments)
        string binaryExe = ExtractExecutableFromCommandLine(service.BinaryPath);

        if (IsUnderProtectedSystemDirectory(binaryExe) ||
            binaryExe.Contains("svchost.exe", StringComparison.OrdinalIgnoreCase))
        {
            component.ErrorMessage = $"Service binary points to protected Windows system binary: '{binaryExe}'";
            component.Confidence = ConfidenceLevel.Low;
            return component;
        }

        // Primary rule: Binary path points directly into a verified Cold Turkey installation directory
        bool pathInInstallDir = verifiedInstallDirs.Any(dir => IsPathInDirectory(binaryExe, dir));
        string exeName = Path.GetFileName(binaryExe);

        if (pathInInstallDir)
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Service binary path '{binaryExe}' is inside verified Cold Turkey directory");
            component.Evidence.Add($"Binary name: '{exeName}'");
            return component;
        }

        // Secondary check: Known binary name in path containing Cold Turkey
        if (Constants.KnownBinaryNames.Contains(exeName, StringComparer.OrdinalIgnoreCase) &&
            binaryExe.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase))
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Service binary '{exeName}' is located in a Cold Turkey folder");
            return component;
        }

        component.ErrorMessage = "Service executable path does not point to a verified Cold Turkey installation";
        return component;
    }

    public VerifiedComponent VerifyScheduledTask(TaskInfo task, IReadOnlyList<string> verifiedInstallDirs)
    {
        var component = new VerifiedComponent
        {
            Id = task.TaskPath,
            Name = task.TaskName,
            Type = ComponentType.ScheduledTask,
            Path = task.ActionExecute,
            Confidence = ConfidenceLevel.Low,
            Details = $"Path: {task.TaskPath}, Action: {task.ActionExecute} {task.ActionArguments}, State: {task.CurrentState}"
        };

        string execPath = ExtractExecutableFromCommandLine(task.ActionExecute);

        // SAFETY: If action is in Windows System32, reject!
        if (IsUnderProtectedSystemDirectory(execPath))
        {
            component.ErrorMessage = $"Task action is in protected Windows directory: '{execPath}'";
            return component;
        }

        // Primary rule: Action points directly to Cold Turkey directory or files
        bool actionInInstallDir = verifiedInstallDirs.Any(dir => IsPathInDirectory(execPath, dir));
        string exeName = Path.GetFileName(execPath);

        if (actionInInstallDir)
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Task action '{execPath}' resides inside verified Cold Turkey installation directory");
            return component;
        }

        if (Constants.KnownBinaryNames.Contains(exeName, StringComparer.OrdinalIgnoreCase) &&
            (execPath.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase) || task.ActionArguments.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase)))
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Task runs verified Cold Turkey executable '{exeName}'");
            return component;
        }

        component.ErrorMessage = "Task action does not target a verified Cold Turkey component";
        return component;
    }

    public VerifiedComponent VerifyRunEntry(RegistryRunEntry runEntry, IReadOnlyList<string> verifiedInstallDirs)
    {
        var component = new VerifiedComponent
        {
            Id = runEntry.ValueName,
            Name = runEntry.ValueName,
            Type = ComponentType.PersistenceRegistry,
            Path = runEntry.ValueData,
            Confidence = ConfidenceLevel.Low,
            Details = $"Location: {runEntry.RegistryPath}, Data: {runEntry.ValueData}"
        };

        string exePath = ExtractExecutableFromCommandLine(runEntry.ValueData);

        if (IsUnderProtectedSystemDirectory(exePath))
        {
            component.ErrorMessage = "Run entry targets protected Windows directory";
            return component;
        }

        bool pathInInstallDir = verifiedInstallDirs.Any(dir => IsPathInDirectory(exePath, dir));
        if (pathInInstallDir)
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Run entry targets executable in verified Cold Turkey directory: '{exePath}'");
            return component;
        }

        if (runEntry.ValueName.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase) &&
            runEntry.ValueData.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase))
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add("Run entry name and value both explicitly identify Cold Turkey");
            return component;
        }

        component.ErrorMessage = "Run entry does not point to Cold Turkey";
        return component;
    }

    public VerifiedComponent VerifyNativeHost(NativeHostEntry host, IReadOnlyList<string> verifiedInstallDirs)
    {
        var component = new VerifiedComponent
        {
            Id = host.RegistryKeyPath,
            Name = $"{host.Browser} Native Host ({host.HostName})",
            Type = ComponentType.BrowserNativeHost,
            Path = host.ManifestPath,
            Confidence = ConfidenceLevel.Low,
            Details = $"Browser: {host.Browser}, Manifest: {host.ManifestPath}, Binary: {host.BinaryPathFromManifest}"
        };

        // If host name is specifically com.coldturkey.coldturkey
        if (host.HostName.Equals(Constants.NativeMessagingHostName, StringComparison.OrdinalIgnoreCase))
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Native host name matches standard identifier '{Constants.NativeMessagingHostName}'");

            if (verifiedInstallDirs.Any(dir => IsPathInDirectory(host.BinaryPathFromManifest, dir)) ||
                host.BinaryPathFromManifest.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase))
            {
                component.Evidence.Add($"Host manifest references verified binary: '{host.BinaryPathFromManifest}'");
            }
            return component;
        }

        // If manifest points to Cold Turkey directory
        if (verifiedInstallDirs.Any(dir => IsPathInDirectory(host.BinaryPathFromManifest, dir)))
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Host binary points into verified Cold Turkey installation: '{host.BinaryPathFromManifest}'");
            return component;
        }

        component.ErrorMessage = "Native host cannot be attributed to Cold Turkey";
        return component;
    }

    public VerifiedComponent VerifyBrowserExtension(ExtensionInfo ext)
    {
        var component = new VerifiedComponent
        {
            Id = ext.ExtensionId,
            Name = $"{ext.Browser} Extension ({ext.ExtensionId})",
            Type = ComponentType.BrowserExtension,
            Path = ext.ExtensionDirectory,
            Confidence = ConfidenceLevel.Low,
            Details = $"Browser: {ext.Browser}, Profile: {ext.ProfilePath}, ExtensionDir: {ext.ExtensionDirectory}"
        };

        var knownIds = ext.Browser == "Chrome"
            ? Constants.KnownExtensionIdsChrome
            : (ext.Browser == "Edge" ? Constants.KnownExtensionIdsEdge : Constants.KnownExtensionIdsFirefox);

        bool matchesKnownId = knownIds.Contains(ext.ExtensionId, StringComparer.OrdinalIgnoreCase);
        bool hasCtContent = ext.ContentScripts.Any(s => s.StartsWith("ct", StringComparison.OrdinalIgnoreCase));

        if (matchesKnownId)
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Extension ID matches known official Cold Turkey extension ID: '{ext.ExtensionId}'");
            if (hasCtContent)
            {
                component.Evidence.Add("Verified presence of Cold Turkey content scripts (ctBackground.js, ctContent.js)");
            }
            return component;
        }

        if (hasCtContent && ext.ExtensionDirectory.Contains("coldturkey", StringComparison.OrdinalIgnoreCase))
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add("Found verified Cold Turkey internal script files in extension");
            return component;
        }

        component.ErrorMessage = "Extension ownership could not be verified";
        return component;
    }

    public VerifiedComponent VerifyStartMenuShortcut(string shortcutPath, IReadOnlyList<string> verifiedInstallDirs)
    {
        var component = new VerifiedComponent
        {
            Id = shortcutPath,
            Name = Path.GetFileName(shortcutPath),
            Type = ComponentType.StartMenuShortcut,
            Path = shortcutPath,
            Confidence = ConfidenceLevel.Low,
            Details = $"Shortcut: {shortcutPath}"
        };

        string fileName = Path.GetFileName(shortcutPath);
        if (fileName.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase))
        {
            component.Confidence = ConfidenceLevel.High;
            component.Evidence.Add($"Shortcut filename explicitly matches '{fileName}'");
            return component;
        }

        component.ErrorMessage = "Shortcut does not match Cold Turkey";
        return component;
    }

    public static string ExtractExecutableFromCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return string.Empty;

        string trimmed = commandLine.Trim();
        if (trimmed.StartsWith("\""))
        {
            int closeQuote = trimmed.IndexOf('\"', 1);
            if (closeQuote > 0)
            {
                return trimmed.Substring(1, closeQuote - 1);
            }
        }

        // If not quoted, take up to first space or the entire string if file exists
        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0)
        {
            // Reconstruct if space in path (longest-first so directory prefixes win)
            for (int i = parts.Length; i >= 1; i--)
            {
                string candidate = string.Join(" ", parts.Take(i));
                if (File.Exists(candidate) || Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            // Nothing on disk matched: the target may already be deleted (orphaned
            // service/task). Recover the longest token sequence ending in a known
            // executable extension so unquoted paths with spaces still resolve.
            for (int i = parts.Length; i >= 1; i--)
            {
                string candidate = string.Join(" ", parts.Take(i));
                if (HasExecutableExtension(candidate))
                {
                    return candidate;
                }
            }

            return parts[0];
        }

        return trimmed;
    }

    private static readonly string[] ExecutableExtensions =
    {
        ".exe", ".com", ".bat", ".cmd"
    };

    private static bool HasExecutableExtension(string candidate)
    {
        foreach (var ext in ExecutableExtensions)
        {
            if (candidate.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}

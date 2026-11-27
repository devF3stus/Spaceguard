using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ColdTurkeyRemovalUtility.Core.Abstractions;
using ColdTurkeyRemovalUtility.Core.Common;
using ColdTurkeyRemovalUtility.Core.Models;
using Microsoft.Win32;

namespace ColdTurkeyRemovalUtility.Core.Engine;

public class DetectionEngine : IDetectionEngine
{
    private readonly ISystemOperations _systemOperations;
    private readonly ISafetyVerifier _safetyVerifier;
    private readonly ILoggerService _logger;

    public DetectionEngine(ISystemOperations systemOperations, ISafetyVerifier safetyVerifier, ILoggerService logger)
    {
        _systemOperations = systemOperations;
        _safetyVerifier = safetyVerifier;
        _logger = logger;
    }

    public async Task<DetectionResult> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            _logger.LogInfo("=== Beginning Cold Turkey System Scan ===");
            var result = new DetectionResult();

            // 1. Detect and verify installation directories
            progress?.Report("Scanning installation directories...");
            var candidateDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var common in Constants.CommonInstallationDirectories)
            {
                string norm = SafetyVerifier.NormalizePath(common);
                if (_systemOperations.DirectoryExists(norm))
                {
                    candidateDirs.Add(norm);
                }
            }

            // Also inspect Windows Uninstall keys in Registry
            try
            {
                InspectUninstallKeys(candidateDirs);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Error querying Uninstall registry keys: {ex.Message}");
            }

            var verifiedInstallDirs = new List<string>();
            foreach (var dir in candidateDirs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dirComp = _safetyVerifier.VerifyInstallationDirectory(dir, _systemOperations);
                if (dirComp.Confidence == ConfidenceLevel.High)
                {
                    result.Components.Add(dirComp);
                    verifiedInstallDirs.Add(dir);
                    result.InstallationDirectories.Add(dir);
                    if (result.PrimaryInstallationDirectory == null)
                    {
                        result.PrimaryInstallationDirectory = dir;
                    }
                    _logger.LogInfo($"Verified Cold Turkey installation directory: '{dir}' ({dirComp.Details})");
                }
                else if (dirComp.Confidence == ConfidenceLevel.Medium)
                {
                    result.Components.Add(dirComp);
                }
            }

            // Check ProgramData
            foreach (var pData in Constants.CommonDataDirectories)
            {
                if (_systemOperations.DirectoryExists(pData))
                {
                    var pComp = _safetyVerifier.VerifyProgramDataDirectory(pData, _systemOperations);
                    result.Components.Add(pComp);
                    if (pComp.Confidence == ConfidenceLevel.High)
                    {
                        _logger.LogInfo($"Verified Cold Turkey ProgramData directory: '{pData}'");
                    }
                }
            }

            // 2. Scan Running Processes
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Scanning running processes...");
            var processes = _systemOperations.GetRunningProcesses();
            foreach (var proc in processes)
            {
                string procBaseName = proc.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? proc.Name.Substring(0, proc.Name.Length - 4)
                    : proc.Name;

                // Only evaluate candidate processes
                bool isCandidate =
                    (!string.IsNullOrEmpty(proc.ExecutablePath) && verifiedInstallDirs.Any(d => SafetyVerifier.IsPathInDirectory(proc.ExecutablePath, d))) ||
                    Constants.KnownProcessNames.Contains(procBaseName, StringComparer.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(proc.ExecutablePath) && proc.ExecutablePath.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase)) ||
                    proc.CommandLine.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase);

                if (isCandidate)
                {
                    var procComp = _safetyVerifier.VerifyProcess(proc, verifiedInstallDirs);
                    if (procComp.Confidence == ConfidenceLevel.High || procComp.Confidence == ConfidenceLevel.Medium)
                    {
                        result.Components.Add(procComp);
                        _logger.LogInfo($"Detected process: PID {proc.Pid} ({proc.Name}) - Confidence: {procComp.Confidence}");
                    }
                }
            }

            // 3. Scan Windows Services
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Scanning Windows services...");
            var services = _systemOperations.GetServices();
            foreach (var svc in services)
            {
                // Candidate check:
                // Notice: do NOT skip services named Power if their binary might point to Cold Turkey,
                // but let SafetyVerifier check them. However, only test services that could reasonably be Cold Turkey
                bool isCandidate =
                    (!string.IsNullOrEmpty(svc.BinaryPath) && verifiedInstallDirs.Any(d => SafetyVerifier.IsPathInDirectory(svc.BinaryPath, d))) ||
                    (!string.IsNullOrEmpty(svc.BinaryPath) && svc.BinaryPath.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(svc.BinaryPath) && svc.BinaryPath.Contains("ServiceHub", StringComparison.OrdinalIgnoreCase)) ||
                    svc.ServiceName.StartsWith("Power_", StringComparison.OrdinalIgnoreCase) ||
                    svc.ServiceName.Contains("ColdTurkey", StringComparison.OrdinalIgnoreCase);

                if (isCandidate)
                {
                    var svcComp = _safetyVerifier.VerifyService(svc, verifiedInstallDirs);
                    if (svcComp.Confidence == ConfidenceLevel.High)
                    {
                        result.Components.Add(svcComp);
                        _logger.LogInfo($"Detected Cold Turkey service: '{svc.ServiceName}' ('{svc.DisplayName}') - Path: {svc.BinaryPath}");
                    }
                    else if (svcComp.Confidence == ConfidenceLevel.Medium)
                    {
                        result.Components.Add(svcComp);
                        _logger.LogWarning($"Candidate service '{svc.ServiceName}' has medium confidence: {svcComp.Details}");
                    }
                }
            }

            // 4. Scan Scheduled Tasks
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Scanning scheduled tasks...");
            var tasks = _systemOperations.GetScheduledTasks();
            foreach (var task in tasks)
            {
                bool isCandidate =
                    (!string.IsNullOrEmpty(task.ActionExecute) && verifiedInstallDirs.Any(d => SafetyVerifier.IsPathInDirectory(task.ActionExecute, d))) ||
                    (!string.IsNullOrEmpty(task.ActionExecute) && task.ActionExecute.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(task.ActionExecute) && task.ActionExecute.Contains("CTServiceInstaller", StringComparison.OrdinalIgnoreCase)) ||
                    task.TaskName.StartsWith("Power_", StringComparison.OrdinalIgnoreCase) ||
                    task.TaskName.Contains("ColdTurkey", StringComparison.OrdinalIgnoreCase);

                if (isCandidate)
                {
                    var taskComp = _safetyVerifier.VerifyScheduledTask(task, verifiedInstallDirs);
                    if (taskComp.Confidence == ConfidenceLevel.High)
                    {
                        result.Components.Add(taskComp);
                        _logger.LogInfo($"Detected Cold Turkey scheduled task: '{task.TaskPath}' (Action: {task.ActionExecute})");
                    }
                }
            }

            // 5. Scan Persistence & Startup
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Scanning startup & persistence entries...");
            var runEntries = _systemOperations.GetRunRegistryEntries();
            foreach (var run in runEntries)
            {
                bool isCandidate =
                    run.ValueName.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase) ||
                    run.ValueData.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase) ||
                    verifiedInstallDirs.Any(d => SafetyVerifier.IsPathInDirectory(run.ValueData, d));

                if (isCandidate)
                {
                    var runComp = _safetyVerifier.VerifyRunEntry(run, verifiedInstallDirs);
                    if (runComp.Confidence == ConfidenceLevel.High)
                    {
                        result.Components.Add(runComp);
                        _logger.LogInfo($"Detected Run key: {run.ValueName} -> {run.ValueData}");
                    }
                }
            }

            var shortcuts = _systemOperations.GetStartMenuShortcuts();
            foreach (var sc in shortcuts)
            {
                var scComp = _safetyVerifier.VerifyStartMenuShortcut(sc, verifiedInstallDirs);
                if (scComp.Confidence == ConfidenceLevel.High)
                {
                    result.Components.Add(scComp);
                    _logger.LogInfo($"Detected Start Menu shortcut: {sc}");
                }
            }

            // 6. Scan Browser Integration
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Scanning browser integrations...");
            var nativeHosts = _systemOperations.GetNativeMessagingHosts();
            foreach (var host in nativeHosts)
            {
                if (host.HostName.Equals(Constants.NativeMessagingHostName, StringComparison.OrdinalIgnoreCase) ||
                    host.ManifestPath.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase) ||
                    host.BinaryPathFromManifest.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase))
                {
                    var hostComp = _safetyVerifier.VerifyNativeHost(host, verifiedInstallDirs);
                    if (hostComp.Confidence == ConfidenceLevel.High)
                    {
                        result.Components.Add(hostComp);
                        _logger.LogInfo($"Detected browser native host: {host.Browser} ({host.HostName})");
                    }
                }
            }

            var extensions = _systemOperations.GetBrowserExtensions();
            foreach (var ext in extensions)
            {
                var extComp = _safetyVerifier.VerifyBrowserExtension(ext);
                if (extComp.Confidence == ConfidenceLevel.High)
                {
                    result.Components.Add(extComp);
                    _logger.LogInfo($"Detected browser extension: {ext.Browser} ({ext.ExtensionId})");
                }
            }

            _logger.LogInfo($"=== Scan Complete: Found {result.TotalEligibleItems} verified Cold Turkey components (Processes: {result.ProcessCount}, Services: {result.ServiceCount}, Tasks: {result.TaskCount}, Browser: {result.BrowserComponentCount}, Directories: {result.DirectoryCount}) ===");
            progress?.Report("Scan complete.");
            return result;
        }, cancellationToken);
    }

    private void InspectUninstallKeys(HashSet<string> candidateDirs)
    {
        string[] uninstallKeys = new[]
        {
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall",
            @"Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        foreach (var subKeyPath in uninstallKeys)
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default);
            using var key = hklm.OpenSubKey(subKeyPath);
            if (key == null) continue;

            foreach (var subName in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(subName);
                    if (sub == null) continue;

                    string dispName = sub.GetValue("DisplayName")?.ToString() ?? string.Empty;
                    if (dispName.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase))
                    {
                        string installLoc = sub.GetValue("InstallLocation")?.ToString() ?? string.Empty;
                        if (!string.IsNullOrEmpty(installLoc) && Directory.Exists(installLoc))
                        {
                            candidateDirs.Add(installLoc);
                        }

                        string uninstStr = sub.GetValue("UninstallString")?.ToString() ?? string.Empty;
                        string uninstExe = SafetyVerifier.ExtractExecutableFromCommandLine(uninstStr);
                        if (!string.IsNullOrEmpty(uninstExe))
                        {
                            string? dir = Path.GetDirectoryName(uninstExe);
                            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                            {
                                candidateDirs.Add(dir);
                            }
                        }
                    }
                }
                catch { }
            }
        }
    }
}

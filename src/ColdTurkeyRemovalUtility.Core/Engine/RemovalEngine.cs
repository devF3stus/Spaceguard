using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ColdTurkeyRemovalUtility.Core.Abstractions;
using ColdTurkeyRemovalUtility.Core.Models;

namespace ColdTurkeyRemovalUtility.Core.Engine;

public class RemovalEngine : IRemovalEngine
{
    private readonly ISystemOperations _systemOperations;
    private readonly ILoggerService _logger;

    public RemovalEngine(ISystemOperations systemOperations, ILoggerService logger)
    {
        _systemOperations = systemOperations;
        _logger = logger;
    }

    public RemovalPlan CreatePlan(DetectionResult detectionResult)
    {
        var plan = new RemovalPlan();

        foreach (var comp in detectionResult.Components)
        {
            if (!comp.IsEligibleForRemoval)
            {
                comp.Status = ComponentStatus.Skipped;
                comp.ErrorMessage = "Ownership could not be verified with HIGH confidence";
                plan.SkippedComponents.Add(comp);
                continue;
            }

            comp.Status = ComponentStatus.Queued;

            switch (comp.Type)
            {
                case ComponentType.ScheduledTask:
                    plan.TasksToDisable.Add(comp);
                    plan.TasksToRemove.Add(comp);
                    break;

                case ComponentType.Service:
                    plan.ServicesToDisable.Add(comp);
                    plan.ServicesToStop.Add(comp);
                    plan.ServicesToRemove.Add(comp);
                    break;

                case ComponentType.Process:
                    plan.ProcessesToStop.Add(comp);
                    break;

                case ComponentType.BrowserNativeHost:
                case ComponentType.BrowserExtension:
                    plan.BrowserComponentsToRemove.Add(comp);
                    break;

                case ComponentType.PersistenceRegistry:
                case ComponentType.StartMenuShortcut:
                    plan.PersistenceToRemove.Add(comp);
                    break;

                case ComponentType.InstallationDirectory:
                case ComponentType.ProgramDataDirectory:
                    plan.DirectoriesToRemove.Add(comp);
                    break;
            }
        }

        return plan;
    }

    public async Task<bool> ExecutePlanAsync(
        RemovalPlan plan,
        bool isDryRun,
        IProgress<RemovalProgressEventArgs>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            _logger.LogInfo($"=== Starting Removal Execution (DryRun={isDryRun}) ===");
            int totalSteps = plan.TotalSteps + 2; // + rescan and complete
            int currentStep = 0;

            void ReportStep(ExecutionPhase phase, string phaseDesc, string itemDesc, bool success = true, string? logMsg = null)
            {
                currentStep++;
                progress?.Report(new RemovalProgressEventArgs
                {
                    Phase = phase,
                    PhaseDescription = phaseDesc,
                    CurrentItemDescription = itemDesc,
                    CompletedSteps = currentStep,
                    TotalSteps = totalSteps,
                    IsSuccess = success,
                    LogMessage = logMsg
                });
            }

            if (isDryRun)
            {
                _logger.LogInfo("[DRY RUN] Simulating removal plan execution...");

                foreach (var task in plan.TasksToDisable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogInfo($"[DRY RUN] Would disable scheduled task: {task.Path}");
                    ReportStep(ExecutionPhase.DisableScheduledTasks, "Disabling scheduled tasks", $"[Dry Run] {task.Name}");
                }

                foreach (var svc in plan.ServicesToDisable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogInfo($"[DRY RUN] Would disable service: {svc.Id}");
                    ReportStep(ExecutionPhase.DisableServices, "Disabling services", $"[Dry Run] {svc.Name}");
                }

                foreach (var proc in plan.ProcessesToStop)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogInfo($"[DRY RUN] Would terminate process: PID {proc.Id} ({proc.Name})");
                    ReportStep(ExecutionPhase.StopProcessesAndServices, "Stopping processes", $"[Dry Run] {proc.Name}");
                }

                foreach (var svc in plan.ServicesToStop)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogInfo($"[DRY RUN] Would stop service: {svc.Id}");
                    ReportStep(ExecutionPhase.StopProcessesAndServices, "Stopping services", $"[Dry Run] {svc.Name}");
                }

                foreach (var task in plan.TasksToRemove)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogInfo($"[DRY RUN] Would remove scheduled task: {task.Path}");
                    ReportStep(ExecutionPhase.RemoveScheduledTasks, "Removing scheduled tasks", $"[Dry Run] {task.Name}");
                }

                foreach (var svc in plan.ServicesToRemove)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogInfo($"[DRY RUN] Would remove service registration: {svc.Id}");
                    ReportStep(ExecutionPhase.RemoveServices, "Removing services", $"[Dry Run] {svc.Name}");
                }

                foreach (var b in plan.BrowserComponentsToRemove)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogInfo($"[DRY RUN] Would remove browser component: {b.Name}");
                    ReportStep(ExecutionPhase.RemovePersistenceAndBrowser, "Removing browser components", $"[Dry Run] {b.Name}");
                }

                foreach (var p in plan.PersistenceToRemove)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogInfo($"[DRY RUN] Would remove persistence entry: {p.Name}");
                    ReportStep(ExecutionPhase.RemovePersistenceAndBrowser, "Removing persistence entries", $"[Dry Run] {p.Name}");
                }

                foreach (var dir in plan.DirectoriesToRemove)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _logger.LogInfo($"[DRY RUN] Would remove directory: {dir.Path}");
                    ReportStep(ExecutionPhase.RemoveFilesAndDirectories, "Removing files", $"[Dry Run] {dir.Path}");
                }

                ReportStep(ExecutionPhase.FinalVerification, "Dry run completed", "No system modifications were made.");
                _logger.LogInfo("[DRY RUN] Dry run simulation finished successfully.");
                return true;
            }

            // LIVE EXECUTION

            // 1. Disable Scheduled Tasks first
            foreach (var task in plan.TasksToDisable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                task.Status = ComponentStatus.Disabling;
                _logger.LogInfo($"Disabling scheduled task '{task.Path}'...");
                bool ok = _systemOperations.DisableScheduledTask(task.Path, task.Name);
                task.Status = ok ? ComponentStatus.Disabled : ComponentStatus.Failed;
                ReportStep(ExecutionPhase.DisableScheduledTasks, "Disabling scheduled tasks", task.Name, ok, ok ? $"Disabled task {task.Name}" : $"Failed to disable {task.Name}");
            }

            // 2. Disable Services
            foreach (var svc in plan.ServicesToDisable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                svc.Status = ComponentStatus.Disabling;
                _logger.LogInfo($"Disabling startup for service '{svc.Id}'...");
                bool ok = _systemOperations.DisableService(svc.Id);
                svc.Status = ok ? ComponentStatus.Disabled : ComponentStatus.Failed;
                ReportStep(ExecutionPhase.DisableServices, "Disabling services", svc.Name, ok, ok ? $"Disabled service {svc.Name}" : $"Failed to disable {svc.Name}");
            }

            // 3. Stop Processes
            foreach (var proc in plan.ProcessesToStop)
            {
                cancellationToken.ThrowIfCancellationRequested();
                proc.Status = ComponentStatus.Stopping;
                if (int.TryParse(proc.Id, out int pid))
                {
                    _logger.LogInfo($"Stopping process '{proc.Name}' (PID {pid})...");
                    bool ok = _systemOperations.TerminateProcess(pid);
                    proc.Status = ok ? ComponentStatus.Stopped : ComponentStatus.Failed;
                    ReportStep(ExecutionPhase.StopProcessesAndServices, "Stopping processes", proc.Name, ok);
                }
            }

            // 4. Stop Services
            foreach (var svc in plan.ServicesToStop)
            {
                cancellationToken.ThrowIfCancellationRequested();
                svc.Status = ComponentStatus.Stopping;
                _logger.LogInfo($"Stopping service '{svc.Id}'...");
                bool ok = _systemOperations.StopService(svc.Id);
                svc.Status = ok ? ComponentStatus.Stopped : ComponentStatus.Failed;
                ReportStep(ExecutionPhase.StopProcessesAndServices, "Stopping services", svc.Name, ok);
            }

            // Short pause to ensure locks release
            Thread.Sleep(500);

            // 5. Remove Scheduled Tasks
            foreach (var task in plan.TasksToRemove)
            {
                cancellationToken.ThrowIfCancellationRequested();
                task.Status = ComponentStatus.Removing;
                _logger.LogInfo($"Removing scheduled task '{task.Path}'...");
                bool ok = _systemOperations.DeleteScheduledTask(task.Path, task.Name);
                task.Status = ok ? ComponentStatus.Removed : ComponentStatus.Failed;
                ReportStep(ExecutionPhase.RemoveScheduledTasks, "Removing scheduled tasks", task.Name, ok);
            }

            // 6. Remove Service Registrations
            foreach (var svc in plan.ServicesToRemove)
            {
                cancellationToken.ThrowIfCancellationRequested();
                svc.Status = ComponentStatus.Removing;
                _logger.LogInfo($"Deleting service registration '{svc.Id}'...");
                bool ok = _systemOperations.DeleteService(svc.Id);
                svc.Status = ok ? ComponentStatus.Removed : ComponentStatus.Failed;
                ReportStep(ExecutionPhase.RemoveServices, "Removing services", svc.Name, ok);
            }

            // 7. Remove Browser Components and Persistence
            foreach (var b in plan.BrowserComponentsToRemove)
            {
                cancellationToken.ThrowIfCancellationRequested();
                b.Status = ComponentStatus.Removing;
                bool ok = false;
                if (b.Type == ComponentType.BrowserNativeHost)
                {
                    // Parse details
                    string browser = b.Details.Contains("Chrome") ? "Chrome" : (b.Details.Contains("Edge") ? "Edge" : "Firefox");
                    string hostName = b.Name.Contains("(") && b.Name.Contains(")")
                        ? b.Name.Substring(b.Name.IndexOf('(') + 1).TrimEnd(')')
                        : "com.coldturkey.coldturkey";

                    ok = _systemOperations.DeleteNativeMessagingHost(browser, true, hostName) |
                         _systemOperations.DeleteNativeMessagingHost(browser, false, hostName);
                }
                else if (b.Type == ComponentType.BrowserExtension)
                {
                    string browser = b.Name.StartsWith("Chrome") ? "Chrome" : (b.Name.StartsWith("Edge") ? "Edge" : "Firefox");
                    string profilePath = string.Empty;
                    if (b.Details.Contains("Profile: "))
                    {
                        int pIdx = b.Details.IndexOf("Profile: ") + 9;
                        int nextComma = b.Details.IndexOf(',', pIdx);
                        profilePath = nextComma > 0 ? b.Details.Substring(pIdx, nextComma - pIdx) : b.Details.Substring(pIdx);
                    }

                    ok = _systemOperations.RemoveBrowserExtension(browser, profilePath, b.Id);
                }
                b.Status = ok ? ComponentStatus.Removed : ComponentStatus.Failed;
                ReportStep(ExecutionPhase.RemovePersistenceAndBrowser, "Removing browser components", b.Name, ok);
            }

            foreach (var p in plan.PersistenceToRemove)
            {
                cancellationToken.ThrowIfCancellationRequested();
                p.Status = ComponentStatus.Removing;
                bool ok = false;
                if (p.Type == ComponentType.PersistenceRegistry)
                {
                    ok = _systemOperations.DeleteRunRegistryEntry(true, p.Id) |
                         _systemOperations.DeleteRunRegistryEntry(false, p.Id);
                }
                else if (p.Type == ComponentType.StartMenuShortcut)
                {
                    ok = _systemOperations.DeleteStartMenuShortcut(p.Path);
                }
                p.Status = ok ? ComponentStatus.Removed : ComponentStatus.Failed;
                ReportStep(ExecutionPhase.RemovePersistenceAndBrowser, "Removing persistence", p.Name, ok);
            }

            // 8. Remove Files and Directories
            // If official uninstaller unins000.exe exists in the verified installation directory, attempt it first
            var installDirComp = plan.DirectoriesToRemove.FirstOrDefault(d => d.Type == ComponentType.InstallationDirectory);
            if (installDirComp != null)
            {
                string uninstallerPath = Path.Combine(installDirComp.Path, "unins000.exe");
                if (_systemOperations.FileExists(uninstallerPath))
                {
                    _logger.LogInfo($"Attempting official uninstaller at '{uninstallerPath}' first...");
                    try
                    {
                        bool uninstalled = _systemOperations.RunUninstaller(uninstallerPath, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", 20000);
                        _logger.LogInfo($"Official uninstaller executed with result: {uninstalled}");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning($"Official uninstaller execution encountered error: {ex.Message}");
                    }
                }
            }

            // Now clean up directories with verified ownership
            foreach (var dir in plan.DirectoriesToRemove)
            {
                cancellationToken.ThrowIfCancellationRequested();
                dir.Status = ComponentStatus.Removing;
                _logger.LogInfo($"Cleaning up directory '{dir.Path}'...");
                bool ok = _systemOperations.DeleteDirectorySafely(dir.Path);
                dir.Status = ok ? ComponentStatus.Removed : ComponentStatus.Failed;
                ReportStep(ExecutionPhase.RemoveFilesAndDirectories, "Removing files and folders", dir.Path, ok);
            }

            // 9. Rescan for Watchdog / Auto-Restarting components
            ReportStep(ExecutionPhase.RescanForWatchdogs, "Checking for restarting components", "Scanning...");
            CheckAndRemediateWatchdogs();

            ReportStep(ExecutionPhase.FinalVerification, "Execution complete", "All planned steps executed.");
            _logger.LogInfo("=== Removal Plan Execution Completed ===");
            return true;
        }, cancellationToken);
    }

    private void CheckAndRemediateWatchdogs()
    {
        try
        {
            _logger.LogInfo("Performing watchdog check to detect any resurrected components...");
            var currentProcs = _systemOperations.GetRunningProcesses();
            var ctProcs = currentProcs.Where(p =>
                p.Name.Equals("ServiceHub.Power", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Equals("ServiceHub.Helper", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Equals("Cold Turkey Blocker", StringComparison.OrdinalIgnoreCase) ||
                p.ExecutablePath.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase)).ToList();

            if (ctProcs.Count > 0)
            {
                foreach (var p in ctProcs)
                {
                    _logger.LogWarning($"WATCHDOG ALERT: Process '{p.Name}' (PID {p.Pid}) was detected running after cleanup!");
                    _logger.LogAudit("WatchdogReappearance", $"PID {p.Pid} ({p.Name})", "Detected", $"Path: {p.ExecutablePath}, ParentPID: {p.ParentPid}");
                    _systemOperations.TerminateProcess(p.Pid);
                }
            }
            else
            {
                _logger.LogInfo("Watchdog check passed: No Cold Turkey processes revived.");
            }

            var currentServices = _systemOperations.GetServices();
            var ctServices = currentServices.Where(s =>
                s.ServiceName.StartsWith("Power_", StringComparison.OrdinalIgnoreCase) &&
                s.BinaryPath.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase)).ToList();

            if (ctServices.Count > 0)
            {
                foreach (var s in ctServices)
                {
                    _logger.LogWarning($"WATCHDOG ALERT: Service '{s.ServiceName}' re-appeared!");
                    _logger.LogAudit("WatchdogReappearance", s.ServiceName, "Detected", $"BinaryPath: {s.BinaryPath}");
                    _systemOperations.DisableService(s.ServiceName);
                    _systemOperations.StopService(s.ServiceName);
                    _systemOperations.DeleteService(s.ServiceName);
                }
            }
            else
            {
                _logger.LogInfo("Watchdog check passed: No Cold Turkey services revived.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Error during watchdog remediation pass", ex);
        }
    }
}

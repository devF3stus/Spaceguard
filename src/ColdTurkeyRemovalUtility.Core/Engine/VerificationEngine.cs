using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ColdTurkeyRemovalUtility.Core.Abstractions;
using ColdTurkeyRemovalUtility.Core.Common;
using ColdTurkeyRemovalUtility.Core.Models;

namespace ColdTurkeyRemovalUtility.Core.Engine;

public class VerificationEngine : IVerificationEngine
{
    private readonly ISystemOperations _systemOperations;
    private readonly ISafetyVerifier _safetyVerifier;
    private readonly ILoggerService _logger;

    public VerificationEngine(ISystemOperations systemOperations, ISafetyVerifier safetyVerifier, ILoggerService logger)
    {
        _systemOperations = systemOperations;
        _safetyVerifier = safetyVerifier;
        _logger = logger;
    }

    public async Task<VerificationReport> VerifyAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            _logger.LogInfo("=== Beginning Final Post-Removal Verification Scan ===");
            var report = new VerificationReport();

            // 1. Installation Files Verification
            progress?.Report("Verifying installation directories...");
            var installCat = new CategoryVerificationResult { CategoryName = "Installation" };
            var remainingDirs = new List<VerifiedComponent>();

            foreach (var dir in Constants.CommonInstallationDirectories)
            {
                if (_systemOperations.DirectoryExists(dir))
                {
                    var comp = _safetyVerifier.VerifyInstallationDirectory(dir, _systemOperations);
                    if (comp.Confidence == ConfidenceLevel.High)
                    {
                        remainingDirs.Add(comp);
                    }
                }
            }

            foreach (var pData in Constants.CommonDataDirectories)
            {
                if (_systemOperations.DirectoryExists(pData))
                {
                    var comp = _safetyVerifier.VerifyProgramDataDirectory(pData, _systemOperations);
                    if (comp.Confidence == ConfidenceLevel.High)
                    {
                        remainingDirs.Add(comp);
                    }
                }
            }

            installCat.RemainingItems = remainingDirs;
            installCat.IsClean = remainingDirs.Count == 0;
            installCat.Message = installCat.IsClean
                ? "✓ No Cold Turkey installation directories or data files found"
                : $"! {remainingDirs.Count} directory/data location(s) still present";
            report.CategoryResults.Add(installCat);

            // 2. Processes Verification
            progress?.Report("Verifying running processes...");
            var procCat = new CategoryVerificationResult { CategoryName = "Processes" };
            var runningCtProcs = new List<VerifiedComponent>();
            var allProcs = _systemOperations.GetRunningProcesses();

            foreach (var p in allProcs)
            {
                bool isCt = Constants.KnownProcessNames.Contains(p.Name, StringComparer.OrdinalIgnoreCase) ||
                            (!string.IsNullOrEmpty(p.ExecutablePath) && p.ExecutablePath.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase));

                if (isCt)
                {
                    var comp = _safetyVerifier.VerifyProcess(p, remainingDirs.Select(d => d.Path).ToList());
                    if (comp.Confidence == ConfidenceLevel.High)
                    {
                        runningCtProcs.Add(comp);
                    }
                }
            }

            procCat.RemainingItems = runningCtProcs;
            procCat.IsClean = runningCtProcs.Count == 0;
            procCat.Message = procCat.IsClean
                ? "✓ No Cold Turkey processes running"
                : $"! {runningCtProcs.Count} Cold Turkey process(es) still active";
            report.CategoryResults.Add(procCat);

            // 3. Services Verification
            progress?.Report("Verifying services...");
            var svcCat = new CategoryVerificationResult { CategoryName = "Services" };
            var remainingServices = new List<VerifiedComponent>();
            var allServices = _systemOperations.GetServices();

            foreach (var s in allServices)
            {
                if (s.ServiceName.StartsWith("Power_", StringComparison.OrdinalIgnoreCase) &&
                    s.BinaryPath.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase))
                {
                    var comp = _safetyVerifier.VerifyService(s, remainingDirs.Select(d => d.Path).ToList());
                    if (comp.Confidence == ConfidenceLevel.High)
                    {
                        remainingServices.Add(comp);
                    }
                }
            }

            svcCat.RemainingItems = remainingServices;
            svcCat.IsClean = remainingServices.Count == 0;
            svcCat.Message = svcCat.IsClean
                ? "✓ No Cold Turkey services found"
                : $"! {remainingServices.Count} Cold Turkey service(s) still registered";
            report.CategoryResults.Add(svcCat);

            // 4. Scheduled Tasks Verification
            progress?.Report("Verifying scheduled tasks...");
            var taskCat = new CategoryVerificationResult { CategoryName = "Scheduled Tasks" };
            var remainingTasks = new List<VerifiedComponent>();
            var allTasks = _systemOperations.GetScheduledTasks();

            foreach (var t in allTasks)
            {
                if (t.ActionExecute.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase) ||
                    t.ActionExecute.Contains("CTServiceInstaller", StringComparison.OrdinalIgnoreCase))
                {
                    var comp = _safetyVerifier.VerifyScheduledTask(t, remainingDirs.Select(d => d.Path).ToList());
                    if (comp.Confidence == ConfidenceLevel.High)
                    {
                        remainingTasks.Add(comp);
                    }
                }
            }

            taskCat.RemainingItems = remainingTasks;
            taskCat.IsClean = remainingTasks.Count == 0;
            taskCat.Message = taskCat.IsClean
                ? "✓ No Cold Turkey scheduled tasks found"
                : $"! {remainingTasks.Count} Cold Turkey scheduled task(s) still registered";
            report.CategoryResults.Add(taskCat);

            // 5. Startup / Persistence Verification
            progress?.Report("Verifying startup entries...");
            var startCat = new CategoryVerificationResult { CategoryName = "Startup / Persistence" };
            var remainingRun = new List<VerifiedComponent>();
            var allRun = _systemOperations.GetRunRegistryEntries();

            foreach (var r in allRun)
            {
                if (r.ValueName.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase) ||
                    r.ValueData.Contains("Cold Turkey", StringComparison.OrdinalIgnoreCase))
                {
                    var comp = _safetyVerifier.VerifyRunEntry(r, remainingDirs.Select(d => d.Path).ToList());
                    if (comp.Confidence == ConfidenceLevel.High)
                    {
                        remainingRun.Add(comp);
                    }
                }
            }

            var shortcuts = _systemOperations.GetStartMenuShortcuts();
            foreach (var sc in shortcuts)
            {
                var comp = _safetyVerifier.VerifyStartMenuShortcut(sc, remainingDirs.Select(d => d.Path).ToList());
                if (comp.Confidence == ConfidenceLevel.High)
                {
                    remainingRun.Add(comp);
                }
            }

            startCat.RemainingItems = remainingRun;
            startCat.IsClean = remainingRun.Count == 0;
            startCat.Message = startCat.IsClean
                ? "✓ No verified Cold Turkey startup entries found"
                : $"! {remainingRun.Count} startup item(s) remaining";
            report.CategoryResults.Add(startCat);

            // 6. Browser Integration Verification
            progress?.Report("Verifying browser integration...");
            var browserCat = new CategoryVerificationResult { CategoryName = "Browser Integration" };
            var remainingBrowser = new List<VerifiedComponent>();

            var hosts = _systemOperations.GetNativeMessagingHosts();
            foreach (var h in hosts)
            {
                if (h.HostName.Equals(Constants.NativeMessagingHostName, StringComparison.OrdinalIgnoreCase))
                {
                    var comp = _safetyVerifier.VerifyNativeHost(h, remainingDirs.Select(d => d.Path).ToList());
                    if (comp.Confidence == ConfidenceLevel.High)
                    {
                        remainingBrowser.Add(comp);
                    }
                }
            }

            var exts = _systemOperations.GetBrowserExtensions();
            foreach (var ext in exts)
            {
                var comp = _safetyVerifier.VerifyBrowserExtension(ext);
                if (comp.Confidence == ConfidenceLevel.High)
                {
                    remainingBrowser.Add(comp);
                }
            }

            browserCat.RemainingItems = remainingBrowser;
            browserCat.IsClean = remainingBrowser.Count == 0;
            browserCat.Message = browserCat.IsClean
                ? "✓ Verified Cold Turkey browser components removed"
                : $"! {remainingBrowser.Count} browser component(s) could not be safely verified or removed";
            report.CategoryResults.Add(browserCat);

            _logger.LogInfo($"=== Verification Completed. Overall Status: {(report.IsCompletelyClean ? "Completely Clean" : "Components Remaining")} ===");
            foreach (var cat in report.CategoryResults)
            {
                _logger.LogInfo($"[VERIFY] {cat.CategoryName}: {cat.Message}");
            }

            return report;
        }, cancellationToken);
    }
}

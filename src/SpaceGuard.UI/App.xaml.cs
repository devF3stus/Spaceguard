using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using SpaceGuard.Core.Engine;
using SpaceGuard.Core.Models;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Services;
using SpaceGuard.UI.Helpers;

namespace SpaceGuard.UI;

public partial class App : Application
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);
    private const int ATTACH_PARENT_PROCESS = -1;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool isConsoleMode = e.Args.Any(a => a.Equals("--scan", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("--remove", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                                             a.Equals("-h", StringComparison.OrdinalIgnoreCase));

        if (isConsoleMode)
        {
            if (AttachConsole(ATTACH_PARENT_PROCESS))
            {
                var stdOut = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                Console.SetOut(stdOut);
                Console.SetError(stdOut);
            }

            Console.WriteLine();
            Console.WriteLine("===============================================================================");
            Console.WriteLine("                               SpaceGuard (CLI)                                ");
            Console.WriteLine("===============================================================================");

            if (e.Args.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) || a.Equals("-h", StringComparison.OrdinalIgnoreCase)))
            {
                PrintHelp();
                Shutdown(0);
                return;
            }

            var logger = new LoggerService();
            var pathSystem = new WindowsPathSystem();
            var pathGuard = new PathGuard(pathSystem);
            var recycleBin = new WindowsRecycleBinBackend();
            var safeDeleter = new SafeDeleter(pathGuard, pathSystem, recycleBin, logger);
            var sysOps = new SystemOperations(logger, safeDeleter);
            var verifier = new SafetyVerifier(logger);
            var detection = new DetectionEngine(sysOps, verifier, logger);
            var removal = new RemovalEngine(sysOps, logger);
            var verification = new VerificationEngine(sysOps, verifier, logger);

            bool isDryRun = e.Args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
            bool doRemove = e.Args.Any(a => a.Equals("--remove", StringComparison.OrdinalIgnoreCase));

            Console.WriteLine($"[INFO] Administrator: {sysOps.IsRunningAsAdministrator()}");
            Console.WriteLine($"[INFO] OS: {sysOps.GetOSVersionInfo()}");
            Console.WriteLine($"[INFO] Log file: {logger.LogFilePath}");
            Console.WriteLine();
            Console.WriteLine("Scanning PC for Cold Turkey Blocker components...");

            var progress = new Progress<string>(msg => Console.WriteLine($"[SCAN] {msg}"));
            var result = await detection.ScanAsync(progress);

            Console.WriteLine();
            Console.WriteLine("-------------------------------------------------------------------------------");
            Console.WriteLine("                          COLD TURKEY DETECTION RESULTS                        ");
            Console.WriteLine("-------------------------------------------------------------------------------");
            Console.WriteLine($"Primary Installation Directory: {result.PrimaryInstallationDirectory ?? "Not Detected"}");
            Console.WriteLine($"Running Processes:              {result.ProcessCount} verified");
            Console.WriteLine($"Windows Services:               {result.ServiceCount} verified");
            Console.WriteLine($"Scheduled Tasks:                {result.TaskCount} verified");
            Console.WriteLine($"Browser Integrations:           {result.BrowserComponentCount} verified");
            Console.WriteLine($"Persistence / Run entries:      {result.PersistenceCount} verified");
            Console.WriteLine($"Total Items Eligible for Cleanup: {result.TotalEligibleItems}");
            Console.WriteLine($"Unverified / Ignored Items:       {result.TotalUnverifiedItems}");
            Console.WriteLine();

            if (result.Components.Count > 0)
            {
                Console.WriteLine("Components Breakdown:");
                foreach (var c in result.Components)
                {
                    string badge = c.IsEligibleForRemoval ? "[ELIGIBLE]" : "[SKIPPED - NOT VERIFIED]";
                    Console.WriteLine($"  {badge,-24} [{c.Type}] {c.Name} ({c.Confidence})");
                    Console.WriteLine($"    Path: {c.Path}");
                    if (!string.IsNullOrEmpty(c.Details)) Console.WriteLine($"    Details: {c.Details}");
                    foreach (var ev in c.Evidence)
                    {
                        Console.WriteLine($"    Evidence: {ev}");
                    }
                    if (!string.IsNullOrEmpty(c.ErrorMessage)) Console.WriteLine($"    Notice: {c.ErrorMessage}");
                    Console.WriteLine();
                }
            }

            if (isDryRun || doRemove)
            {
                if (doRemove && !sysOps.IsRunningAsAdministrator())
                {
                    Console.WriteLine("[WARNING] Removal requires Administrator privileges to stop services and delete protected files.");
                    Console.WriteLine("[INFO] Prompting for elevation via Windows UAC...");
                    if (ElevationHelper.RestartAsAdministrator(e.Args))
                    {
                        Console.WriteLine("[INFO] Elevated process started. Please check the elevated window.");
                        Shutdown(0);
                        return;
                    }
                    else
                    {
                        Console.WriteLine("[ERROR] Elevation cancelled by user. Cannot proceed with removal.");
                        Shutdown(1);
                        return;
                    }
                }

                var plan = removal.CreatePlan(result);
                Console.WriteLine("-------------------------------------------------------------------------------");
                Console.WriteLine(isDryRun ? "                         DRY RUN SIMULATION (NO CHANGES)                       " : "                               EXECUTING REMOVAL                               ");
                Console.WriteLine("-------------------------------------------------------------------------------");

                var remProgress = new Progress<RemovalProgressEventArgs>(args =>
                {
                    Console.WriteLine($"[{args.Phase}] {args.CurrentItemDescription} ({args.ProgressPercentage}%)");
                });

                await removal.ExecutePlanAsync(plan, isDryRun, remProgress);

                if (!isDryRun)
                {
                    Console.WriteLine();
                    Console.WriteLine("Running final verification audit...");
                    var report = await verification.VerifyAsync();
                    Console.WriteLine();
                    Console.WriteLine("-------------------------------------------------------------------------------");
                    Console.WriteLine("                         FINAL VERIFICATION REPORT                             ");
                    Console.WriteLine("-------------------------------------------------------------------------------");
                    foreach (var cat in report.CategoryResults)
                    {
                        Console.WriteLine($"  {cat.CategoryName,-25}: {cat.Message}");
                    }
                    Console.WriteLine();
                    Console.WriteLine($"Overall Status: {(report.IsCompletelyClean ? "COLD TURKEY REMOVAL COMPLETE" : "INCOMPLETE (See above)")}");
                }
            }
            else
            {
                Console.WriteLine("Scan-only completed. No modifications made.");
                Console.WriteLine("Pass --dry-run to simulate cleanup, or launch without arguments for the GUI.");
            }

            Console.WriteLine("===============================================================================");
            Shutdown(0);
            return;
        }

        // GUI MODE: Check elevation
        bool skipElevationPrompt = e.Args.Contains("--no-elevate", StringComparer.OrdinalIgnoreCase);
        if (!skipElevationPrompt && !ElevationHelper.IsAdministrator())
        {
            var result = MessageBox.Show(
                "SpaceGuard requires Administrator privileges to:\n\n" +
                " • Inspect and stop background Windows services\n" +
                " • Disable and remove scheduled tasks\n" +
                " • Terminate watchdog processes\n" +
                " • Safely delete protected installation files\n\n" +
                "Would you like to relaunch as Administrator now?",
                "Administrator Elevation Required",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result == MessageBoxResult.Yes)
            {
                if (ElevationHelper.RestartAsAdministrator())
                {
                    Shutdown();
                    return;
                }
            }
        }
    }

    private void PrintHelp()
    {
        Console.WriteLine("Usage:");
        Console.WriteLine("  SpaceGuard.exe [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  (no arguments)    Launch full WPF Graphical User Interface (Default)");
        Console.WriteLine("  --scan            Run system detection scan in terminal and display findings");
        Console.WriteLine("  --dry-run         Run detection and simulate removal steps without modifying system");
        Console.WriteLine("  --remove          Perform live verified removal via terminal");
        Console.WriteLine("  --no-elevate      Suppress startup UAC prompt and run in current privilege level");
        Console.WriteLine("  --help, -h        Display this help message");
    }
}

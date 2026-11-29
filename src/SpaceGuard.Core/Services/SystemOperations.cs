using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Common;
using SpaceGuard.Core.Models;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;

namespace SpaceGuard.Core.Services;

public class SystemOperations : ISystemOperations
{
    private readonly ILoggerService _logger;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RecycleBinInfo
    {
        public uint Size;
        public ulong SizeBytes;
        public ulong FileCount;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref RecycleBinInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr owner, string? rootPath, uint flags);

    public SystemOperations(ILoggerService logger)
    {
        _logger = logger;
    }

    public bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to determine administrator role", ex);
            return false;
        }
    }

    public string GetOSVersionInfo()
    {
        return $"{Environment.OSVersion} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})";
    }

    public IReadOnlyList<ProcessInfo> GetRunningProcesses()
    {
        var result = new Dictionary<int, ProcessInfo>();

        // 1. Enumerate via WMI for complete command-lines and paths
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT ProcessId, Name, ExecutablePath, CommandLine, ParentProcessId FROM Win32_Process");
            using var collection = searcher.Get();
            foreach (ManagementObject obj in collection.Cast<ManagementObject>())
            {
                try
                {
                    int pid = Convert.ToInt32(obj["ProcessId"]);
                    string name = obj["Name"]?.ToString() ?? string.Empty;
                    string exePath = obj["ExecutablePath"]?.ToString() ?? string.Empty;
                    string cmd = obj["CommandLine"]?.ToString() ?? string.Empty;
                    int parentPid = obj["ParentProcessId"] != null ? Convert.ToInt32(obj["ParentProcessId"]) : 0;

                    result[pid] = new ProcessInfo
                    {
                        Pid = pid,
                        Name = name,
                        ExecutablePath = exePath,
                        CommandLine = cmd,
                        ParentPid = parentPid
                    };
                }
                catch
                {
                    // Ignore per-process WMI read errors
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"WMI process query fallback triggered: {ex.Message}");
        }

        // 2. Complement / supplement with System.Diagnostics.Process
        try
        {
            var processes = Process.GetProcesses();
            foreach (var proc in processes)
            {
                try
                {
                    if (!result.TryGetValue(proc.Id, out var info))
                    {
                        info = new ProcessInfo
                        {
                            Pid = proc.Id,
                            Name = proc.ProcessName
                        };
                        result[proc.Id] = info;
                    }

                    if (string.IsNullOrEmpty(info.ExecutablePath))
                    {
                        info.ExecutablePath = GetProcessPathNative(proc.Id);
                    }

                    try
                    {
                        info.StartTime = proc.StartTime;
                    }
                    catch
                    {
                        // Access denied on StartTime for system processes is normal
                    }
                }
                catch
                {
                    // Ignore per-process inspection errors
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Error enumerating running processes", ex);
        }

        return result.Values.ToList();
    }

    private string GetProcessPathNative(int pid)
    {
        IntPtr hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero)
            return string.Empty;

        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (NativeMethods.QueryFullProcessImageName(hProcess, 0, sb, ref size))
            {
                return sb.ToString();
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hProcess);
        }
        return string.Empty;
    }

    public bool TerminateProcess(int pid, int timeoutMs = 5000)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            _logger.LogInfo($"Attempting to terminate process '{proc.ProcessName}' (PID {pid})...");
            proc.Kill(entireProcessTree: true);
            bool exited = proc.WaitForExit(timeoutMs);
            if (exited)
            {
                _logger.LogAudit("TerminateProcess", $"PID {pid} ({proc.ProcessName})", "Success", "Process tree terminated");
                return true;
            }
        }
        catch (ArgumentException)
        {
            // Already gone
            _logger.LogInfo($"Process PID {pid} is already terminated.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to terminate process PID {pid}", ex);
        }

        // Fallback: command line taskkill
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "taskkill.exe",
                Arguments = $"/F /T /PID {pid}",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var tk = Process.Start(psi);
            tk?.WaitForExit(timeoutMs);
            return tk?.ExitCode == 0;
        }
        catch (Exception ex)
        {
            _logger.LogError($"taskkill fallback failed for PID {pid}", ex);
            return false;
        }
    }

    public IReadOnlyList<ServiceInfo> GetServices()
    {
        var services = new List<ServiceInfo>();

        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var servicesKey = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (servicesKey != null)
            {
                foreach (string subKeyName in servicesKey.GetSubKeyNames())
                {
                    try
                    {
                        using var sKey = servicesKey.OpenSubKey(subKeyName);
                        if (sKey == null) continue;

                        string imagePath = sKey.GetValue("ImagePath")?.ToString() ?? string.Empty;
                        // Strip quotes and args if needed for clarity
                        string displayName = sKey.GetValue("DisplayName")?.ToString() ?? subKeyName;
                        int startVal = sKey.GetValue("Start") is int val ? val : -1;
                        string startupType = startVal switch
                        {
                            0 => "Boot",
                            1 => "System",
                            2 => "Automatic",
                            3 => "Manual",
                            4 => "Disabled",
                            _ => "Unknown"
                        };
                        string objectName = sKey.GetValue("ObjectName")?.ToString() ?? string.Empty;
                        string[] deps = sKey.GetValue("DependOnService") as string[] ?? Array.Empty<string>();

                        services.Add(new ServiceInfo
                        {
                            ServiceName = subKeyName,
                            DisplayName = displayName,
                            BinaryPath = imagePath,
                            StartupType = startupType,
                            ServiceAccount = objectName,
                            Dependencies = deps.ToList()
                        });
                    }
                    catch
                    {
                        // Ignore individual registry subkey read error
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to enumerate services from registry", ex);
        }

        // Fill current state using ServiceController where possible
        try
        {
            var scs = ServiceController.GetServices();
            var dict = scs.ToDictionary(s => s.ServiceName, StringComparer.OrdinalIgnoreCase);

            foreach (var s in services)
            {
                if (dict.TryGetValue(s.ServiceName, out var sc))
                {
                    s.CurrentState = sc.Status.ToString();
                    sc.Dispose();
                }
                else
                {
                    s.CurrentState = "Stopped";
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to query ServiceController statuses: {ex.Message}");
        }

        return services;
    }

    public bool DisableService(string serviceName)
    {
        _logger.LogInfo($"Disabling service '{serviceName}'...");
        IntPtr scm = NativeMethods.OpenSCManager(null, null, NativeMethods.SC_MANAGER_ALL_ACCESS);
        if (scm != IntPtr.Zero)
        {
            try
            {
                IntPtr svc = NativeMethods.OpenService(scm, serviceName, NativeMethods.SERVICE_CHANGE_CONFIG);
                if (svc != IntPtr.Zero)
                {
                    try
                    {
                        bool success = NativeMethods.ChangeServiceConfig(
                            svc,
                            NativeMethods.SERVICE_NO_CHANGE,
                            NativeMethods.SERVICE_DISABLED,
                            NativeMethods.SERVICE_NO_CHANGE,
                            null, null, IntPtr.Zero, null, null, null, null);

                        if (success)
                        {
                            _logger.LogAudit("DisableService", serviceName, "Success", "Win32 ChangeServiceConfig set to Disabled");
                            return true;
                        }
                    }
                    finally
                    {
                        NativeMethods.CloseServiceHandle(svc);
                    }
                }
            }
            finally
            {
                NativeMethods.CloseServiceHandle(scm);
            }
        }

        // Fallback: sc.exe config <serviceName> start= disabled
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"config \"{serviceName}\" start= disabled",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
            if (proc?.ExitCode == 0)
            {
                _logger.LogAudit("DisableService", serviceName, "Success", "sc.exe config start= disabled succeeded");
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"Fallback disabling service '{serviceName}' failed", ex);
        }

        return false;
    }

    public bool StopService(string serviceName, int timeoutMs = 10000)
    {
        _logger.LogInfo($"Stopping service '{serviceName}'...");
        try
        {
            using var sc = new ServiceController(serviceName);
            if (sc.Status == ServiceControllerStatus.Stopped)
            {
                _logger.LogInfo($"Service '{serviceName}' is already stopped.");
                return true;
            }

            if (sc.CanStop)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMilliseconds(timeoutMs));
                _logger.LogAudit("StopService", serviceName, "Success", "ServiceController stopped service");
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"ServiceController stop for '{serviceName}' failed: {ex.Message}");
        }

        // Fallback 1: Native ControlService
        IntPtr scm = NativeMethods.OpenSCManager(null, null, NativeMethods.SC_MANAGER_ALL_ACCESS);
        if (scm != IntPtr.Zero)
        {
            try
            {
                IntPtr svc = NativeMethods.OpenService(scm, serviceName, NativeMethods.SERVICE_STOP);
                if (svc != IntPtr.Zero)
                {
                    try
                    {
                        var status = new NativeMethods.SERVICE_STATUS();
                        if (NativeMethods.ControlService(svc, NativeMethods.SERVICE_CONTROL_STOP, ref status))
                        {
                            _logger.LogAudit("StopService", serviceName, "Success", "Native ControlService sent STOP");
                            return true;
                        }
                    }
                    finally
                    {
                        NativeMethods.CloseServiceHandle(svc);
                    }
                }
            }
            finally
            {
                NativeMethods.CloseServiceHandle(scm);
            }
        }

        // Fallback 2: sc.exe stop
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"stop \"{serviceName}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(timeoutMs);
            return proc?.ExitCode == 0;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Fallback sc.exe stop failed for '{serviceName}'", ex);
            return false;
        }
    }

    public bool DeleteService(string serviceName)
    {
        _logger.LogInfo($"Deleting service registration for '{serviceName}'...");
        IntPtr scm = NativeMethods.OpenSCManager(null, null, NativeMethods.SC_MANAGER_ALL_ACCESS);
        if (scm != IntPtr.Zero)
        {
            try
            {
                IntPtr svc = NativeMethods.OpenService(scm, serviceName, NativeMethods.SERVICE_DELETE);
                if (svc != IntPtr.Zero)
                {
                    try
                    {
                        if (NativeMethods.DeleteService(svc))
                        {
                            _logger.LogAudit("DeleteService", serviceName, "Success", "Native DeleteService succeeded");
                            return true;
                        }
                    }
                    finally
                    {
                        NativeMethods.CloseServiceHandle(svc);
                    }
                }
            }
            finally
            {
                NativeMethods.CloseServiceHandle(scm);
            }
        }

        // Fallback: sc.exe delete <serviceName>
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = $"delete \"{serviceName}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
            if (proc?.ExitCode == 0)
            {
                _logger.LogAudit("DeleteService", serviceName, "Success", "sc.exe delete succeeded");
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"sc.exe delete failed for '{serviceName}'", ex);
        }

        return false;
    }

    public IReadOnlyList<TaskInfo> GetScheduledTasks()
    {
        var tasks = new List<TaskInfo>();
        try
        {
            using var ts = new TaskService();
            void EnumerateFolder(TaskFolder folder)
            {
                foreach (var task in folder.Tasks)
                {
                    try
                    {
                        string actionExec = string.Empty;
                        string actionArgs = string.Empty;

                        foreach (var act in task.Definition.Actions)
                        {
                            if (act is ExecAction exec)
                            {
                                actionExec = exec.Path ?? string.Empty;
                                actionArgs = exec.Arguments ?? string.Empty;
                                break;
                            }
                        }

                        tasks.Add(new TaskInfo
                        {
                            TaskName = task.Name,
                            TaskPath = task.Path,
                            ActionExecute = actionExec,
                            ActionArguments = actionArgs,
                            CurrentState = task.State.ToString(),
                            Triggers = string.Join("; ", task.Definition.Triggers.Select(t => t.ToString())),
                            LastRunTime = task.LastRunTime == DateTime.MinValue ? null : task.LastRunTime
                        });
                    }
                    catch
                    {
                        // Ignore individual task read error
                    }
                }

                foreach (var subFolder in folder.SubFolders)
                {
                    EnumerateFolder(subFolder);
                }
            }

            EnumerateFolder(ts.RootFolder);
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to enumerate scheduled tasks via TaskScheduler COM", ex);
        }

        return tasks;
    }

    public bool DisableScheduledTask(string taskPath, string taskName)
    {
        _logger.LogInfo($"Disabling scheduled task '{taskName}' at path '{taskPath}'...");
        try
        {
            using var ts = new TaskService();
            var task = ts.GetTask(taskPath);
            if (task != null)
            {
                task.Enabled = false;
                _logger.LogAudit("DisableScheduledTask", taskPath, "Success", "Disabled via TaskService API");
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"TaskService disable failed for '{taskPath}': {ex.Message}");
        }

        // Fallback: schtasks.exe /change /tn <taskPath> /disable
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/change /tn \"{taskPath}\" /disable",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
            return proc?.ExitCode == 0;
        }
        catch (Exception ex)
        {
            _logger.LogError($"schtasks disable failed for '{taskPath}'", ex);
            return false;
        }
    }

    public bool DeleteScheduledTask(string taskPath, string taskName)
    {
        _logger.LogInfo($"Deleting scheduled task '{taskName}' at path '{taskPath}'...");
        try
        {
            using var ts = new TaskService();
            int lastSlash = taskPath.LastIndexOf('\\');
            string folderPath = lastSlash > 0 ? taskPath.Substring(0, lastSlash) : "\\";
            var folder = ts.GetFolder(folderPath);
            if (folder != null)
            {
                folder.DeleteTask(taskName, false);
                _logger.LogAudit("DeleteScheduledTask", taskPath, "Success", "Deleted via TaskFolder API");
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"TaskFolder delete failed for '{taskPath}': {ex.Message}");
        }

        // Fallback: schtasks.exe /delete /tn <taskPath> /f
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/delete /tn \"{taskPath}\" /f",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
            return proc?.ExitCode == 0;
        }
        catch (Exception ex)
        {
            _logger.LogError($"schtasks delete failed for '{taskPath}'", ex);
            return false;
        }
    }

    public IReadOnlyList<RegistryRunEntry> GetRunRegistryEntries()
    {
        var entries = new List<RegistryRunEntry>();

        void ReadRunKey(RegistryHive hive, string subPath, bool isLocalMachine)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = baseKey.OpenSubKey(subPath);
                if (key != null)
                {
                    foreach (var valName in key.GetValueNames())
                    {
                        string data = key.GetValue(valName)?.ToString() ?? string.Empty;
                        entries.Add(new RegistryRunEntry
                        {
                            IsLocalMachine = isLocalMachine,
                            ValueName = valName,
                            ValueData = data,
                            RegistryPath = $@"{hive}\{subPath}"
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Error reading Run key {hive}\\{subPath}: {ex.Message}");
            }
        }

        ReadRunKey(RegistryHive.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Run", true);
        ReadRunKey(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", false);
        ReadRunKey(RegistryHive.LocalMachine, @"Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Run", true);

        return entries;
    }

    public bool DeleteRunRegistryEntry(bool isLocalMachine, string valueName)
    {
        var hive = isLocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        string[] paths = isLocalMachine
            ? new[] { @"Software\Microsoft\Windows\CurrentVersion\Run", @"Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Run" }
            : new[] { @"Software\Microsoft\Windows\CurrentVersion\Run" };

        bool anySuccess = false;
        foreach (var path in paths)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = baseKey.OpenSubKey(path, writable: true);
                if (key != null && key.GetValue(valueName) != null)
                {
                    key.DeleteValue(valueName, false);
                    _logger.LogAudit("DeleteRunRegistryEntry", $"{hive}\\{path}\\{valueName}", "Success", "Run entry deleted");
                    anySuccess = true;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError($"Failed to delete Run value '{valueName}' from {hive}\\{path}", ex);
            }
        }
        return anySuccess;
    }

    public IReadOnlyList<NativeHostEntry> GetNativeMessagingHosts()
    {
        var hosts = new List<NativeHostEntry>();

        void ReadHosts(string browser, RegistryHive hive, string subPath, bool isLocalMachine)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                using var key = baseKey.OpenSubKey(subPath);
                if (key != null)
                {
                    foreach (string hostSubKey in key.GetSubKeyNames())
                    {
                        try
                        {
                            using var hostKey = key.OpenSubKey(hostSubKey);
                            if (hostKey == null) continue;

                            string manifestPath = hostKey.GetValue(null)?.ToString() ?? string.Empty;
                            string binaryPath = string.Empty;

                            if (File.Exists(manifestPath))
                            {
                                try
                                {
                                    string json = File.ReadAllText(manifestPath);
                                    using var doc = JsonDocument.Parse(json);
                                    if (doc.RootElement.TryGetProperty("path", out var pathElem))
                                    {
                                        binaryPath = pathElem.GetString() ?? string.Empty;
                                    }
                                }
                                catch
                                {
                                    // Ignore JSON parse errors
                                }
                            }

                            hosts.Add(new NativeHostEntry
                            {
                                Browser = browser,
                                IsLocalMachine = isLocalMachine,
                                HostName = hostSubKey,
                                ManifestPath = manifestPath,
                                BinaryPathFromManifest = binaryPath,
                                RegistryKeyPath = $@"{hive}\{subPath}\{hostSubKey}"
                            });
                        }
                        catch
                        {
                            // Ignore subkey errors
                        }
                    }
                }
            }
            catch
            {
                // Key does not exist for this browser
            }
        }

        // Chrome
        ReadHosts("Chrome", RegistryHive.LocalMachine, @"Software\Google\Chrome\NativeMessagingHosts", true);
        ReadHosts("Chrome", RegistryHive.CurrentUser, @"Software\Google\Chrome\NativeMessagingHosts", false);

        // Edge
        ReadHosts("Edge", RegistryHive.LocalMachine, @"Software\Microsoft\Edge\NativeMessagingHosts", true);
        ReadHosts("Edge", RegistryHive.CurrentUser, @"Software\Microsoft\Edge\NativeMessagingHosts", false);

        // Firefox
        ReadHosts("Firefox", RegistryHive.LocalMachine, @"Software\Mozilla\NativeMessagingHosts", true);
        ReadHosts("Firefox", RegistryHive.CurrentUser, @"Software\Mozilla\NativeMessagingHosts", false);

        return hosts;
    }

    public bool DeleteNativeMessagingHost(string browser, bool isLocalMachine, string hostName)
    {
        var hive = isLocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
        string subPath = browser switch
        {
            "Chrome" => @"Software\Google\Chrome\NativeMessagingHosts",
            "Edge" => @"Software\Microsoft\Edge\NativeMessagingHosts",
            "Firefox" => @"Software\Mozilla\NativeMessagingHosts",
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(subPath)) return false;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.OpenSubKey(subPath, writable: true);
            if (key != null)
            {
                key.DeleteSubKeyTree(hostName, throwOnMissingSubKey: false);
                _logger.LogAudit("DeleteNativeMessagingHost", $"{hive}\\{subPath}\\{hostName}", "Success", "Native messaging host key removed");
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to delete native messaging host '{hostName}' for {browser}", ex);
        }

        return false;
    }

    public IReadOnlyList<ExtensionInfo> GetBrowserExtensions()
    {
        var extensions = new List<ExtensionInfo>();

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        // Chrome profiles
        string chromeUserData = Path.Combine(localAppData, @"Google\Chrome\User Data");
        InspectChromiumExtensions("Chrome", chromeUserData, extensions);

        // Edge profiles
        string edgeUserData = Path.Combine(localAppData, @"Microsoft\Edge\User Data");
        InspectChromiumExtensions("Edge", edgeUserData, extensions);

        // Firefox profiles
        string ffProfiles = Path.Combine(appData, @"Mozilla\Firefox\Profiles");
        if (Directory.Exists(ffProfiles))
        {
            foreach (var profDir in Directory.GetDirectories(ffProfiles))
            {
                string extDir = Path.Combine(profDir, "extensions");
                if (Directory.Exists(extDir))
                {
                    foreach (var file in Directory.GetFiles(extDir, "*.*"))
                    {
                        string fileName = Path.GetFileName(file);
                        if (Constants.KnownExtensionIdsFirefox.Contains(fileName, StringComparer.OrdinalIgnoreCase) ||
                            fileName.Contains("coldturkey", StringComparison.OrdinalIgnoreCase))
                        {
                            extensions.Add(new ExtensionInfo
                            {
                                Browser = "Firefox",
                                ExtensionId = fileName,
                                ExtensionName = "Cold Turkey Blocker Extension",
                                ProfilePath = profDir,
                                ExtensionDirectory = file
                            });
                        }
                    }
                }
            }
        }

        return extensions;
    }

    private void InspectChromiumExtensions(string browser, string userDataDir, List<ExtensionInfo> extensions)
    {
        if (!Directory.Exists(userDataDir)) return;

        var profileDirs = new List<string>();
        string defaultDir = Path.Combine(userDataDir, "Default");
        if (Directory.Exists(defaultDir)) profileDirs.Add(defaultDir);

        foreach (var dir in Directory.GetDirectories(userDataDir, "Profile *"))
        {
            profileDirs.Add(dir);
        }

        foreach (var prof in profileDirs)
        {
            string extBase = Path.Combine(prof, "Extensions");
            if (!Directory.Exists(extBase)) continue;

            foreach (var extFolder in Directory.GetDirectories(extBase))
            {
                string extId = Path.GetFileName(extFolder);
                var knownIds = browser == "Chrome" ? Constants.KnownExtensionIdsChrome : Constants.KnownExtensionIdsEdge;

                bool isKnownId = knownIds.Contains(extId, StringComparer.OrdinalIgnoreCase);

                // Also inspect content inside
                var scripts = new List<string>();
                try
                {
                    foreach (var f in Directory.GetFiles(extFolder, "*.js", SearchOption.AllDirectories))
                    {
                        scripts.Add(Path.GetFileName(f));
                    }
                }
                catch { }

                bool hasCtFiles = scripts.Any(s => s.StartsWith("ct", StringComparison.OrdinalIgnoreCase));

                if (isKnownId || hasCtFiles)
                {
                    extensions.Add(new ExtensionInfo
                    {
                        Browser = browser,
                        ExtensionId = extId,
                        ExtensionName = "Cold Turkey Blocker Extension",
                        ProfilePath = prof,
                        ExtensionDirectory = extFolder,
                        ContentScripts = scripts
                    });
                }
            }
        }
    }

    public bool RemoveBrowserExtension(string browser, string profilePath, string extensionId)
    {
        _logger.LogInfo($"Removing {browser} extension '{extensionId}' in profile '{profilePath}'...");
        try
        {
            // Safety assertion: profilePath must exist, extensionId must match known Cold Turkey extension IDs
            var knownAll = Constants.KnownExtensionIdsChrome
                .Concat(Constants.KnownExtensionIdsEdge)
                .Concat(Constants.KnownExtensionIdsFirefox);

            if (!knownAll.Contains(extensionId, StringComparer.OrdinalIgnoreCase))
            {
                _logger.LogWarning($"Refusing to remove unknown extension ID '{extensionId}'");
                return false;
            }

            string targetDir = Path.Combine(profilePath, "Extensions", extensionId);
            if (Directory.Exists(targetDir))
            {
                DeleteDirectorySafely(targetDir);
                _logger.LogAudit("RemoveBrowserExtension", targetDir, "Success", "Extension directory removed");
                return true;
            }

            // Firefox xpi file
            string targetXpi = Path.Combine(profilePath, "extensions", extensionId);
            if (File.Exists(targetXpi))
            {
                DeleteFileSafely(targetXpi);
                _logger.LogAudit("RemoveBrowserExtension", targetXpi, "Success", "Firefox extension file removed");
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to remove {browser} extension {extensionId}", ex);
        }

        return false;
    }

    public bool DirectoryExists(string path) => Directory.Exists(path);
    public bool FileExists(string path) => File.Exists(path);

    public IReadOnlyList<string> GetDirectoryFiles(string path)
    {
        if (!Directory.Exists(path)) return Array.Empty<string>();
        try
        {
            return Directory.GetFiles(path, "*.*", SearchOption.AllDirectories);
        }
        catch
        {
            return Directory.GetFiles(path, "*.*", SearchOption.TopDirectoryOnly);
        }
    }

    public IReadOnlyList<FileSystemEntryInfo> GetFilesRecursively(string path, CancellationToken cancellationToken = default, IProgress<string>? progress = null)
        => EnumerateFilesRecursively(path, cancellationToken, progress).ToArray();

    public IEnumerable<FileSystemEntryInfo> EnumerateFilesRecursively(string path, CancellationToken cancellationToken = default, IProgress<string>? progress = null)
    {
        if (!Directory.Exists(path)) yield break;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) yield break;
        }
        catch { yield break; }

        var pending = new Stack<string>();
        pending.Push(path);
        int visited = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string current = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(current).ToArray(); }
            catch { continue; }

            foreach (string entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                FileSystemEntryInfo? discoveredFile = null;
                try
                {
                    if (++visited % 1000 == 0) progress?.Report($"Indexed {visited:N0} files and folders under {path}...");
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(entry);
                    }
                    else
                    {
                        var info = new FileInfo(entry);
                        discoveredFile = new FileSystemEntryInfo { Path = entry, SizeBytes = info.Length, LastWriteTimeUtc = info.LastWriteTimeUtc };
                    }
                }
                catch
                {
                    // Locked or inaccessible entries are left untouched.
                }
                if (discoveredFile != null) yield return discoveredFile;
            }
        }
    }

    public async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1024 * 64,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    public IReadOnlyList<string> FindDirectoriesNamed(string root, string directoryName, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var matches = new List<string>();
        if (!Directory.Exists(root)) return matches;
        var pending = new Stack<string>();
        pending.Push(root);
        int visited = 0;
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string current = pending.Pop();
            if (++visited % 200 == 0) progress?.Report($"Searching for {directoryName}: checked {visited:N0} folders...");
            IEnumerable<string> directories;
            try { directories = Directory.EnumerateDirectories(current).ToArray(); }
            catch { continue; }

            foreach (string directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                    string name = Path.GetFileName(directory);
                    if (string.Equals(name, directoryName, StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(directory);
                        continue;
                    }
                    if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)) continue;
                    pending.Push(directory);
                }
                catch { }
            }
        }
        return matches;
    }

    public bool RemoveEmptyDirectories(string root, CancellationToken cancellationToken = default, IProgress<string>? progress = null)
    {
        if (!Directory.Exists(root)) return true;
        int visited = 0;
        bool RemoveTree(string directory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++visited % 200 == 0) progress?.Report($"Removing empty folders under {root}...");
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
            foreach (string child in Directory.EnumerateDirectories(directory).ToArray())
            {
                try { RemoveTree(child); }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
            if (!Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory, recursive: false);
            return !Directory.Exists(directory) || !Directory.EnumerateFileSystemEntries(directory).Any();
        }
        try
        {
            return RemoveTree(root);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Could not remove empty directories under '{root}': {ex.Message}");
            return false;
        }
    }

    public long GetRecycleBinSize()
    {
        ulong total = 0;
        foreach (string drive in DriveInfo.GetDrives().Where(d => d.IsReady).Select(d => d.RootDirectory.FullName))
        {
            try
            {
                var info = new RecycleBinInfo { Size = (uint)Marshal.SizeOf<RecycleBinInfo>() };
                if (SHQueryRecycleBin(drive, ref info) == 0)
                    total = ulong.MaxValue - total < info.SizeBytes ? ulong.MaxValue : total + info.SizeBytes;
            }
            catch { }
        }
        return total > long.MaxValue ? long.MaxValue : (long)total;
    }

    public bool DeleteFileForCleanup(string path)
    {
        if (!File.Exists(path)) return true;
        try
        {
            File.Delete(path);
            _logger.LogAudit("CleanupDeleteFile", path, "Success", "Deleted known temporary/cache file");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Could not delete cleanup file '{path}': {ex.Message}");
            _logger.LogAudit("CleanupDeleteFile", path, "Failed", ex.Message);
            return false;
        }
    }

    public bool EmptyRecycleBin()
    {
        const uint noConfirmation = 0x00000001;
        const uint noProgressUi = 0x00000002;
        const uint noSound = 0x00000004;
        int result = SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgressUi | noSound);
        bool succeeded = result == 0;
        _logger.LogAudit("EmptyRecycleBin", "All drives", succeeded ? "Success" : "Failed", $"Shell result: 0x{result:X8}");
        return succeeded;
    }

    public bool DeleteDirectorySafely(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return true;

        // Safety check against deleting root or Windows system directories
        string fullPath = Path.GetFullPath(path).TrimEnd('\\');
        foreach (var sysDir in Constants.ProtectedSystemDirectories)
        {
            if (string.Equals(fullPath, sysDir, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"CRITICAL SAFETY VIOLATION: Attempted to delete protected directory '{fullPath}'");
            }
        }

        _logger.LogInfo($"Deleting directory: {fullPath}...");

        try
        {
            // Clear readonly attributes recursively
            var dir = new DirectoryInfo(fullPath);
            SetAttributesNormal(dir);

            dir.Delete(recursive: true);
            _logger.LogAudit("DeleteDirectorySafely", fullPath, "Success", "Directory deleted recursively");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to delete directory '{fullPath}'", ex);
            return false;
        }
    }

    private void SetAttributesNormal(DirectoryInfo dir)
    {
        dir.Attributes = FileAttributes.Normal;
        foreach (var subDir in dir.GetDirectories())
        {
            try { SetAttributesNormal(subDir); } catch { }
        }
        foreach (var file in dir.GetFiles())
        {
            try { file.Attributes = FileAttributes.Normal; } catch { }
        }
    }

    public bool DeleteFileSafely(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return true;

        try
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            _logger.LogAudit("DeleteFileSafely", path, "Success", "File deleted");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to delete file '{path}'", ex);
            return false;
        }
    }

    public IReadOnlyList<string> GetStartMenuShortcuts()
    {
        var shortcuts = new List<string>();
        string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        string userProg = Environment.GetFolderPath(Environment.SpecialFolder.Programs);

        void Scan(string dir)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (var file in Directory.GetFiles(dir, "*Cold Turkey*.lnk", SearchOption.AllDirectories))
                {
                    shortcuts.Add(file);
                }
            }
            catch { }
        }

        Scan(progData);
        Scan(userProg);

        return shortcuts;
    }

    public bool DeleteStartMenuShortcut(string path)
    {
        return DeleteFileSafely(path);
    }

    public bool RunUninstaller(string uninstallerPath, string arguments, int timeoutMs = 30000)
    {
        _logger.LogInfo($"Executing official uninstaller: {uninstallerPath} {arguments}...");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = uninstallerPath,
                Arguments = arguments,
                UseShellExecute = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                bool exited = proc.WaitForExit(timeoutMs);
                _logger.LogAudit("RunUninstaller", uninstallerPath, exited ? "Finished" : "TimedOut", $"ExitCode: {(exited ? proc.ExitCode.ToString() : "N/A")}");
                return exited && proc.ExitCode == 0;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError($"Running uninstaller failed: {uninstallerPath}", ex);
        }

        return false;
    }
}

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Abstractions;

public interface ISystemOperations
{
    // System environment
    bool IsRunningAsAdministrator();
    string GetOSVersionInfo();

    // Process operations
    IReadOnlyList<ProcessInfo> GetRunningProcesses();
    bool TerminateProcess(int pid, int timeoutMs = 5000);

    // Service operations
    IReadOnlyList<ServiceInfo> GetServices();
    bool DisableService(string serviceName);
    bool StopService(string serviceName, int timeoutMs = 10000);
    bool DeleteService(string serviceName);

    // Scheduled task operations
    IReadOnlyList<TaskInfo> GetScheduledTasks();
    bool DisableScheduledTask(string taskPath, string taskName);
    bool DeleteScheduledTask(string taskPath, string taskName);

    // Registry persistence operations
    IReadOnlyList<RegistryRunEntry> GetRunRegistryEntries();
    bool DeleteRunRegistryEntry(bool isLocalMachine, string valueName);

    // Browser components operations
    IReadOnlyList<NativeHostEntry> GetNativeMessagingHosts();
    bool DeleteNativeMessagingHost(string browser, bool isLocalMachine, string hostName);
    IReadOnlyList<ExtensionInfo> GetBrowserExtensions();
    bool RemoveBrowserExtension(string browser, string profilePath, string extensionId);

    // File & directory operations
    bool DirectoryExists(string path);
    bool FileExists(string path);
    IReadOnlyList<string> GetDirectoryFiles(string path);
    IReadOnlyList<FileSystemEntryInfo> GetFilesRecursively(string path, CancellationToken cancellationToken = default, IProgress<string>? progress = null);
    IEnumerable<FileSystemEntryInfo> EnumerateFilesRecursively(string path, CancellationToken cancellationToken = default, IProgress<string>? progress = null);
    Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken = default);
    IReadOnlyList<string> FindDirectoriesNamed(string root, string directoryName, IProgress<string>? progress = null, CancellationToken cancellationToken = default);
    bool RemoveEmptyDirectories(string root, CancellationToken cancellationToken = default, IProgress<string>? progress = null);
    long GetRecycleBinSize();
    bool DeleteFileForCleanup(string path);
    bool EmptyRecycleBin();
    bool DeleteDirectorySafely(string path);
    bool DeleteFileSafely(string path);
    IReadOnlyList<string> GetStartMenuShortcuts();
    bool DeleteStartMenuShortcut(string path);
    bool RunUninstaller(string uninstallerPath, string arguments, int timeoutMs = 30000);
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Tests;

public class MockSystemOperations : ISystemOperations
{
    public bool IsAdmin { get; set; } = true;
    public string OSVersion { get; set; } = "Microsoft Windows 11 Pro 64-bit";

    public List<ProcessInfo> Processes { get; set; } = new();
    public List<ServiceInfo> Services { get; set; } = new();
    public List<TaskInfo> Tasks { get; set; } = new();
    public List<RegistryRunEntry> RunEntries { get; set; } = new();
    public List<NativeHostEntry> NativeHosts { get; set; } = new();
    public List<ExtensionInfo> Extensions { get; set; } = new();
    public Dictionary<string, List<string>> DirectoriesWithFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> FileHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Shortcuts { get; set; } = new();

    public List<string> TerminatedPids { get; } = new();
    public List<string> DisabledServices { get; } = new();
    public List<string> StoppedServices { get; } = new();
    public List<string> DeletedServices { get; } = new();
    public List<string> DisabledTasks { get; } = new();
    public List<string> DeletedTasks { get; } = new();
    public List<string> DeletedDirectories { get; } = new();
    public List<string> DeletedRunKeys { get; } = new();
    public List<string> DeletedNativeHosts { get; } = new();
    public List<string> DeletedExtensions { get; } = new();
    public List<string> CleanupDeletedFiles { get; } = new();
    public bool RecycleBinEmptied { get; private set; }
    public long RecycleBinSizeBytes { get; set; }

    public bool IsRunningAsAdministrator() => IsAdmin;
    public string GetOSVersionInfo() => OSVersion;

    public IReadOnlyList<ProcessInfo> GetRunningProcesses() => Processes;
    public bool TerminateProcess(int pid, int timeoutMs = 5000)
    {
        TerminatedPids.Add(pid.ToString());
        Processes.RemoveAll(p => p.Pid == pid);
        return true;
    }

    public IReadOnlyList<ServiceInfo> GetServices() => Services;
    public bool DisableService(string serviceName)
    {
        DisabledServices.Add(serviceName);
        var s = Services.FirstOrDefault(x => x.ServiceName == serviceName);
        if (s != null) s.StartupType = "Disabled";
        return true;
    }
    public bool StopService(string serviceName, int timeoutMs = 10000)
    {
        StoppedServices.Add(serviceName);
        var s = Services.FirstOrDefault(x => x.ServiceName == serviceName);
        if (s != null) s.CurrentState = "Stopped";
        return true;
    }
    public bool DeleteService(string serviceName)
    {
        DeletedServices.Add(serviceName);
        Services.RemoveAll(x => x.ServiceName == serviceName);
        return true;
    }

    public IReadOnlyList<TaskInfo> GetScheduledTasks() => Tasks;
    public bool DisableScheduledTask(string taskPath, string taskName)
    {
        DisabledTasks.Add(taskPath);
        var t = Tasks.FirstOrDefault(x => x.TaskPath == taskPath);
        if (t != null) t.CurrentState = "Disabled";
        return true;
    }
    public bool DeleteScheduledTask(string taskPath, string taskName)
    {
        DeletedTasks.Add(taskPath);
        Tasks.RemoveAll(x => x.TaskPath == taskPath);
        return true;
    }

    public IReadOnlyList<RegistryRunEntry> GetRunRegistryEntries() => RunEntries;
    public bool DeleteRunRegistryEntry(bool isLocalMachine, string valueName)
    {
        DeletedRunKeys.Add(valueName);
        RunEntries.RemoveAll(r => r.ValueName == valueName);
        return true;
    }

    public IReadOnlyList<NativeHostEntry> GetNativeMessagingHosts() => NativeHosts;
    public bool DeleteNativeMessagingHost(string browser, bool isLocalMachine, string hostName)
    {
        DeletedNativeHosts.Add($"{browser}:{hostName}");
        NativeHosts.RemoveAll(h => h.Browser == browser && h.HostName == hostName);
        return true;
    }

    public IReadOnlyList<ExtensionInfo> GetBrowserExtensions() => Extensions;
    public bool RemoveBrowserExtension(string browser, string profilePath, string extensionId)
    {
        DeletedExtensions.Add($"{browser}:{extensionId}");
        Extensions.RemoveAll(e => e.Browser == browser && e.ExtensionId == extensionId);
        return true;
    }

    public bool DirectoryExists(string path) => DirectoriesWithFiles.ContainsKey(path);
    public bool FileExists(string path) => DirectoriesWithFiles.Values.Any(fList => fList.Contains(path));
    public IReadOnlyList<string> GetDirectoryFiles(string path)
    {
        if (DirectoriesWithFiles.TryGetValue(path, out var list))
            return list;
        return Array.Empty<string>();
    }

    public IReadOnlyList<FileSystemEntryInfo> GetFilesRecursively(string path, CancellationToken cancellationToken = default, IProgress<string>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return DirectoriesWithFiles.TryGetValue(path, out var files)
            ? files.Select(file => new FileSystemEntryInfo { Path = file, SizeBytes = 1024, LastWriteTimeUtc = DateTime.UtcNow.AddDays(-60) }).ToArray()
            : Array.Empty<FileSystemEntryInfo>();
    }
    public IEnumerable<FileSystemEntryInfo> EnumerateFilesRecursively(string path, CancellationToken cancellationToken = default, IProgress<string>? progress = null)
    {
        foreach (var file in GetFilesRecursively(path, cancellationToken, progress)) yield return file;
    }
    public Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(FileHashes.TryGetValue(path, out var hash) ? hash : path.GetHashCode(StringComparison.Ordinal).ToString("X8"));
    }

    public List<string> FoundDirectories { get; } = new();
    public IReadOnlyList<string> FindDirectoriesNamed(string root, string directoryName, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return FoundDirectories.Where(path =>
            string.Equals(System.IO.Path.GetFileName(path), directoryName, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(root) || path.StartsWith(root, StringComparison.OrdinalIgnoreCase))).ToArray();
    }
    public bool RemoveEmptyDirectories(string root, CancellationToken cancellationToken = default, IProgress<string>? progress = null) { cancellationToken.ThrowIfCancellationRequested(); DeletedDirectories.Add(root); return true; }

    public long GetRecycleBinSize() => RecycleBinSizeBytes;
    public bool DeleteFileForCleanup(string path) { CleanupDeletedFiles.Add(path); return true; }
    public bool EmptyRecycleBin() { RecycleBinEmptied = true; return true; }

    public bool DeleteDirectorySafely(string path)
    {
        DeletedDirectories.Add(path);
        DirectoriesWithFiles.Remove(path);
        return true;
    }

    public bool DeleteFileSafely(string path) => true;
    public IReadOnlyList<string> GetStartMenuShortcuts() => Shortcuts;
    public bool DeleteStartMenuShortcut(string path)
    {
        Shortcuts.Remove(path);
        return true;
    }

    public bool RunUninstaller(string uninstallerPath, string arguments, int timeoutMs = 30000) => true;
}

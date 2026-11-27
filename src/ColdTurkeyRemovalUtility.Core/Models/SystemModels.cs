using System;
using System.Collections.Generic;

namespace ColdTurkeyRemovalUtility.Core.Models;

public class ProcessInfo
{
    public int Pid { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public string CommandLine { get; set; } = string.Empty;
    public DateTime? StartTime { get; set; }
    public int ParentPid { get; set; }
}

public class ServiceInfo
{
    public string ServiceName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string BinaryPath { get; set; } = string.Empty;
    public string StartupType { get; set; } = string.Empty;
    public string CurrentState { get; set; } = string.Empty;
    public string ServiceAccount { get; set; } = string.Empty;
    public List<string> Dependencies { get; set; } = new();
    public string FailureActions { get; set; } = string.Empty;
}

public class TaskInfo
{
    public string TaskName { get; set; } = string.Empty;
    public string TaskPath { get; set; } = string.Empty;
    public string ActionExecute { get; set; } = string.Empty;
    public string ActionArguments { get; set; } = string.Empty;
    public string CurrentState { get; set; } = string.Empty;
    public string Triggers { get; set; } = string.Empty;
    public DateTime? LastRunTime { get; set; }
}

public class RegistryRunEntry
{
    public bool IsLocalMachine { get; set; }
    public string ValueName { get; set; } = string.Empty;
    public string ValueData { get; set; } = string.Empty;
    public string RegistryPath { get; set; } = string.Empty;
}

public class NativeHostEntry
{
    public string Browser { get; set; } = string.Empty; // Chrome, Edge, Firefox
    public bool IsLocalMachine { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string ManifestPath { get; set; } = string.Empty;
    public string BinaryPathFromManifest { get; set; } = string.Empty;
    public string RegistryKeyPath { get; set; } = string.Empty;
}

public class ExtensionInfo
{
    public string Browser { get; set; } = string.Empty; // Chrome, Edge, Firefox
    public string ExtensionId { get; set; } = string.Empty;
    public string ExtensionName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string ProfilePath { get; set; } = string.Empty;
    public string ExtensionDirectory { get; set; } = string.Empty;
    public List<string> ContentScripts { get; set; } = new();
}

public class RemovalProgressEventArgs : EventArgs
{
    public ExecutionPhase Phase { get; set; }
    public string PhaseDescription { get; set; } = string.Empty;
    public string CurrentItemDescription { get; set; } = string.Empty;
    public int CompletedSteps { get; set; }
    public int TotalSteps { get; set; }
    public int ProgressPercentage => TotalSteps > 0 ? (int)Math.Min(100, Math.Round((double)CompletedSteps / TotalSteps * 100)) : 0;
    public bool IsSuccess { get; set; } = true;
    public string? LogMessage { get; set; }
}

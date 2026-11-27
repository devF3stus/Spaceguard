using System;
using System.Collections.Generic;
using System.Linq;

namespace ColdTurkeyRemovalUtility.Core.Models;

public class DetectionResult
{
    public bool IsInstalled => Components.Any(c => c.IsEligibleForRemoval) || !string.IsNullOrEmpty(PrimaryInstallationDirectory);
    public string? PrimaryInstallationDirectory { get; set; }
    public List<string> InstallationDirectories { get; set; } = new();
    public List<VerifiedComponent> Components { get; set; } = new();
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;

    public int ProcessCount => Components.Count(c => c.Type == ComponentType.Process && c.IsEligibleForRemoval);
    public int ServiceCount => Components.Count(c => c.Type == ComponentType.Service && c.IsEligibleForRemoval);
    public int TaskCount => Components.Count(c => c.Type == ComponentType.ScheduledTask && c.IsEligibleForRemoval);
    public int BrowserComponentCount => Components.Count(c => (c.Type == ComponentType.BrowserNativeHost || c.Type == ComponentType.BrowserExtension) && c.IsEligibleForRemoval);
    public int PersistenceCount => Components.Count(c => (c.Type == ComponentType.PersistenceRegistry || c.Type == ComponentType.StartMenuShortcut) && c.IsEligibleForRemoval);
    public int DirectoryCount => Components.Count(c => (c.Type == ComponentType.InstallationDirectory || c.Type == ComponentType.ProgramDataDirectory) && c.IsEligibleForRemoval);

    public int TotalEligibleItems => Components.Count(c => c.IsEligibleForRemoval);
    public int TotalUnverifiedItems => Components.Count(c => !c.IsEligibleForRemoval);
}

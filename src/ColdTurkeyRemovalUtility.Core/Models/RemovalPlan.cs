using System.Collections.Generic;
using System.Linq;

namespace ColdTurkeyRemovalUtility.Core.Models;

public enum ExecutionPhase
{
    PrepareAndFreezePersistence,
    DisableScheduledTasks,
    DisableServices,
    StopProcessesAndServices,
    RemoveScheduledTasks,
    RemoveServices,
    RemovePersistenceAndBrowser,
    RemoveFilesAndDirectories,
    RescanForWatchdogs,
    FinalVerification
}

public class RemovalPlan
{
    public List<VerifiedComponent> TasksToDisable { get; set; } = new();
    public List<VerifiedComponent> ServicesToDisable { get; set; } = new();
    public List<VerifiedComponent> ProcessesToStop { get; set; } = new();
    public List<VerifiedComponent> ServicesToStop { get; set; } = new();
    public List<VerifiedComponent> TasksToRemove { get; set; } = new();
    public List<VerifiedComponent> ServicesToRemove { get; set; } = new();
    public List<VerifiedComponent> BrowserComponentsToRemove { get; set; } = new();
    public List<VerifiedComponent> PersistenceToRemove { get; set; } = new();
    public List<VerifiedComponent> DirectoriesToRemove { get; set; } = new();
    public List<VerifiedComponent> SkippedComponents { get; set; } = new();

    public int TotalSteps =>
        TasksToDisable.Count +
        ServicesToDisable.Count +
        ProcessesToStop.Count +
        ServicesToStop.Count +
        TasksToRemove.Count +
        ServicesToRemove.Count +
        BrowserComponentsToRemove.Count +
        PersistenceToRemove.Count +
        DirectoriesToRemove.Count;

    public IEnumerable<VerifiedComponent> AllEligibleComponents =>
        TasksToDisable.Concat(ServicesToDisable)
            .Concat(ProcessesToStop)
            .Concat(ServicesToStop)
            .Concat(TasksToRemove)
            .Concat(ServicesToRemove)
            .Concat(BrowserComponentsToRemove)
            .Concat(PersistenceToRemove)
            .Concat(DirectoriesToRemove)
            .DistinctBy(c => c.Id);
}

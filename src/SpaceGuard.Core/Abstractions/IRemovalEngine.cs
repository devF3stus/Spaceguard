using System;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Abstractions;

public interface IRemovalEngine
{
    RemovalPlan CreatePlan(DetectionResult detectionResult);
    Task<bool> ExecutePlanAsync(RemovalPlan plan, bool isDryRun, IProgress<RemovalProgressEventArgs>? progress = null, CancellationToken cancellationToken = default);
}

using System;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Features;

/// <summary>A selectable SpaceGuard capability with its own scan and action pipeline.</summary>
public interface ISpaceGuardFeature
{
    string Id { get; }
    string Name { get; }
    string Description { get; }
    Task<DetectionResult> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default);
    RemovalPlan CreatePlan(DetectionResult detectionResult);
    Task<bool> ExecutePlanAsync(RemovalPlan plan, bool isDryRun, IProgress<RemovalProgressEventArgs>? progress = null, CancellationToken cancellationToken = default);
    Task<VerificationReport> VerifyAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

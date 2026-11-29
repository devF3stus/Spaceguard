using System;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Features;

/// <summary>Adapts the established Cold Turkey pipeline to the feature interface.</summary>
public sealed class ColdTurkeyFeature : ISpaceGuardFeature
{
    private readonly IDetectionEngine _detection;
    private readonly IRemovalEngine _removal;
    private readonly IVerificationEngine _verification;

    public ColdTurkeyFeature(IDetectionEngine detection, IRemovalEngine removal, IVerificationEngine verification)
    {
        _detection = detection;
        _removal = removal;
        _verification = verification;
    }

    public string Id => "cold-turkey-removal";
    public string Name => "Cold Turkey Blocker";
    public string Description => "Scan, review, and remove verified Cold Turkey components.";

    public Task<DetectionResult> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
        _detection.ScanAsync(progress, cancellationToken);

    public RemovalPlan CreatePlan(DetectionResult detectionResult) => _removal.CreatePlan(detectionResult);

    public Task<bool> ExecutePlanAsync(RemovalPlan plan, bool isDryRun, IProgress<RemovalProgressEventArgs>? progress = null, CancellationToken cancellationToken = default) =>
        _removal.ExecutePlanAsync(plan, isDryRun, progress, cancellationToken);

    public Task<VerificationReport> VerifyAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default) =>
        _verification.VerifyAsync(progress, cancellationToken);
}

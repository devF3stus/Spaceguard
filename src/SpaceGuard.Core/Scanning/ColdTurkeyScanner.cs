using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Abstractions;
using SpaceGuard.Core.Models;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Scanning;

/// <summary>
/// Wraps the verified high-confidence Cold Turkey Blocker detection/removal/verification pipeline
/// onto the unified <see cref="IScanner"/> contract.
/// </summary>
public sealed class ColdTurkeyScanner : IScanner
{
    private const string ComponentIdMetaKey = "ComponentId";

    private readonly IDetectionEngine _detectionEngine;
    private readonly IRemovalEngine _removalEngine;
    private readonly IVerificationEngine _verificationEngine;
    private readonly ILoggerService _logger;
    private DetectionResult? _lastDetection;

    public ColdTurkeyScanner(
        IDetectionEngine detectionEngine,
        IRemovalEngine removalEngine,
        IVerificationEngine verificationEngine,
        ILoggerService logger)
    {
        _detectionEngine = detectionEngine ?? throw new ArgumentNullException(nameof(detectionEngine));
        _removalEngine = removalEngine ?? throw new ArgumentNullException(nameof(removalEngine));
        _verificationEngine = verificationEngine ?? throw new ArgumentNullException(nameof(verificationEngine));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Id => "cold-turkey";
    public string Name => "Cold Turkey Blocker";
    public string Subtitle => "Verified high-confidence removal · Services, tasks, processes, browser hooks & files";
    public string Description => "Inspect verified Cold Turkey Blocker components. Only high-confidence matches are selectable; Windows system services and files are structurally protected.";
    public string EstimatedDuration => "~10–20 sec";
    public ScanRiskBadge RiskBadge => ScanRiskBadge.High;
    public bool ShowWindowsSafetyBanner => true;
    public bool RequiresRootSelection => false;

    public DetectionResult? LastDetectionResult => _lastDetection;

    public async IAsyncEnumerable<CleanupItem> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stringProgress = new Progress<string>(msg =>
            progress?.Report(new ScanProgress { StatusText = msg }));

        DetectionResult result = await _detectionEngine.ScanAsync(stringProgress, cancellationToken).ConfigureAwait(false);
        _lastDetection = result;

        int count = 0;
        long bytesFound = 0;

        foreach (VerifiedComponent comp in result.Components)
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool eligible = comp.IsEligibleForRemoval;
            if (!eligible && !request.IncludeProtectedItems)
                continue;

            bool isDirectory = comp.Type is ComponentType.InstallationDirectory or ComponentType.ProgramDataDirectory;
            long sizeBytes = 0;
            int fileCount = 0;

            if (isDirectory && Directory.Exists(comp.Path))
            {
                DirectoryStats stats = SafeFileEnumerator.MeasureDirectory(comp.Path, cancellationToken);
                sizeBytes = stats.SizeBytes;
                fileCount = stats.FileCount;
            }
            else if (comp.Type == ComponentType.StartMenuShortcut && File.Exists(comp.Path))
            {
                try
                {
                    sizeBytes = new FileInfo(comp.Path).Length;
                    fileCount = 1;
                }
                catch { }
            }

            string category = MapCategory(comp.Type);
            string itemPath = !string.IsNullOrWhiteSpace(comp.Path) ? comp.Path : $"{comp.Type}:{comp.Id}";
            string evidenceText = comp.Evidence.Count > 0 ? $" Verified: {string.Join("; ", comp.Evidence)}" : string.Empty;
            string reason = eligible
                ? $"{comp.Confidence} confidence match.{evidenceText} ({comp.Details})"
                : comp.ErrorMessage ?? "Ownership could not be verified with HIGH confidence; protected from removal.";

            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Scanner"] = Id,
                [ComponentIdMetaKey] = comp.Id,
                ["ComponentType"] = comp.Type.ToString()
            };

            count++;
            bytesFound = StorageMetrics.AddSaturated(bytesFound, sizeBytes);

            yield return new CleanupItem
            {
                Id = CleanupItem.BuildId(category, $"{comp.Type}:{comp.Id}:{itemPath}"),
                Name = comp.Name,
                Path = itemPath,
                SizeBytes = sizeBytes,
                IsDirectory = isDirectory,
                Category = category,
                Tier = eligible ? SafetyTier.Caution : SafetyTier.Protected,
                Reason = reason.Trim(),
                FileCount = fileCount,
                LastModifiedUtc = DateTime.UtcNow,
                Metadata = meta
            };
        }

        progress?.Report(new ScanProgress
        {
            StatusText = $"Cold Turkey scan complete · {count:N0} component(s) found",
            ItemsFound = count,
            BytesFound = bytesFound,
            PercentComplete = 100
        });
    }

    public async Task<SafeDeleteBatchResult> ExecuteRemovalForSelectedAsync(
        PreDeletePlan plan,
        bool isDryRun,
        IProgress<SafeDeleteProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (_lastDetection == null)
        {
            return new SafeDeleteBatchResult(Array.Empty<SafeDeleteItemResult>(), 0, 0, 0, 0, 0, 0);
        }

        var selectedIds = plan.ItemsToRecycle
            .Select(i => i.Metadata != null && i.Metadata.TryGetValue(ComponentIdMetaKey, out string? id) ? id : null)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var selectedComponents = _lastDetection.Components
            .Where(c => c.IsEligibleForRemoval && selectedIds.Contains(c.Id))
            .ToList();

        var filteredDetection = new DetectionResult
        {
            PrimaryInstallationDirectory = _lastDetection.PrimaryInstallationDirectory,
            InstallationDirectories = _lastDetection.InstallationDirectories,
            Components = selectedComponents
        };

        RemovalPlan removalPlan = _removalEngine.CreatePlan(filteredDetection);

        var remProgress = new Progress<RemovalProgressEventArgs>(e =>
        {
            progress?.Report(new SafeDeleteProgress(e.CompletedSteps, Math.Max(1, e.TotalSteps), e.CurrentItemDescription, 0));
        });

        _logger.LogAudit("ColdTurkeyRemovalStarted", "Cold Turkey Blocker", isDryRun ? "DryRun" : "Live", $"SelectedComponents={selectedComponents.Count}");
        await _removalEngine.ExecutePlanAsync(removalPlan, isDryRun, remProgress, cancellationToken).ConfigureAwait(false);

        if (!isDryRun)
        {
            await _verificationEngine.VerifyAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var itemResults = new List<SafeDeleteItemResult>(plan.ItemsToRecycle.Count);
        long movedBytes = 0;
        int succeededCount = 0;
        int failedCount = 0;

        foreach (CleanupItem item in plan.ItemsToRecycle)
        {
            string? compId = item.Metadata != null && item.Metadata.TryGetValue(ComponentIdMetaKey, out string? id) ? id : null;
            VerifiedComponent? comp = selectedComponents.FirstOrDefault(c => string.Equals(c.Id, compId, StringComparison.OrdinalIgnoreCase));

            bool ok = isDryRun || comp == null || comp.Status is ComponentStatus.Removed or ComponentStatus.Stopped or ComponentStatus.Disabled or ComponentStatus.Queued;
            SafeDeleteOutcome outcome = isDryRun
                ? SafeDeleteOutcome.DryRunSimulated
                : ok ? SafeDeleteOutcome.Recycled : SafeDeleteOutcome.Failed;

            long size = StorageMetrics.SumEffectiveSize(item);
            if (ok)
            {
                succeededCount++;
                movedBytes = StorageMetrics.AddSaturated(movedBytes, size);
            }
            else
            {
                failedCount++;
            }

            string msg = isDryRun
                ? $"Dry run: would remove Cold Turkey component '{item.Name}'."
                : ok
                    ? $"Removed Cold Turkey component '{item.Name}' (Status: {comp?.Status})."
                    : comp?.ErrorMessage ?? $"Failed to remove '{item.Name}'.";

            _logger.LogAudit("ColdTurkeyComponent", item.Path, outcome.ToString(), $"Category={item.Category} | SizeBytes={size}");
            itemResults.Add(new SafeDeleteItemResult(item.Path, item.Category, item.Tier, outcome, ok ? size : 0, 0, msg));
        }

        return new SafeDeleteBatchResult(
            itemResults,
            MovedToRecycleBinBytes: movedBytes,
            SpaceActuallyFreedBytes: 0,
            RecycledCount: succeededCount,
            FailedCount: failedCount,
            RefusedCount: 0,
            SkippedCount: 0);
    }

    private static string MapCategory(ComponentType type) => type switch
    {
        ComponentType.Service => "Cold Turkey · Services",
        ComponentType.ScheduledTask => "Cold Turkey · Scheduled Tasks",
        ComponentType.Process => "Cold Turkey · Processes",
        ComponentType.BrowserNativeHost or ComponentType.BrowserExtension => "Cold Turkey · Browser Components",
        ComponentType.PersistenceRegistry or ComponentType.StartMenuShortcut => "Cold Turkey · Persistence",
        _ => "Cold Turkey · Directories"
    };
}

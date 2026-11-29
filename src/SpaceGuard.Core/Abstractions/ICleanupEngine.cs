using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Abstractions;

public interface ICleanupEngine
{
    Task<CleanupScanResult> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default);
    Task<CleanupScanResult> ScanDeepAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default);
    Task<CleanupExecutionResult> CleanAsync(IEnumerable<CleanupTarget> targets, bool dryRun, IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

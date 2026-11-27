using System;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Abstractions;

public interface IDetectionEngine
{
    Task<DetectionResult> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

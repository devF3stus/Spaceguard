using System;
using System.Threading;
using System.Threading.Tasks;
using ColdTurkeyRemovalUtility.Core.Models;

namespace ColdTurkeyRemovalUtility.Core.Abstractions;

public interface IDetectionEngine
{
    Task<DetectionResult> ScanAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

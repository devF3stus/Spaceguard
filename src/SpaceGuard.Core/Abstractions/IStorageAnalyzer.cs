using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Abstractions;

public interface IStorageAnalyzer
{
    Task<StorageScanResult> AnalyzeAsync(IEnumerable<string> roots, IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

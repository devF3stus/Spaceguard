using System;
using System.Threading;
using System.Threading.Tasks;
using ColdTurkeyRemovalUtility.Core.Models;

namespace ColdTurkeyRemovalUtility.Core.Abstractions;

public interface IVerificationEngine
{
    Task<VerificationReport> VerifyAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

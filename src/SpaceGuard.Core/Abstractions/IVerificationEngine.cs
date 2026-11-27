using System;
using System.Threading;
using System.Threading.Tasks;
using SpaceGuard.Core.Models;

namespace SpaceGuard.Core.Abstractions;

public interface IVerificationEngine
{
    Task<VerificationReport> VerifyAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

using System;
using System.Collections.Generic;

namespace SpaceGuard.Core.Scanning;

/// <summary>Central registry of available <see cref="IScanner"/> implementations.</summary>
public sealed class ScannerRegistry
{
    private readonly Dictionary<string, IScanner> _byId;

    public ScannerRegistry(IEnumerable<IScanner> scanners)
    {
        ArgumentNullException.ThrowIfNull(scanners);

        var ordered = new List<IScanner>();
        _byId = new Dictionary<string, IScanner>(StringComparer.OrdinalIgnoreCase);

        foreach (IScanner scanner in scanners)
        {
            ArgumentNullException.ThrowIfNull(scanner);
            if (string.IsNullOrWhiteSpace(scanner.Id))
                throw new ArgumentException("Scanner Id must not be empty.", nameof(scanners));

            if (!_byId.TryAdd(scanner.Id, scanner))
                throw new ArgumentException($"Duplicate scanner Id '{scanner.Id}'.", nameof(scanners));

            ordered.Add(scanner);
        }

        Scanners = ordered;
    }

    public IReadOnlyList<IScanner> Scanners { get; }

    public IScanner GetById(string id)
    {
        if (!TryGetById(id, out IScanner? scanner) || scanner == null)
            throw new KeyNotFoundException($"No scanner is registered with Id '{id}'.");
        return scanner;
    }

    public bool TryGetById(string id, out IScanner? scanner)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            scanner = null;
            return false;
        }

        return _byId.TryGetValue(id, out scanner);
    }
}

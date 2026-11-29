using System;
using System.Collections.Generic;
using System.Linq;

namespace SpaceGuard.Core.Features;

/// <summary>Provides the capabilities available to the desktop application.</summary>
public sealed class FeatureRegistry
{
    private readonly IReadOnlyList<ISpaceGuardFeature> _features;

    public FeatureRegistry(IEnumerable<ISpaceGuardFeature> features)
    {
        _features = features?.ToArray() ?? throw new ArgumentNullException(nameof(features));
        if (_features.Count == 0)
            throw new ArgumentException("At least one feature must be registered.", nameof(features));
        if (_features.Select(feature => feature.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != _features.Count)
            throw new ArgumentException("Feature IDs must be unique.", nameof(features));
    }

    public IReadOnlyList<ISpaceGuardFeature> Features => _features;
}

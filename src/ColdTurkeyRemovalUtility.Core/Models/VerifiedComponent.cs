using System.Collections.Generic;

namespace ColdTurkeyRemovalUtility.Core.Models;

public class VerifiedComponent
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ComponentType Type { get; set; }
    public string Path { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public List<string> Evidence { get; set; } = new();
    public ConfidenceLevel Confidence { get; set; } = ConfidenceLevel.Low;
    public ComponentStatus Status { get; set; } = ComponentStatus.Detected;
    public string? ErrorMessage { get; set; }
    public int ReappearanceCount { get; set; }

    public bool IsEligibleForRemoval => Confidence == ConfidenceLevel.High;

    public override string ToString()
    {
        return $"[{Type}] {Name} ({Confidence}) - {Status}: {Path}";
    }
}

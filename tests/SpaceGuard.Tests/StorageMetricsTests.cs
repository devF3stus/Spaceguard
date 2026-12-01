using System;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using Xunit;

namespace SpaceGuard.Tests;

public class StorageMetricsTests
{
    [Fact]
    public void Summarize_EmptyCollection_ReturnsZeroesWithoutNaN()
    {
        ScanMetricsSummary summary = StorageMetrics.Summarize(Array.Empty<CleanupItem>(), driveTotalBytes: 0);

        Assert.Equal(0, summary.TotalBytes);
        Assert.Equal(0, summary.SafeReclaimableBytes);
        Assert.Equal(0, summary.CautionBytes);
        Assert.Equal(0, summary.ProtectedBytes);
        Assert.Equal(0, summary.TotalItems);
        Assert.Empty(summary.Categories);
    }

    [Fact]
    public void Summarize_AggregatesCategoriesTiersAndPercentages()
    {
        var items = new[]
        {
            new CleanupItem { Name = "node_modules", Path = @"C:\Proj\A\node_modules", Category = "Developer", Tier = SafetyTier.Safe, SizeBytes = 300 },
            new CleanupItem { Name = ".next", Path = @"C:\Proj\A\.next", Category = "Developer", Tier = SafetyTier.Safe, SizeBytes = 200 },
            new CleanupItem { Name = "Chrome Cache", Path = @"C:\Cache\Chrome", Category = "Browser caches", Tier = SafetyTier.Safe, SizeBytes = 250 },
            new CleanupItem { Name = "setup.exe", Path = @"C:\Downloads\setup.exe", Category = "Installers", Tier = SafetyTier.Caution, SizeBytes = 150 },
            new CleanupItem { Name = "System32", Path = @"C:\Windows\System32", Category = "System", Tier = SafetyTier.Protected, SizeBytes = 100 }
        };

        ScanMetricsSummary summary = StorageMetrics.Summarize(items, driveTotalBytes: 2000);

        Assert.Equal(1000, summary.TotalBytes);
        Assert.Equal(750, summary.SafeReclaimableBytes);
        Assert.Equal(150, summary.CautionBytes);
        Assert.Equal(100, summary.ProtectedBytes);
        Assert.Equal(5, summary.TotalItems);
        Assert.Equal(3, summary.SafeItemCount);
        Assert.Equal(1, summary.CautionItemCount);
        Assert.Equal(1, summary.ProtectedItemCount);

        Assert.Equal(4, summary.Categories.Count);
        Assert.Equal("Developer", summary.Categories[0].Category);
        Assert.Equal(500, summary.Categories[0].SizeBytes);
        Assert.Equal(2, summary.Categories[0].ItemCount);
        Assert.Equal(50.0, summary.Categories[0].PercentOfScan, precision: 3);
        Assert.Equal(25.0, summary.Categories[0].PercentOfDrive!.Value, precision: 3);
    }

    [Fact]
    public void Summarize_DoesNotDoubleCountChildren_WhenParentAlreadyHasSize()
    {
        var child1 = new CleanupItem { Name = "node_modules", Path = @"C:\Proj\node_modules", Category = "Developer", Tier = SafetyTier.Safe, SizeBytes = 800 };
        var child2 = new CleanupItem { Name = ".next", Path = @"C:\Proj\.next", Category = "Developer", Tier = SafetyTier.Safe, SizeBytes = 200 };
        var parent = new CleanupItem
        {
            Name = "Proj",
            Path = @"C:\Proj",
            Category = "Developer",
            Tier = SafetyTier.Safe,
            SizeBytes = 1000,
            IsDirectory = true,
            Children = new[] { child1, child2 }
        };

        ScanMetricsSummary summary = StorageMetrics.Summarize(new[] { parent });

        Assert.Equal(1000, summary.TotalBytes);
        Assert.Equal(1, summary.TotalItems);
    }

    [Fact]
    public void Summarize_ComputesParentSizeFromChildren_WhenParentSizeIsZero()
    {
        var child1 = new CleanupItem { Name = "a.tmp", Path = @"C:\Temp\a.tmp", Category = "Temp", Tier = SafetyTier.Safe, SizeBytes = 400 };
        var child2 = new CleanupItem { Name = "b.tmp", Path = @"C:\Temp\b.tmp", Category = "Temp", Tier = SafetyTier.Safe, SizeBytes = 600 };
        var parent = new CleanupItem
        {
            Name = "Temp",
            Path = @"C:\Temp",
            Category = "Temp",
            Tier = SafetyTier.Safe,
            SizeBytes = 0,
            IsDirectory = true,
            Children = new[] { child1, child2 }
        };

        ScanMetricsSummary summary = StorageMetrics.Summarize(new[] { parent });

        Assert.Equal(1000, summary.TotalBytes);
    }

    [Fact]
    public void Summarize_SaturatesOverflowAndClampsNegativeSizes()
    {
        var items = new[]
        {
            new CleanupItem { Path = @"C:\A", Category = "Huge", Tier = SafetyTier.Caution, SizeBytes = long.MaxValue - 10 },
            new CleanupItem { Path = @"C:\B", Category = "Huge", Tier = SafetyTier.Caution, SizeBytes = 500 },
            new CleanupItem { Path = @"C:\C", Category = "Negative", Tier = SafetyTier.Safe, SizeBytes = -250 }
        };

        ScanMetricsSummary summary = StorageMetrics.Summarize(items);

        Assert.Equal(long.MaxValue, summary.TotalBytes);
        Assert.Equal(0, summary.SafeReclaimableBytes);
    }

    [Theory]
    [InlineData(0, 100, 0.0)]
    [InlineData(50, 0, 0.0)]
    [InlineData(-5, 100, 0.0)]
    [InlineData(150, 100, 100.0)]
    [InlineData(25, 200, 12.5)]
    public void ComputePercent_HandlesEdgeCasesSafely(long part, long whole, double expected)
    {
        Assert.Equal(expected, StorageMetrics.ComputePercent(part, whole), precision: 3);
    }

    [Theory]
    [InlineData(-10, "0 B")]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1048576, "1 MB")]
    [InlineData(1073741824, "1 GB")]
    [InlineData(1099511627776, "1 TB")]
    public void FormatBytes_FormatsExpectedUnits(long bytes, string expected)
    {
        Assert.Equal(expected, StorageMetrics.FormatBytes(bytes));
    }
}

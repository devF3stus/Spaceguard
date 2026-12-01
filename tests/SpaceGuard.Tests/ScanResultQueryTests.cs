using System;
using SpaceGuard.Core.Safety;
using SpaceGuard.Core.Scanning;
using Xunit;

namespace SpaceGuard.Tests;

public class ScanResultQueryTests
{
    [Fact]
    public void FilterAndSort_ExcludesProtectedByDefault_AndIncludesWhenRequested()
    {
        var items = new[]
        {
            new CleanupItem { Name = "temp.tmp", Path = @"C:\Temp\temp.tmp", Category = "Temp", Tier = SafetyTier.Safe, SizeBytes = 100 },
            new CleanupItem { Name = "System32", Path = @"C:\Windows\System32", Category = "System", Tier = SafetyTier.Protected, SizeBytes = 5000 }
        };

        var hidden = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(IncludeProtected: false));
        var shown = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(IncludeProtected: true));

        Assert.Single(hidden);
        Assert.Equal(SafetyTier.Safe, hidden[0].Tier);
        Assert.Equal(2, shown.Count);
    }

    [Fact]
    public void FilterAndSort_FiltersByCategoryTierAgeAndSearch_IncludingChildMatches()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var childNodeModules = new CleanupItem
        {
            Name = "node_modules",
            Path = @"C:\Projects\Malkia\node_modules",
            Category = "Developer",
            Owner = "Malkia",
            Tier = SafetyTier.Safe,
            SizeBytes = 8_000_000,
            IsDirectory = true,
            LastModifiedUtc = now.AddDays(-120)
        };
        var project = new CleanupItem
        {
            Name = "Malkia",
            Path = @"C:\Projects\Malkia",
            Category = "Developer",
            Owner = "Malkia",
            Tier = SafetyTier.Safe,
            IsDirectory = true,
            IsContainerOnly = true,
            LastModifiedUtc = now.AddDays(-120),
            Children = new[] { childNodeModules }
        };
        var recentInstaller = new CleanupItem
        {
            Name = "setup.exe",
            Path = @"C:\Downloads\setup.exe",
            Category = "Installers",
            Tier = SafetyTier.Caution,
            SizeBytes = 2_000_000,
            LastModifiedUtc = now.AddDays(-10)
        };

        var items = new[] { project, recentInstaller };

        var devOnly = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(CategoryFilter: "Developer"), now);
        var cautionOnly = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(TierFilter: TierFilterMode.CautionOnly), now);
        var aged90 = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(MinAgeDays: 90), now);
        var searchChild = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(SearchText: "node_modules"), now);

        Assert.Single(devOnly);
        Assert.Equal("Malkia", devOnly[0].Name);

        Assert.Single(cautionOnly);
        Assert.Equal("setup.exe", cautionOnly[0].Name);

        Assert.Single(aged90);
        Assert.Equal("Malkia", aged90[0].Name);

        Assert.Single(searchChild);
        Assert.Single(searchChild[0].Children);
    }

    [Fact]
    public void FilterAndSort_SupportsAllSortOrders()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var items = new[]
        {
            new CleanupItem { Name = "Beta", Path = @"C:\B", Category = "Temp", Tier = SafetyTier.Safe, SizeBytes = 200, LastModifiedUtc = now.AddDays(-5) },
            new CleanupItem { Name = "Alpha", Path = @"C:\A", Category = "Temp", Tier = SafetyTier.Safe, SizeBytes = 100, LastModifiedUtc = now.AddDays(-30) },
            new CleanupItem { Name = "Gamma", Path = @"C:\G", Category = "Temp", Tier = SafetyTier.Safe, SizeBytes = 300, LastModifiedUtc = now.AddDays(-1) }
        };

        var bySize = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(SortOrder: ResultSortOrder.SizeDescending), now);
        var oldest = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(SortOrder: ResultSortOrder.LastModifiedOldestFirst), now);
        var newest = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(SortOrder: ResultSortOrder.LastModifiedNewestFirst), now);
        var byName = ScanResultQuery.FilterAndSort(items, new ScanFilterOptions(SortOrder: ResultSortOrder.NameAscending), now);

        Assert.Equal("Gamma", bySize[0].Name);
        Assert.Equal("Alpha", oldest[0].Name);
        Assert.Equal("Gamma", newest[0].Name);
        Assert.Equal("Alpha", byName[0].Name);
    }

    [Fact]
    public void BuildPreDeletePlan_StripsProtectedAndContainerItems_AndDeduplicatesNestedChildren()
    {
        var parentFolder = new CleanupItem
        {
            Name = "node_modules",
            Path = @"C:\Projects\App\node_modules",
            Category = "Developer",
            Tier = SafetyTier.Safe,
            IsDirectory = true,
            SizeBytes = 1000
        };
        var nestedChild = new CleanupItem
        {
            Name = "index.js",
            Path = @"C:\Projects\App\node_modules\pkg\index.js",
            Category = "Developer",
            Tier = SafetyTier.Safe,
            IsDirectory = false,
            SizeBytes = 250
        };
        var cautionItem = new CleanupItem
        {
            Name = "setup.exe",
            Path = @"C:\Downloads\setup.exe",
            Category = "Installers",
            Tier = SafetyTier.Caution,
            SizeBytes = 500
        };
        var protectedItem = new CleanupItem
        {
            Name = "cmd.exe",
            Path = @"C:\Windows\System32\cmd.exe",
            Category = "System",
            Tier = SafetyTier.Protected,
            SizeBytes = 9999
        };
        var containerItem = new CleanupItem
        {
            Name = "App",
            Path = @"C:\Projects\App",
            Category = "Developer",
            Tier = SafetyTier.Safe,
            IsDirectory = true,
            IsContainerOnly = true,
            SizeBytes = 1000
        };

        PreDeletePlan plan = ScanResultQuery.BuildPreDeletePlan(new[]
        {
            parentFolder,
            nestedChild,
            cautionItem,
            protectedItem,
            containerItem
        });

        Assert.Equal(2, plan.TotalCount);
        Assert.Equal(1, plan.SafeCount);
        Assert.Equal(1, plan.CautionCount);
        Assert.Equal(0, plan.ProtectedCount);
        Assert.Equal(1500, plan.TotalBytes);
        Assert.Single(plan.CautionItems);
        Assert.Equal(@"C:\Downloads\setup.exe", plan.CautionItems[0].Path);
    }
}

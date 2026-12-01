using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using SpaceGuard.Core.Safety;
using Xunit;

namespace SpaceGuard.Tests;

internal sealed class FakePathSystem : IPathSystem
{
    public Dictionary<string, string?> FinalPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> UnresolvablePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ReparsePoints { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ExistingDirectories { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> InUseFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, DriveType> DriveTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, long> Sizes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? ResolveFinalPath(string path)
    {
        if (UnresolvablePaths.Contains(path))
            return null;

        if (FinalPaths.TryGetValue(path, out string? mapped))
            return mapped;

        // Check prefix mappings (simulates symlinked parent directories).
        foreach (var kvp in FinalPaths)
        {
            if (kvp.Value == null) continue;
            string prefix = kvp.Key.TrimEnd('\\') + "\\";
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string tail = path[prefix.Length..];
                return Path.Combine(kvp.Value, tail);
            }
        }

        return path;
    }

    public bool IsReparsePoint(string path) => ReparsePoints.Contains(path);
    public bool PathExists(string path) => ExistingFiles.Contains(path) || ExistingDirectories.Contains(path);
    public bool FileExists(string path) => ExistingFiles.Contains(path);
    public bool DirectoryExists(string path) => ExistingDirectories.Contains(path);

    public DriveType GetDriveType(string driveRoot)
    {
        string normalized = driveRoot.TrimEnd('\\') + "\\";
        return DriveTypes.TryGetValue(normalized, out DriveType dt) ? dt : DriveType.Fixed;
    }

    public long GetFileSize(string path) => Sizes.TryGetValue(path, out long size) ? size : 0;
    public bool IsFileInUse(string path) => InUseFiles.Contains(path);
    public long ComputeDirectorySizeSafe(string path, CancellationToken cancellationToken = default) =>
        Sizes.TryGetValue(path, out long size) ? size : 0;
}

public class PathGuardTests
{
    private static PathGuardOptions DefaultTestOptions() => new()
    {
        WindowsDirectory = @"C:\Windows",
        ProgramFilesDirectory = @"C:\Program Files",
        ProgramFilesX86Directory = @"C:\Program Files (x86)",
        ProgramDataDirectory = @"C:\ProgramData",
        UserProfileDirectory = @"C:\Users\Alice",
        AppDataRoamingDirectory = @"C:\Users\Alice\AppData\Roaming",
        AppDataLocalDirectory = @"C:\Users\Alice\AppData\Local",
        SystemDriveRoot = @"C:\"
    };

    private static PathGuard CreateGuard(FakePathSystem? fs = null, IEnumerable<string>? exclusions = null) =>
        new(fs ?? new FakePathSystem(), DefaultTestOptions(), exclusions);

    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData(@"C:\Windows\WinSxS")]
    [InlineData(@"C:\Windows\WinSxS\amd64_manifest\file.dll")]
    [InlineData(@"C:\Windows\System32\drivers")]
    [InlineData(@"C:\Windows\System32\drivers\etc\hosts")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files\App\app.exe")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"C:\Program Files (x86)\Legacy\app.dll")]
    [InlineData(@"C:\ProgramData\Microsoft")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\Scan\history")]
    [InlineData(@"C:\System Volume Information")]
    [InlineData(@"D:\System Volume Information\tracking.log")]
    [InlineData(@"C:\$Recycle.Bin")]
    [InlineData(@"D:\$Recycle.Bin\S-1-5-21\item")]
    [InlineData(@"C:\Recovery")]
    [InlineData(@"D:\Recovery\WindowsRE\winre.wim")]
    [InlineData(@"C:\Boot")]
    [InlineData(@"C:\EFI")]
    [InlineData(@"C:\pagefile.sys")]
    [InlineData(@"C:\hiberfil.sys")]
    [InlineData(@"D:\swapfile.sys")]
    public void ProtectedTrees_AreBlocked(string path)
    {
        PathGuard guard = CreateGuard();

        PathGuardResult result = guard.Check(path);

        Assert.False(result.IsAllowed);
        Assert.True(guard.IsProtected(path, out string reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"D:\")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\Alice")]
    [InlineData(@"C:\Users\Bob")]
    [InlineData(@"C:\Users\Alice\AppData")]
    [InlineData(@"C:\Users\Alice\AppData\Local")]
    [InlineData(@"C:\Users\Alice\AppData\Roaming")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Windows\Temp")]
    [InlineData(@"C:\Windows\SoftwareDistribution\Download")]
    public void ProtectedRoots_AndExceptionContainerFolders_AreBlocked(string path)
    {
        PathGuard guard = CreateGuard();

        PathGuardResult result = guard.Check(path);

        Assert.False(result.IsAllowed);
        Assert.Equal(PathGuardBlockReason.ProtectedRoot, result.BlockReason);
    }

    [Theory]
    [InlineData(@"C:\Windows\Temp\installer.tmp")]
    [InlineData(@"C:\Windows\Temp\nested\cache.log")]
    [InlineData(@"C:\Windows\SoftwareDistribution\Download\cab123.cab")]
    [InlineData(@"C:\Users\Alice\AppData\Local\Temp\build.tmp")]
    [InlineData(@"C:\Users\Alice\Projects\MyApp\node_modules")]
    [InlineData(@"C:\ProgramData\Cold Turkey")]
    public void AllowedPaths_IncludingTwoWindowsExceptions_AreAllowed(string path)
    {
        PathGuard guard = CreateGuard();

        PathGuardResult result = guard.Check(path);

        Assert.True(result.IsAllowed);
        Assert.Equal(PathGuardBlockReason.None, result.BlockReason);
    }

    [Theory]
    [InlineData(@"c:\windows\system32\kernel32.dll", false)]
    [InlineData(@"C:\WINDOWS\TEMP\LOG.TXT", true)]
    [InlineData(@"C:\Windows\", false)]
    [InlineData(@"C:\Program Files\\\", false)]
    [InlineData(@"C:\Users\Alice\", false)]
    [InlineData(@"C:\Windows\Temp\", false)]
    [InlineData(@"C:\Windows\Temp\ok.tmp\", true)]
    public void CaseDifferences_AndTrailingSlashes_AreHandledConsistently(string path, bool expectedAllowed)
    {
        PathGuard guard = CreateGuard();

        PathGuardResult result = guard.Check(path);

        Assert.Equal(expectedAllowed, result.IsAllowed);
    }

    [Theory]
    [InlineData(@"C:\Temp\..\Windows\System32\cmd.exe")]
    [InlineData(@"C:\Windows\Temp\..\..\Windows\explorer.exe")]
    [InlineData(@"C:\Projects\..\Program Files\SomeApp")]
    [InlineData(@"C:\Users\Alice\Documents\..\AppData\Local")]
    public void DotDotTraversal_IntoProtectedLocations_IsBlocked(string path)
    {
        PathGuard guard = CreateGuard();

        PathGuardResult result = guard.Check(path);

        Assert.False(result.IsAllowed);
    }

    [Fact]
    public void Junction_PointingIntoWindows_IsBlocked()
    {
        var fs = new FakePathSystem();
        fs.FinalPaths[@"C:\Projects\SafeLookingFolder\link"] = @"C:\Windows\System32";
        PathGuard guard = CreateGuard(fs);

        PathGuardResult result = guard.Check(@"C:\Projects\SafeLookingFolder\link");

        Assert.False(result.IsAllowed);
        Assert.Equal(PathGuardBlockReason.SymlinkOrJunctionToProtected, result.BlockReason);
    }

    [Fact]
    public void SymlinkedParent_PointingIntoWindows_IsBlocked()
    {
        var fs = new FakePathSystem();
        fs.FinalPaths[@"C:\Workspace\symlink_parent"] = @"C:\Windows";
        PathGuard guard = CreateGuard(fs);

        PathGuardResult result = guard.Check(@"C:\Workspace\symlink_parent\System32\drivers\etc\hosts");

        Assert.False(result.IsAllowed);
        Assert.Equal(PathGuardBlockReason.SymlinkOrJunctionToProtected, result.BlockReason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative\\folder\\file.txt")]
    [InlineData(@"\\?\C:\Temp\file.tmp")]
    [InlineData(@"\\.\PhysicalDrive0")]
    public void InvalidOrRelativeOrDevicePaths_FailClosed(string path)
    {
        PathGuard guard = CreateGuard();

        PathGuardResult result = guard.Check(path);

        Assert.False(result.IsAllowed);
        Assert.Equal(PathGuardBlockReason.InvalidOrUnresolvable, result.BlockReason);
    }

    [Fact]
    public void UnresolvablePath_FailsClosed()
    {
        var fs = new FakePathSystem();
        const string candidate = @"C:\Projects\Temp\orphan.tmp";
        fs.UnresolvablePaths.Add(candidate);
        PathGuard guard = CreateGuard(fs);

        PathGuardResult result = guard.Check(candidate);

        Assert.False(result.IsAllowed);
        Assert.Equal(PathGuardBlockReason.InvalidOrUnresolvable, result.BlockReason);
    }

    [Theory]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.CDRom)]
    [InlineData(DriveType.Unknown)]
    public void NonFixedDrives_AreBlocked(DriveType driveType)
    {
        var fs = new FakePathSystem();
        fs.DriveTypes[@"E:\"] = driveType;
        PathGuard guard = CreateGuard(fs);

        PathGuardResult result = guard.Check(@"E:\Temp\cache.bin");

        Assert.False(result.IsAllowed);
        Assert.Equal(PathGuardBlockReason.NonFixedDrive, result.BlockReason);
    }

    [Fact]
    public void UncNetworkPath_IsBlocked()
    {
        PathGuard guard = CreateGuard();

        PathGuardResult result = guard.Check(@"\\fileserver\share\temp\cache.bin");

        Assert.False(result.IsAllowed);
        Assert.Equal(PathGuardBlockReason.NonFixedDrive, result.BlockReason);
    }

    [Fact]
    public void UserExclusions_BlockExactAndNestedPaths_WithoutBlockingSiblings()
    {
        PathGuard guard = CreateGuard(exclusions: new[] { @"C:\Projects\DoNotTouch\" });

        PathGuardResult exact = guard.Check(@"C:\Projects\DoNotTouch");
        PathGuardResult nested = guard.Check(@"C:\Projects\DoNotTouch\node_modules");
        PathGuardResult sibling = guard.Check(@"C:\Projects\CanClean\node_modules");

        Assert.False(exact.IsAllowed);
        Assert.Equal(PathGuardBlockReason.UserExcluded, exact.BlockReason);
        Assert.False(nested.IsAllowed);
        Assert.Equal(PathGuardBlockReason.UserExcluded, nested.BlockReason);
        Assert.True(sibling.IsAllowed);
    }

    [Fact]
    public void RealTempNtfsJunction_PointingToWindows_IsResolvedAndBlockedByWindowsPathSystem()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"SpaceGuard_JunctionTest_{Guid.NewGuid():N}");
        string junctionPath = Path.Combine(tempRoot, "win_junction");
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        Directory.CreateDirectory(tempRoot);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionPath}\" \"{windowsDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using Process? proc = Process.Start(psi);
            proc?.WaitForExit(5000);

            if (proc?.ExitCode == 0 && Directory.Exists(junctionPath))
            {
                var guard = new PathGuard(new WindowsPathSystem());
                PathGuardResult junctionCheck = guard.Check(junctionPath);
                PathGuardResult childCheck = guard.Check(Path.Combine(junctionPath, "System32", "notepad.exe"));

                Assert.False(junctionCheck.IsAllowed);
                Assert.Equal(PathGuardBlockReason.SymlinkOrJunctionToProtected, junctionCheck.BlockReason);
                Assert.False(childCheck.IsAllowed);
                Assert.Equal(PathGuardBlockReason.SymlinkOrJunctionToProtected, childCheck.BlockReason);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(junctionPath))
                    Directory.Delete(junctionPath, recursive: false);
            }
            catch { }

            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }
}

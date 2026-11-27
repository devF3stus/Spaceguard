using System.Collections.Generic;
using System.Threading.Tasks;
using ColdTurkeyRemovalUtility.Core.Engine;
using ColdTurkeyRemovalUtility.Core.Models;
using ColdTurkeyRemovalUtility.Core.Services;
using Xunit;

namespace ColdTurkeyRemovalUtility.Tests;

public class DetectionEngineTests
{
    [Fact]
    public async Task Test_EndToEnd_Detection_Discovers_Verified_Items()
    {
        var mockOps = new MockSystemOperations();
        var logger = new LoggerService();
        var safetyVerifier = new SafetyVerifier(logger);
        var detectionEngine = new DetectionEngine(mockOps, safetyVerifier, logger);

        string installDir = @"C:\Program Files\Cold Turkey";
        mockOps.DirectoriesWithFiles[installDir] = new List<string>
        {
            $@"{installDir}\Cold Turkey Blocker.exe",
            $@"{installDir}\CTServiceInstaller.exe",
            $@"{installDir}\ServiceHub.Power.exe",
            $@"{installDir}\ServiceHub.Helper.exe"
        };

        mockOps.Processes.Add(new ProcessInfo
        {
            Pid = 100,
            Name = "ServiceHub.Helper.exe",
            ExecutablePath = $@"{installDir}\ServiceHub.Helper.exe",
            CommandLine = $@"""{installDir}\ServiceHub.Helper.exe"""
        });

        // Add unrelated process to ensure it's not detected
        mockOps.Processes.Add(new ProcessInfo
        {
            Pid = 200,
            Name = "notepad.exe",
            ExecutablePath = @"C:\Windows\System32\notepad.exe"
        });

        mockOps.Services.Add(new ServiceInfo
        {
            ServiceName = "Power_a17007",
            DisplayName = "Power_a17007",
            BinaryPath = $@"""{installDir}\ServiceHub.Power.exe""",
            CurrentState = "Running"
        });

        // Add Windows Power service to ensure it's not detected
        mockOps.Services.Add(new ServiceInfo
        {
            ServiceName = "Power",
            DisplayName = "Power",
            BinaryPath = @"C:\WINDOWS\system32\svchost.exe -k DcomLaunch -p",
            CurrentState = "Running"
        });

        var result = await detectionEngine.ScanAsync();

        Assert.True(result.IsInstalled);
        Assert.Equal(installDir, result.PrimaryInstallationDirectory);
        Assert.Equal(1, result.ProcessCount);
        Assert.Equal(1, result.ServiceCount);

        // Ensure Windows Power service was NOT counted as eligible
        Assert.DoesNotContain(result.Components, c => c.Id == "Power" && c.IsEligibleForRemoval);
    }
}

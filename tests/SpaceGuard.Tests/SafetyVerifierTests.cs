using System;
using System.Collections.Generic;
using System.IO;
using SpaceGuard.Core.Engine;
using SpaceGuard.Core.Models;
using SpaceGuard.Core.Services;
using Xunit;

namespace SpaceGuard.Tests;

public class SafetyVerifierTests
{
    private readonly SafetyVerifier _verifier;
    private readonly List<string> _verifiedInstallDirs;

    public SafetyVerifierTests()
    {
        var logger = new LoggerService(Path.Combine(Path.GetTempPath(), $"SpaceGuard.Test.{Guid.NewGuid():N}.log"));
        _verifier = new SafetyVerifier(logger);
        _verifiedInstallDirs = new List<string> { @"C:\Program Files\Cold Turkey" };
    }

    [Fact]
    public void Test_Windows_Power_Service_With_Svchost_Is_Rejected()
    {
        // Critical requirement: Unrelated Windows Power service must NEVER be identified as Cold Turkey!
        var service = new ServiceInfo
        {
            ServiceName = "Power",
            DisplayName = "Power",
            BinaryPath = @"C:\WINDOWS\system32\svchost.exe -k DcomLaunch -p",
            StartupType = "Automatic",
            CurrentState = "Running"
        };

        var result = _verifier.VerifyService(service, _verifiedInstallDirs);

        Assert.Equal(ConfidenceLevel.Low, result.Confidence);
        Assert.False(result.IsEligibleForRemoval);
        Assert.Contains("protected Windows system binary", result.ErrorMessage);
    }

    [Fact]
    public void Test_Windows_Audio_Service_Containing_Service_Is_Rejected()
    {
        var service = new ServiceInfo
        {
            ServiceName = "AudioSrv",
            DisplayName = "Windows Audio Service",
            BinaryPath = @"C:\WINDOWS\System32\svchost.exe -k LocalServiceNetworkRestricted",
            StartupType = "Automatic",
            CurrentState = "Running"
        };

        var result = _verifier.VerifyService(service, _verifiedInstallDirs);

        Assert.Equal(ConfidenceLevel.Low, result.Confidence);
        Assert.False(result.IsEligibleForRemoval);
    }

    [Fact]
    public void Test_Service_With_Random_Name_Pointing_To_ColdTurkey_Is_Identified()
    {
        // Cold Turkey dynamically creates services like Power_a17007
        var service = new ServiceInfo
        {
            ServiceName = "Power_a17007",
            DisplayName = "Power_a17007",
            BinaryPath = @"""C:\Program Files\Cold Turkey\ServiceHub.Power.exe""",
            StartupType = "Automatic",
            CurrentState = "Running"
        };

        var result = _verifier.VerifyService(service, _verifiedInstallDirs);

        Assert.Equal(ConfidenceLevel.High, result.Confidence);
        Assert.True(result.IsEligibleForRemoval);
        Assert.Contains(result.Evidence, e => e.Contains("inside verified Cold Turkey directory"));
    }

    [Fact]
    public void Test_Windows_Task_With_Power_In_Name_Is_Rejected()
    {
        var task = new TaskInfo
        {
            TaskName = "PowerGridForecastTask",
            TaskPath = @"\Microsoft\Windows\Sustainability\PowerGridForecastTask",
            ActionExecute = @"%windir%\system32\sustainability.dll",
            CurrentState = "Ready"
        };

        var result = _verifier.VerifyScheduledTask(task, _verifiedInstallDirs);

        Assert.Equal(ConfidenceLevel.Low, result.Confidence);
        Assert.False(result.IsEligibleForRemoval);
    }

    [Fact]
    public void Test_Task_With_CTServiceInstaller_Is_Identified()
    {
        var task = new TaskInfo
        {
            TaskName = "Power_a17007",
            TaskPath = @"\Power_a17007",
            ActionExecute = @"C:\Program Files\Cold Turkey\CTServiceInstaller.exe",
            CurrentState = "Ready"
        };

        var result = _verifier.VerifyScheduledTask(task, _verifiedInstallDirs);

        Assert.Equal(ConfidenceLevel.High, result.Confidence);
        Assert.True(result.IsEligibleForRemoval);
        Assert.Contains(result.Evidence, e => e.Contains("resides inside verified Cold Turkey installation directory"));
    }

    [Fact]
    public void Test_Windows_Process_CT_In_System32_Is_Rejected()
    {
        var proc = new ProcessInfo
        {
            Pid = 1234,
            Name = "CT.exe",
            ExecutablePath = @"C:\Windows\System32\CT.exe",
            CommandLine = "CT.exe"
        };

        var result = _verifier.VerifyProcess(proc, _verifiedInstallDirs);

        Assert.Equal(ConfidenceLevel.Low, result.Confidence);
        Assert.False(result.IsEligibleForRemoval);
        Assert.Contains("protected Windows directory", result.ErrorMessage);
    }

    [Fact]
    public void Test_Generic_Process_Helper_In_Other_Folder_Is_Rejected()
    {
        var proc = new ProcessInfo
        {
            Pid = 5678,
            Name = "Helper.exe",
            ExecutablePath = @"C:\Program Files\SomeOtherSoftware\Helper.exe",
            CommandLine = "Helper.exe"
        };

        var result = _verifier.VerifyProcess(proc, _verifiedInstallDirs);

        Assert.Equal(ConfidenceLevel.Low, result.Confidence);
        Assert.False(result.IsEligibleForRemoval);
    }

    [Fact]
    public void Test_Verified_ColdTurkey_Process_Is_Identified()
    {
        var proc = new ProcessInfo
        {
            Pid = 9999,
            Name = "CTMsgHostChrome.exe",
            ExecutablePath = @"C:\Program Files\Cold Turkey\CTMsgHostChrome.exe",
            CommandLine = @"""C:\Program Files\Cold Turkey\CTMsgHostChrome.exe"" chrome-extension://pganeibhckoanndahmnfggfoeofncnii/"
        };

        var result = _verifier.VerifyProcess(proc, _verifiedInstallDirs);

        Assert.Equal(ConfidenceLevel.High, result.Confidence);
        Assert.True(result.IsEligibleForRemoval);
    }

    [Fact]
    public void Test_InstallationDirectory_Requires_Multiple_Signatures()
    {
        var mockOps = new MockSystemOperations();
        string candidatePath = @"C:\Program Files\Cold Turkey";

        // Only 1 file -> Medium confidence
        mockOps.DirectoriesWithFiles[candidatePath] = new List<string>
        {
            @"C:\Program Files\Cold Turkey\Cold Turkey Blocker.exe"
        };
        var res1 = _verifier.VerifyInstallationDirectory(candidatePath, mockOps);
        Assert.Equal(ConfidenceLevel.Medium, res1.Confidence);
        Assert.False(res1.IsEligibleForRemoval);

        // 2 files -> High confidence
        mockOps.DirectoriesWithFiles[candidatePath].Add(@"C:\Program Files\Cold Turkey\CTServiceInstaller.exe");
        var res2 = _verifier.VerifyInstallationDirectory(candidatePath, mockOps);
        Assert.Equal(ConfidenceLevel.High, res2.Confidence);
        Assert.True(res2.IsEligibleForRemoval);
    }

    [Fact]
    public void Test_Browser_Hosts_Defender_Is_Never_Touched()
    {
        var host = new NativeHostEntry
        {
            Browser = "Chrome",
            HostName = "com.microsoft.defender.browser_extension.native_message_host",
            ManifestPath = @"C:\Program Files\Windows Defender\host.json",
            BinaryPathFromManifest = @"C:\Program Files\Windows Defender\host.exe"
        };

        var result = _verifier.VerifyNativeHost(host, _verifiedInstallDirs);
        Assert.Equal(ConfidenceLevel.Low, result.Confidence);
        Assert.False(result.IsEligibleForRemoval);
    }

    [Fact]
    public void Test_Browser_Host_ColdTurkey_Is_Accepted()
    {
        var host = new NativeHostEntry
        {
            Browser = "Chrome",
            HostName = "com.coldturkey.coldturkey",
            ManifestPath = @"C:\Program Files\Cold Turkey\CTMsgHostChrome.json",
            BinaryPathFromManifest = @"C:\Program Files\Cold Turkey\CTMsgHostChrome.exe"
        };

        var result = _verifier.VerifyNativeHost(host, _verifiedInstallDirs);
        Assert.Equal(ConfidenceLevel.High, result.Confidence);
        Assert.True(result.IsEligibleForRemoval);
    }

    [Fact]
    public void Test_Browser_Extension_ColdTurkey_Is_Accepted()
    {
        var ext = new ExtensionInfo
        {
            Browser = "Chrome",
            ExtensionId = "pganeibhckoanndahmnfggfoeofncnii",
            ExtensionName = "Cold Turkey",
            ContentScripts = new List<string> { "ctBackground.js", "ctContent.js" },
            ExtensionDirectory = @"C:\Users\User\AppData\Local\Google\Chrome\User Data\Default\Extensions\pganeibhckoanndahmnfggfoeofncnii"
        };

        var result = _verifier.VerifyBrowserExtension(ext);
        Assert.Equal(ConfidenceLevel.High, result.Confidence);
        Assert.True(result.IsEligibleForRemoval);
    }
}

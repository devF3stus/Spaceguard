using System;
using System.Collections.Generic;
using System.IO;
using SpaceGuard.Core.Engine;
using SpaceGuard.Core.Models;
using SpaceGuard.Core.Services;
using Xunit;

namespace SpaceGuard.Tests;

public class RemovalPlanTests
{
    private readonly RemovalEngine _removalEngine;

    public RemovalPlanTests()
    {
        var logger = new LoggerService(Path.Combine(Path.GetTempPath(), $"SpaceGuard.Test.{Guid.NewGuid():N}.log"));
        var mockOps = new MockSystemOperations();
        _removalEngine = new RemovalEngine(mockOps, logger);
    }

    [Fact]
    public void Test_RemovalPlan_PhasedOrdering_IsEnforced()
    {
        var detection = new DetectionResult();

        // 1. Task
        detection.Components.Add(new VerifiedComponent
        {
            Id = @"\Power_a17007",
            Name = "Power_a17007",
            Type = ComponentType.ScheduledTask,
            Path = @"C:\Program Files\Cold Turkey\CTServiceInstaller.exe",
            Confidence = ConfidenceLevel.High
        });

        // 2. Service
        detection.Components.Add(new VerifiedComponent
        {
            Id = "Power_a17007",
            Name = "Power_a17007",
            Type = ComponentType.Service,
            Path = @"C:\Program Files\Cold Turkey\ServiceHub.Power.exe",
            Confidence = ConfidenceLevel.High
        });

        // 3. Process
        detection.Components.Add(new VerifiedComponent
        {
            Id = "1234",
            Name = "ServiceHub.Helper",
            Type = ComponentType.Process,
            Path = @"C:\Program Files\Cold Turkey\ServiceHub.Helper.exe",
            Confidence = ConfidenceLevel.High
        });

        // 4. Directory
        detection.Components.Add(new VerifiedComponent
        {
            Id = @"C:\Program Files\Cold Turkey",
            Name = "Cold Turkey",
            Type = ComponentType.InstallationDirectory,
            Path = @"C:\Program Files\Cold Turkey",
            Confidence = ConfidenceLevel.High
        });

        // 5. Unverified / False positive candidate
        detection.Components.Add(new VerifiedComponent
        {
            Id = "Power",
            Name = "Power (Windows)",
            Type = ComponentType.Service,
            Path = @"C:\Windows\System32\svchost.exe",
            Confidence = ConfidenceLevel.Low
        });

        var plan = _removalEngine.CreatePlan(detection);

        // Verification of planned sequence:
        // Tasks must be in TasksToDisable
        Assert.Single(plan.TasksToDisable);
        Assert.Equal(@"\Power_a17007", plan.TasksToDisable[0].Id);

        // Services must be in ServicesToDisable and ServicesToStop
        Assert.Single(plan.ServicesToDisable);
        Assert.Equal("Power_a17007", plan.ServicesToDisable[0].Id);
        Assert.Single(plan.ServicesToStop);

        // Process in ProcessesToStop
        Assert.Single(plan.ProcessesToStop);
        Assert.Equal("1234", plan.ProcessesToStop[0].Id);

        // Unverified service must be strictly skipped
        Assert.Single(plan.SkippedComponents);
        Assert.Equal("Power", plan.SkippedComponents[0].Id);
        Assert.Equal(ComponentStatus.Skipped, plan.SkippedComponents[0].Status);
    }
}

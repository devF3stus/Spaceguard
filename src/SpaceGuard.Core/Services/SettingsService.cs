using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.Core.Services;

public enum ConfirmationStrictness
{
    Standard,
    Strict
}

public enum ScanResourceMode
{
    Fast,
    Balanced,
    Background
}

public sealed class SpaceGuardSettings
{
    public List<string> UserExclusions { get; set; } = new();
    public int StaleProjectDays { get; set; } = 90;
    public int OldInstallerDays { get; set; } = 90;
    public int DashboardCacheTtlMinutes { get; set; } = 30;
    public bool DefaultDryRun { get; set; }
    public ConfirmationStrictness ConfirmationStrictness { get; set; } = ConfirmationStrictness.Standard;
    public ScanResourceMode ScanResourceMode { get; set; } = ScanResourceMode.Balanced;
}

/// <summary>Persists SpaceGuard settings and user exclusions under %AppData%\SpaceGuard\settings.json.</summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _settingsPath;
    private readonly object _lock = new();

    public SettingsService(string? settingsPath = null)
    {
        _settingsPath = string.IsNullOrWhiteSpace(settingsPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceGuard", "settings.json")
            : settingsPath;
    }

    public string SettingsPath => _settingsPath;

    public SpaceGuardSettings Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_settingsPath))
                    return new SpaceGuardSettings();

                string json = File.ReadAllText(_settingsPath);
                SpaceGuardSettings? loaded = JsonSerializer.Deserialize<SpaceGuardSettings>(json, JsonOptions);
                return Normalize(loaded ?? new SpaceGuardSettings());
            }
            catch
            {
                return new SpaceGuardSettings();
            }
        }
    }

    public void Save(SpaceGuardSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        SpaceGuardSettings normalized = Normalize(settings);

        lock (_lock)
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(normalized, JsonOptions);
            File.WriteAllText(_settingsPath, json);
        }
    }

    public void SyncExclusionsToGuard(SpaceGuardSettings settings, PathGuard guard)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(guard);
        guard.SetUserExclusions(settings.UserExclusions);
    }

    public SpaceGuardSettings AddExclusionAndSave(string path, PathGuard guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        guard.AddUserExclusion(path);

        SpaceGuardSettings current = Load();
        current.UserExclusions = guard.GetUserExclusions().ToList();
        Save(current);
        return current;
    }

    public SpaceGuardSettings RemoveExclusionAndSave(string path, PathGuard guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        guard.RemoveUserExclusion(path);

        SpaceGuardSettings current = Load();
        current.UserExclusions = guard.GetUserExclusions().ToList();
        Save(current);
        return current;
    }

    private static SpaceGuardSettings Normalize(SpaceGuardSettings input)
    {
        var cleanExclusions = (input.UserExclusions ?? new List<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p =>
            {
                string cleaned = p.Trim().Replace('/', '\\');
                if (cleaned.Length == 3 && cleaned[1] == ':' && cleaned[2] == '\\')
                    return cleaned;
                string trimmed = cleaned.TrimEnd('\\');
                return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + "\\" : trimmed;
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new SpaceGuardSettings
        {
            UserExclusions = cleanExclusions,
            StaleProjectDays = Math.Clamp(input.StaleProjectDays <= 0 ? 90 : input.StaleProjectDays, 1, 3650),
            OldInstallerDays = Math.Clamp(input.OldInstallerDays <= 0 ? 90 : input.OldInstallerDays, 1, 3650),
            DashboardCacheTtlMinutes = Math.Clamp(input.DashboardCacheTtlMinutes < 0 ? 30 : input.DashboardCacheTtlMinutes, 0, 1440),
            DefaultDryRun = input.DefaultDryRun,
            ConfirmationStrictness = Enum.IsDefined(input.ConfirmationStrictness)
                ? input.ConfirmationStrictness
                : ConfirmationStrictness.Standard,
            ScanResourceMode = Enum.IsDefined(input.ScanResourceMode)
                ? input.ScanResourceMode
                : ScanResourceMode.Balanced
        };
    }
}

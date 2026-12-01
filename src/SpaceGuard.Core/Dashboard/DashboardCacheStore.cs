using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SpaceGuard.Core.Dashboard;

/// <summary>Persists per-drive breakdown snapshots for instant dashboard display on launch.</summary>
public sealed class DashboardCacheStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly string _cachePath;
    private readonly object _lock = new();

    public DashboardCacheStore(string? cachePath = null)
    {
        _cachePath = string.IsNullOrWhiteSpace(cachePath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpaceGuard", "dashboard-cache.json")
            : cachePath;
    }

    public DriveBreakdownSnapshot? Load(string driveRoot)
    {
        if (string.IsNullOrWhiteSpace(driveRoot))
            return null;

        string key = NormalizeKey(driveRoot);
        lock (_lock)
        {
            Dictionary<string, DriveBreakdownSnapshot> all = ReadAllUnsafe();
            return all.TryGetValue(key, out DriveBreakdownSnapshot? snap) ? snap : null;
        }
    }

    public void Save(DriveBreakdownSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        string key = NormalizeKey(snapshot.DriveRoot);

        lock (_lock)
        {
            try
            {
                Dictionary<string, DriveBreakdownSnapshot> all = ReadAllUnsafe();
                all[key] = snapshot;

                string? dir = Path.GetDirectoryName(_cachePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonSerializer.Serialize(all, JsonOptions);
                File.WriteAllText(_cachePath, json);
            }
            catch
            {
                // Cache failures are non-fatal.
            }
        }
    }

    private Dictionary<string, DriveBreakdownSnapshot> ReadAllUnsafe()
    {
        try
        {
            if (!File.Exists(_cachePath))
                return new Dictionary<string, DriveBreakdownSnapshot>(StringComparer.OrdinalIgnoreCase);

            string json = File.ReadAllText(_cachePath);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, DriveBreakdownSnapshot>>(json, JsonOptions);
            return parsed != null
                ? new Dictionary<string, DriveBreakdownSnapshot>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, DriveBreakdownSnapshot>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, DriveBreakdownSnapshot>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string NormalizeKey(string driveRoot) =>
        driveRoot.Trim().Replace('/', '\\').TrimEnd('\\').ToUpperInvariant() + "\\";
}

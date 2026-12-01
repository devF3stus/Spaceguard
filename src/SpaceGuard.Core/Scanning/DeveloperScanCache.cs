using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SpaceGuard.Core.Scanning;

public sealed record CachedFolderEntry(string Path, long LastWriteTicksUtc, long SizeBytes, int FileCount);

/// <summary>
/// Incremental folder-size cache keyed by normalized directory path and last-write timestamp.
/// </summary>
public sealed class DeveloperScanCache
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly string _cachePath;
    private readonly ConcurrentDictionary<string, CachedFolderEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public DeveloperScanCache(string? cachePath = null)
    {
        _cachePath = string.IsNullOrWhiteSpace(cachePath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpaceGuard", "dev-scan-cache.json")
            : cachePath;
    }

    public int Count => _entries.Count;

    public void Load()
    {
        try
        {
            if (!File.Exists(_cachePath))
                return;

            string json = File.ReadAllText(_cachePath);
            var items = JsonSerializer.Deserialize<List<CachedFolderEntry>>(json, JsonOptions);
            if (items == null)
                return;

            _entries.Clear();
            foreach (CachedFolderEntry item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.Path))
                    _entries[Normalize(item.Path)] = item;
            }
        }
        catch
        {
            // Ignore corrupt or inaccessible cache files and start fresh.
        }
    }

    public bool TryGetFresh(string folderPath, out long sizeBytes, out int fileCount)
    {
        sizeBytes = 0;
        fileCount = 0;
        if (string.IsNullOrWhiteSpace(folderPath))
            return false;

        string key = Normalize(folderPath);
        if (!_entries.TryGetValue(key, out CachedFolderEntry? entry))
            return false;

        try
        {
            if (!Directory.Exists(key))
                return false;

            long ticks = Directory.GetLastWriteTimeUtc(key).Ticks;
            if (ticks != entry.LastWriteTicksUtc)
                return false;

            sizeBytes = entry.SizeBytes;
            fileCount = entry.FileCount;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Set(string folderPath, long lastWriteTicksUtc, long sizeBytes, int fileCount)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return;

        string key = Normalize(folderPath);
        _entries[key] = new CachedFolderEntry(key, lastWriteTicksUtc, sizeBytes, fileCount);
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var snapshot = _entries.Values.ToArray();
            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            File.WriteAllText(_cachePath, json);
        }
        catch
        {
            // Cache persistence failures are non-fatal.
        }
    }

    private static string Normalize(string path) =>
        path.Trim().Replace('/', '\\').TrimEnd('\\');
}

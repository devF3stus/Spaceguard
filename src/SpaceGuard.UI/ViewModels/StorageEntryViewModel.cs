using System;
using SpaceGuard.Core.Models;

namespace SpaceGuard.UI.ViewModels;

public sealed class StorageEntryViewModel
{
    public StorageEntryViewModel(StorageEntry model, bool isFile)
    {
        Path = model.Path;
        SizeDisplay = FormatBytes(model.SizeBytes);
        Details = isFile ? "File" : $"{model.ItemCount:N0} files";
    }

    public string Path { get; }
    public string SizeDisplay { get; }
    public string Details { get; }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = Math.Max(0, bytes);
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.##} {units[unit]}";
    }
}

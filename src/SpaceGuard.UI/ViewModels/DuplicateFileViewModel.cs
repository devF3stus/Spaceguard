using System;
using SpaceGuard.Core.Models;

namespace SpaceGuard.UI.ViewModels;

public sealed class DuplicateFileViewModel : ViewModelBase
{
    private bool _isKeeper;
    private readonly DuplicateFile _model;

    public DuplicateFileViewModel(DuplicateFile model, string groupId)
    {
        _model = model;
        GroupId = groupId;
    }

    public string GroupId { get; }
    public string Path => _model.Path;
    public string SizeDisplay => FormatBytes(_model.SizeBytes);
    public string ModifiedDisplay => _model.LastWriteTimeUtc.ToLocalTime().ToString("g");
    public bool IsKeeper
    {
        get => _isKeeper;
        set => SetProperty(ref _isKeeper, value);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = Math.Max(0, bytes);
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.##} {units[unit]}";
    }
}

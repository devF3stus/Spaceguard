using SpaceGuard.Core.Models;

namespace SpaceGuard.UI.ViewModels;

public sealed class CleanupItemViewModel : ViewModelBase
{
    private bool _isSelected;

    public CleanupItemViewModel(CleanupTarget model) => (_model, _isSelected) = (model, model.IsSelectedByDefault);

    private readonly CleanupTarget _model;
    public CleanupTarget Model => _model;
    public string DisplayName => _model.DisplayName;
    public string Path => _model.Path;
    public long SizeBytes => _model.SizeBytes;
    public string SizeDisplay => FormatBytes(_model.SizeBytes);
    public string FileCountDisplay => _model.Kind == CleanupKind.EmptyRecycleBin ? "Recycle Bin" : $"{_model.FileCount:N0} files";
    public bool RequiresAdministrator => _model.RequiresAdministrator;
    public bool IsIrreversible => _model.IsIrreversible;
    public string Notice => _model.IsIrreversible ? "Permanent" : _model.RequiresAdministrator ? "Administrator" : string.Empty;
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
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

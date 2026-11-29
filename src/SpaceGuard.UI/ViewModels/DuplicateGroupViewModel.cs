using System.Collections.ObjectModel;
using System.Linq;
using SpaceGuard.Core.Models;

namespace SpaceGuard.UI.ViewModels;

public sealed class DuplicateGroupViewModel
{
    public DuplicateGroupViewModel(DuplicateGroup model)
    {
        Id = model.Id;
        Category = model.Category;
        SizePerFile = model.SizeBytesPerFile;
        PotentialBytes = model.SizeBytesPerFile > long.MaxValue / Math.Max(1, model.Files.Count - 1)
            ? long.MaxValue
            : model.SizeBytesPerFile * (model.Files.Count - 1);
        foreach (var file in model.Files)
        {
            var item = new DuplicateFileViewModel(file, Id);
            item.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(DuplicateFileViewModel.IsKeeper) && item.IsKeeper)
                    foreach (var other in Files.Where(other => other != item)) other.IsKeeper = false;
            };
            Files.Add(item);
        }
        if (Files.Count > 0) Files[0].IsKeeper = true;
    }

    public string Id { get; }
    public string Category { get; }
    public long SizePerFile { get; }
    public long PotentialBytes { get; }
    public string SizePerFileDisplay => FormatBytes(SizePerFile);
    public string PotentialBytesDisplay => FormatBytes(PotentialBytes);
    public int CopyCount => Files.Count;
    public ObservableCollection<DuplicateFileViewModel> Files { get; } = new();

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = System.Math.Max(0, bytes);
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.##} {units[unit]}";
    }
}

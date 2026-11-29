using System.Collections.ObjectModel;

namespace SpaceGuard.UI.ViewModels;

public sealed class CleanupCategoryViewModel
{
    public CleanupCategoryViewModel(string name) => Name = name;
    public string Name { get; }
    public ObservableCollection<CleanupItemViewModel> Items { get; } = new();
}

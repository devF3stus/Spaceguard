using System.Collections.ObjectModel;

namespace SpaceGuard.UI.ViewModels;

public sealed class DuplicateCategoryViewModel
{
    public DuplicateCategoryViewModel(string name) => Name = name;
    public string Name { get; }
    public ObservableCollection<DuplicateGroupViewModel> Groups { get; } = new();
}

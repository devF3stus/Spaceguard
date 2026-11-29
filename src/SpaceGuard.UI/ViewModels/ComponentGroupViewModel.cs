using System.Collections.ObjectModel;

namespace SpaceGuard.UI.ViewModels;

public sealed class ComponentGroupViewModel
{
    public ComponentGroupViewModel(string name) => Name = name;
    public string Name { get; }
    public ObservableCollection<ComponentViewModel> Items { get; } = new();
}

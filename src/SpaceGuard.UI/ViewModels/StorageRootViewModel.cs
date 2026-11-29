namespace SpaceGuard.UI.ViewModels;

public sealed class StorageRootViewModel : ViewModelBase
{
    private bool _isIncluded = true;
    public StorageRootViewModel(string path) => Path = path;
    public string Path { get; }
    public bool IsIncluded
    {
        get => _isIncluded;
        set => SetProperty(ref _isIncluded, value);
    }
}

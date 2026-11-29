namespace SpaceGuard.UI.ViewModels;

public sealed class DuplicateRootViewModel : ViewModelBase
{
    private bool _isIncluded = true;
    public DuplicateRootViewModel(string path) => Path = path;
    public string Path { get; }
    public bool IsIncluded
    {
        get => _isIncluded;
        set => SetProperty(ref _isIncluded, value);
    }
}

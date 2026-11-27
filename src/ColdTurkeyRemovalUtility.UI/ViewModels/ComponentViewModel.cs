using System.Collections.Generic;
using ColdTurkeyRemovalUtility.Core.Models;

namespace ColdTurkeyRemovalUtility.UI.ViewModels;

public class ComponentViewModel : ViewModelBase
{
    private readonly VerifiedComponent _model;

    public ComponentViewModel(VerifiedComponent model)
    {
        _model = model;
    }

    public VerifiedComponent Model => _model;

    public string Id => _model.Id;
    public string Name => _model.Name;
    public ComponentType Type => _model.Type;
    public string Path => _model.Path;
    public string Details => _model.Details;
    public IReadOnlyList<string> Evidence => _model.Evidence;
    public ConfidenceLevel Confidence => _model.Confidence;
    public bool IsEligibleForRemoval => _model.IsEligibleForRemoval;

    public ComponentStatus Status
    {
        get => _model.Status;
        set
        {
            if (_model.Status != value)
            {
                _model.Status = value;
                OnPropertyChanged();
            }
        }
    }

    public string? ErrorMessage
    {
        get => _model.ErrorMessage;
        set
        {
            if (_model.ErrorMessage != value)
            {
                _model.ErrorMessage = value;
                OnPropertyChanged();
            }
        }
    }

    public string TypeDisplayName => _model.Type switch
    {
        ComponentType.InstallationDirectory => "Installation Directory",
        ComponentType.ProgramDataDirectory => "Data & Database Directory",
        ComponentType.Process => "Running Process",
        ComponentType.Service => "Windows Service",
        ComponentType.ScheduledTask => "Scheduled Task",
        ComponentType.PersistenceRegistry => "Startup / Run Registry",
        ComponentType.BrowserNativeHost => "Browser Native Host",
        ComponentType.BrowserExtension => "Browser Extension",
        ComponentType.StartMenuShortcut => "Start Menu Shortcut",
        _ => _model.Type.ToString()
    };
}

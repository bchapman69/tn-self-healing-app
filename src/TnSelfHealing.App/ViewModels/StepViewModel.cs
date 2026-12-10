using CommunityToolkit.Mvvm.ComponentModel;
using TnSelfHealing.Core;

namespace TnSelfHealing.App.ViewModels;

/// <summary>One line of the run screen: the plain-language step and how far it got.</summary>
public sealed class StepViewModel(string say) : ObservableObject
{
    private StepState _state;

    public string Say { get; } = say;

    public StepState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(Glyph));
                OnPropertyChanged(nameof(StateText));
            }
        }
    }

    public string Glyph => State switch
    {
        StepState.Running => "…",
        StepState.Succeeded => "✓",
        StepState.Failed => "✗",
        _ => "○",
    };

    public string StateText => State switch
    {
        StepState.Running => "Working on it",
        StepState.Succeeded => "Done",
        StepState.Failed => "Didn't work",
        _ => "Waiting",
    };
}

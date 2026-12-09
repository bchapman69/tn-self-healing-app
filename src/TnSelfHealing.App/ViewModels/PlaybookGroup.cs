using System.Windows.Input;
using TnSelfHealing.Api;

namespace TnSelfHealing.App.ViewModels;

/// <summary>A button on the pick screen.</summary>
public sealed class PlaybookChoice(PlaybookEntry entry, ICommand choose)
{
    public PlaybookEntry Entry { get; } = entry;

    public string Label => Entry.Label;

    public ICommand Choose { get; } = choose;
}

public sealed class PlaybookGroup(string category, IReadOnlyList<PlaybookChoice> choices)
{
    public string Category { get; } = category;

    public IReadOnlyList<PlaybookChoice> Choices { get; } = choices;
}

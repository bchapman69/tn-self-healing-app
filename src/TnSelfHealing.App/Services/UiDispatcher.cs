using Avalonia.Threading;

namespace TnSelfHealing.App.Services;

/// <summary>Runs work on the UI thread; the engine raises its events on whatever thread the work happens on.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public void Post(Action action) => Dispatcher.UIThread.Post(action);
}

namespace TnSelfHealing.Core;

/// <summary>
/// The local log. Callers must never pass tokens, passwords or script output to it.
/// </summary>
public interface IAppLog
{
    void Info(string message);
}

public sealed class NullAppLog : IAppLog
{
    public static readonly NullAppLog Instance = new();

    public void Info(string message)
    {
    }
}

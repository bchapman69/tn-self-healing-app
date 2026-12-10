namespace TnSelfHealing.Core;

internal static class ScriptNames
{
    /// <summary>
    /// True for a bare file name ending in .ps1: no directory part, no "..", no drive or stream
    /// separator. A manifest can then never point the runner outside the scripts directory.
    /// </summary>
    public static bool IsBareScriptName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name == Path.GetFileName(name)
        && name.IndexOfAny(['/', '\\', ':']) < 0
        && !name.Contains("..", StringComparison.Ordinal)
        && name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
        && name.Length > ".ps1".Length;
}

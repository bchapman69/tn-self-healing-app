using System.Runtime.Versioning;
using Microsoft.Win32;
using TnSelfHealing.App.Services;

namespace Windows.Tests;

/// <summary>
/// Owns HKLM\SOFTWARE\ThrottleNet\SelfHealing for the tests that use it: whatever is there is
/// saved first and put back on dispose, and the key is left missing if it was missing.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryFixture : IDisposable
{
    private const string Parent = @"SOFTWARE\ThrottleNet";

    private readonly bool _parentExisted;
    private readonly List<(string Name, object Value, RegistryValueKind Kind)>? _saved;

    public RegistryFixture()
    {
        using var root = Open();
        using var parent = root.OpenSubKey(Parent);
        _parentExisted = parent is not null;
        using var key = root.OpenSubKey(RegistryNames.Key);
        if (key is not null)
        {
            _saved = [];
            foreach (var name in key.GetValueNames())
            {
                _saved.Add((name, key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!, key.GetValueKind(name)));
            }
        }

        Reset();
    }

    /// <summary>Removes the key, as on a PC the installer has not run on.</summary>
    public void Reset()
    {
        using var root = Open();
        root.DeleteSubKeyTree(RegistryNames.Key, throwOnMissingSubKey: false);
    }

    public void Set(string name, object value, RegistryValueKind kind = RegistryValueKind.String)
    {
        using var root = Open();
        using var key = root.CreateSubKey(RegistryNames.Key);
        key.SetValue(name, value, kind);
    }

    public void Dispose()
    {
        Reset();
        using var root = Open();
        if (_saved is not null)
        {
            using var key = root.CreateSubKey(RegistryNames.Key);
            foreach (var (name, value, kind) in _saved)
            {
                key.SetValue(name, value, kind);
            }
        }
        else if (!_parentExisted)
        {
            root.DeleteSubKey(Parent, throwOnMissingSubKey: false);
        }
    }

    private static RegistryKey Open() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
}

/// <summary>The registry is machine state, so the classes in this collection never run alongside each other.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RegistryCollection : ICollectionFixture<RegistryFixture>
{
    public const string Name = "Registry";
}

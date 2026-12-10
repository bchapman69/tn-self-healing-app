using System.Runtime.Versioning;
using Microsoft.Win32;

namespace TnSelfHealing.App.Services;

/// <summary>The registry key and value names the installer writes. One place, shared with the README.</summary>
public static class RegistryNames
{
    public const string Key = @"SOFTWARE\ThrottleNet\SelfHealing";
    public const string DeviceToken = "DeviceToken";
    public const string RewstBaseUrl = "RewstBaseUrl";
    public const string SupportPhone = "SupportPhone";
    public const string LogMeInPath = "LogMeInPath";
}

/// <param name="DeviceToken">Identifies this install to Rewst. Never logged or shown.</param>
public sealed record DeviceSettings(string DeviceToken, string RewstBaseUrl, string SupportPhone, string LogMeInPath)
{
    /// <summary>True when the two values the app cannot work without are present.</summary>
    public bool IsSetUp => !string.IsNullOrWhiteSpace(DeviceToken) && !string.IsNullOrWhiteSpace(RewstBaseUrl);

    /// <summary>Reads the installer's registry key, read-only. Null when the key is missing.</summary>
    [SupportedOSPlatform("windows")]
    public static DeviceSettings? ReadFromRegistry()
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey(RegistryNames.Key, writable: false);
        if (key is null)
        {
            return null;
        }

        string Text(string name) => key.GetValue(name) as string ?? "";
        return new DeviceSettings(
            Text(RegistryNames.DeviceToken),
            Text(RegistryNames.RewstBaseUrl),
            Text(RegistryNames.SupportPhone),
            Text(RegistryNames.LogMeInPath));
    }
}

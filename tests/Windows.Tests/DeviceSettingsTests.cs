using System.Runtime.Versioning;
using Microsoft.Win32;
using TnSelfHealing.App.Services;

namespace Windows.Tests;

[SupportedOSPlatform("windows")]
[Collection(RegistryCollection.Name)]
public sealed class DeviceSettingsTests : IDisposable
{
    private readonly RegistryFixture _registry;

    public DeviceSettingsTests(RegistryFixture registry)
    {
        _registry = registry;
        _registry.Reset();
    }

    public void Dispose() => _registry.Reset();

    [Fact]
    public void A_missing_key_reads_as_null_so_the_app_is_not_set_up()
    {
        Assert.Null(DeviceSettings.ReadFromRegistry());
    }

    [Fact]
    public void All_four_values_are_read_from_the_machine_key()
    {
        _registry.Set(RegistryNames.DeviceToken, "token-1");
        _registry.Set(RegistryNames.RewstBaseUrl, "https://rewst.example/");
        _registry.Set(RegistryNames.SupportPhone, "555-0100");
        _registry.Set(RegistryNames.LogMeInPath, @"C:\Program Files\LogMeIn\card.exe");

        var settings = DeviceSettings.ReadFromRegistry();

        Assert.Equal(new DeviceSettings("token-1", "https://rewst.example/", "555-0100", @"C:\Program Files\LogMeIn\card.exe"), settings);
        Assert.True(settings!.IsSetUp);
    }

    [Fact]
    public void A_key_without_values_reads_as_empty_and_not_set_up()
    {
        _registry.Set("Unrelated", "x");

        var settings = DeviceSettings.ReadFromRegistry();

        Assert.NotNull(settings);
        Assert.Equal(new DeviceSettings("", "", "", ""), settings);
        Assert.False(settings.IsSetUp);
    }

    [Fact]
    public void A_missing_token_leaves_the_app_not_set_up()
    {
        _registry.Set(RegistryNames.RewstBaseUrl, "https://rewst.example/");
        _registry.Set(RegistryNames.SupportPhone, "555-0100");

        var settings = DeviceSettings.ReadFromRegistry();

        Assert.NotNull(settings);
        Assert.Equal("", settings.DeviceToken);
        Assert.Equal("555-0100", settings.SupportPhone);
        Assert.False(settings.IsSetUp);
    }

    [Fact]
    public void The_phone_and_card_path_are_optional()
    {
        _registry.Set(RegistryNames.DeviceToken, "token-1");
        _registry.Set(RegistryNames.RewstBaseUrl, "https://rewst.example/");

        var settings = DeviceSettings.ReadFromRegistry();

        Assert.NotNull(settings);
        Assert.True(settings.IsSetUp);
        Assert.Equal("", settings.SupportPhone);
        Assert.Equal("", settings.LogMeInPath);
    }

    [Fact]
    public void A_value_that_is_not_a_string_reads_as_empty()
    {
        _registry.Set(RegistryNames.DeviceToken, 7, RegistryValueKind.DWord);
        _registry.Set(RegistryNames.RewstBaseUrl, "https://rewst.example/");

        var settings = DeviceSettings.ReadFromRegistry();

        Assert.NotNull(settings);
        Assert.Equal("", settings.DeviceToken);
        Assert.False(settings.IsSetUp);
    }

    [Fact]
    public void Reading_does_not_change_the_key()
    {
        _registry.Set(RegistryNames.DeviceToken, "token-1");

        _ = DeviceSettings.ReadFromRegistry();

        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey(RegistryNames.Key)!;
        Assert.Equal(["DeviceToken"], key.GetValueNames());
        Assert.Equal("token-1", key.GetValue("DeviceToken"));
    }
}

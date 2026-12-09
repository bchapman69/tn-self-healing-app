using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using TnSelfHealing.Api;
using TnSelfHealing.App.Services;
using TnSelfHealing.Core;

[assembly: AvaloniaTestApplication(typeof(Core.Tests.TestAppBuilder))]

namespace Core.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<global::TnSelfHealing.App.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

public sealed class ImmediateDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

public sealed class MemoryContacts(SavedContact? saved = null) : IContactStore
{
    public SavedContact? Saved { get; private set; } = saved;

    public SavedContact? Load() => Saved;

    public void Save(SavedContact contact) => Saved = contact;
}

public sealed class FixedPrefill(SavedContact contact) : IContactPrefill
{
    public SavedContact Get() => contact;
}

public static class AppDeps
{
    public const string Phone = "555-0199";

    public static AppDependencies For(
        World world,
        IRewstClient? client = null,
        bool setUp = true,
        IContactStore? contacts = null,
        string phone = Phone)
    {
        client ??= world.Client();
        return new AppDependencies
        {
            Rewst = setUp
                ? new RewstServices(client, world.Manifest(client), world.Queue, () => world.Engine(client), world.Launcher)
                : null,
            SupportPhone = phone,
            Hostname = "ACME-PC-1",
            Contacts = contacts ?? new MemoryContacts(),
            Prefill = new FixedPrefill(new SavedContact("Windows Pat", "pat@acme.test", "")),
            Dispatcher = new ImmediateDispatcher(),
            Log = NullAppLog.Instance,
        };
    }
}

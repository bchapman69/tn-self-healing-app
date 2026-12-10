using System.Security;
using TnSelfHealing.Api;
using TnSelfHealing.App.Services;
using TnSelfHealing.App.ViewModels;
using TnSelfHealing.Core;

namespace Core.Tests;

public sealed class MainViewModelTests
{
    private static World TwoPlaybooks(string minClientVersion = "1.0.0")
    {
        var world = new World(
            [
                World.Playbook("mail.fix", 60, false, World.Local("Fixing mail", "a.ps1")) with { Category = "Email" },
                World.Playbook("net.fix", 60, true, World.Local("Resetting the network", "a.ps1")) with { Category = "Network" },
            ],
            minClientVersion);
        world.Script("a.ps1", "echo ok");
        return world;
    }

    private static PlaybookEntry Playbook(MainViewModel vm, string id) =>
        vm.Groups.SelectMany(g => g.Choices).Single(c => c.Entry.Id == id).Entry;

    private static async Task<MainViewModel> LaunchedAsync(AppDependencies deps)
    {
        var vm = new MainViewModel(deps);
        await vm.InitializeAsync();
        return vm;
    }

    [Fact]
    public async Task Launching_online_offers_the_playbooks_grouped_by_category()
    {
        using var world = TwoPlaybooks();

        var vm = await LaunchedAsync(AppDeps.For(world));

        Assert.Equal(AppScreen.Pick, vm.Screen);
        Assert.False(vm.IsOffline);
        Assert.Equal(["Email", "Network"], vm.Groups.Select(g => g.Category));
        Assert.Equal(["mail.fix label"], vm.Groups[0].Choices.Select(c => c.Label));
        Assert.False(vm.HasNoFixes);
    }

    [Fact]
    public async Task Launching_with_rewst_unreachable_and_no_cache_shows_the_offline_banner_and_the_phone()
    {
        using var world = TwoPlaybooks();
        world.Network.Down = true;

        var vm = await LaunchedAsync(AppDeps.For(world));

        Assert.Equal(AppScreen.Pick, vm.Screen);
        Assert.True(vm.IsOffline);
        Assert.True(vm.HasNoFixes);
        Assert.Contains(AppDeps.Phone, vm.PhoneLine);
        Assert.Equal("You're offline.", vm.OfflineBanner);
    }

    [Fact]
    public async Task Launching_offline_with_a_cache_offers_only_the_offline_playbooks()
    {
        using var world = TwoPlaybooks();
        await LaunchedAsync(AppDeps.For(world));
        world.Network.Down = true;

        var vm = await LaunchedAsync(AppDeps.For(world));

        Assert.True(vm.IsOffline);
        Assert.Equal(["net.fix"], vm.Groups.SelectMany(g => g.Choices).Select(c => c.Entry.Id));
        Assert.Equal("You're offline — only the network fix is available.", vm.OfflineBanner);
    }

    [Fact]
    public async Task A_manifest_that_needs_a_newer_app_goes_straight_to_the_handoff()
    {
        using var world = TwoPlaybooks(minClientVersion: "9.0.0");

        var vm = await LaunchedAsync(AppDeps.For(world));

        Assert.Equal(AppScreen.Done, vm.Screen);
        Assert.Contains("update is on its way", vm.DoneMessage);
        Assert.Equal(1, world.Launcher.Launches);
        Assert.False(vm.ShowPhone);
    }

    [Fact]
    public async Task A_device_rewst_does_not_know_gets_the_not_set_up_screen_with_the_phone()
    {
        using var world = TwoPlaybooks();

        var vm = await LaunchedAsync(AppDeps.For(world, world.Client("not-a-device")));

        Assert.Equal(AppScreen.NotSetUp, vm.Screen);
        Assert.Contains(AppDeps.Phone, vm.PhoneLine);
    }

    [Theory]
    [InlineData("555-0199", "555-0199")]
    [InlineData("", "IT support")]
    public async Task Missing_device_settings_get_the_not_set_up_screen(string phone, string expectedInLine)
    {
        using var world = TwoPlaybooks();

        var vm = await LaunchedAsync(AppDeps.For(world, setUp: false, phone: phone));

        Assert.Equal(AppScreen.NotSetUp, vm.Screen);
        Assert.Contains(expectedInLine, vm.PhoneLine);
        Assert.Equal(phone.Length > 0, vm.HasPhoneNumber);
    }

    [Fact]
    public async Task The_contact_form_is_prefilled_from_the_saved_details_else_the_windows_account()
    {
        using var world = TwoPlaybooks();
        var saved = new MemoryContacts(new SavedContact("Saved Sam", "sam@acme.test", "555-1"));
        var withSaved = await LaunchedAsync(AppDeps.For(world, contacts: saved));
        withSaved.ChoosePlaybook("mail.fix");
        var withoutSaved = await LaunchedAsync(AppDeps.For(world));
        withoutSaved.ChoosePlaybook("mail.fix");

        Assert.Equal(("Saved Sam", "sam@acme.test", "555-1"), (withSaved.Name, withSaved.Email, withSaved.Phone));
        Assert.Equal(("Windows Pat", "pat@acme.test", ""), (withoutSaved.Name, withoutSaved.Email, withoutSaved.Phone));
        Assert.Equal(AppScreen.Contact, withSaved.Screen);
    }

    [Theory]
    [InlineData("", "pat@acme.test", "name")]
    [InlineData("Pat", "pat", "email")]
    [InlineData("Pat", "pat@acme", "email")]
    [InlineData("Pat", "pat@acme.", "email")]
    [InlineData("Pat", "@acme.test", "email")]
    public async Task An_incomplete_contact_is_refused_and_nothing_starts(string name, string email, string complaint)
    {
        using var world = TwoPlaybooks();
        var contacts = new MemoryContacts();
        var vm = await LaunchedAsync(AppDeps.For(world, contacts: contacts));
        vm.ChoosePlaybook("mail.fix");
        vm.Name = name;
        vm.Email = email;

        await vm.SubmitContactCommand.ExecuteAsync(null);

        Assert.Equal(AppScreen.Contact, vm.Screen);
        Assert.Contains(complaint, vm.ContactError);
        Assert.Null(contacts.Saved);
        Assert.Empty(world.Mock.State.Snapshot());
    }

    [Fact]
    public async Task A_fixed_run_shows_the_ticket_number_then_Done()
    {
        using var world = TwoPlaybooks();
        var contacts = new MemoryContacts();
        var vm = await LaunchedAsync(AppDeps.For(world, contacts: contacts));
        vm.ChoosePlaybook("mail.fix");
        vm.Name = " Pat Lee ";
        vm.Email = "pat@acme.test";
        vm.Description = "  Outlook is stuck  ";

        await vm.SubmitContactCommand.ExecuteAsync(null);

        Assert.Equal(AppScreen.Question, vm.Screen);
        var session = Assert.Single(world.Mock.State.Snapshot());
        Assert.Equal($"Your ticket number is {session.TicketId}", vm.TicketText);
        Assert.All(vm.Steps, step => Assert.Equal(StepState.Succeeded, step.State));
        Assert.Equal("Outlook is stuck", session.Description);
        Assert.Equal("Pat Lee", session.User!.Name);
        Assert.Equal("Pat Lee", contacts.Saved!.Name);

        await vm.AnswerYesCommand.ExecuteAsync(null);

        Assert.Equal(AppScreen.Done, vm.Screen);
        Assert.Contains("closed", vm.DoneMessage);
        Assert.Equal($"Your ticket number is {session.TicketId}", vm.TicketLine);
        Assert.True(vm.HasTicketLine);
        Assert.Equal(0, world.Launcher.Launches);
        Assert.Equal(SessionOutcome.Fixed, world.Mock.State.Snapshot().Single().Outcome);
    }

    [Fact]
    public async Task Answering_no_ends_on_the_LogMeIn_handoff()
    {
        using var world = TwoPlaybooks();
        var vm = await LaunchedAsync(AppDeps.For(world));
        vm.ChoosePlaybook("mail.fix");
        vm.Name = "Pat";
        vm.Email = "pat@acme.test";
        await vm.SubmitContactCommand.ExecuteAsync(null);

        await vm.AnswerNoCommand.ExecuteAsync(null);

        Assert.Equal(AppScreen.Done, vm.Screen);
        Assert.Equal("A technician will connect shortly.", vm.DoneMessage);
        Assert.False(vm.ShowPhone);
        Assert.StartsWith("Your ticket number is ", vm.TicketLine);
        Assert.Equal(1, world.Launcher.Launches);
    }

    [Fact]
    public async Task An_offline_run_says_the_ticket_will_be_created_later()
    {
        using var world = TwoPlaybooks();
        await LaunchedAsync(AppDeps.For(world));
        world.Network.Down = true;
        var vm = await LaunchedAsync(AppDeps.For(world));
        vm.ChoosePlaybook("net.fix");
        vm.Name = "Pat";
        vm.Email = "pat@acme.test";

        await vm.SubmitContactCommand.ExecuteAsync(null);

        Assert.Equal(AppScreen.Question, vm.Screen);
        Assert.Equal("Your ticket will be created when your PC is back online", vm.TicketText);

        await vm.AnswerYesCommand.ExecuteAsync(null);

        Assert.Equal(AppScreen.Done, vm.Screen);
        Assert.Equal("Your ticket will be created when your PC is back online", vm.TicketLine);
    }

    [Fact]
    public async Task Closing_the_window_mid_run_abandons_once()
    {
        var playbook = World.Playbook("hang.fix", 60, false, World.Local("Hanging", "hang.ps1"));
        using var world = new World([playbook]);
        var pid = world.Marker("hang.pid");
        world.Script("hang.ps1", $"echo $$ > '{pid}'\nexec sleep 300");
        var vm = await LaunchedAsync(AppDeps.For(world));
        vm.ChoosePlaybook("hang.fix");
        vm.Name = "Pat";
        vm.Email = "pat@acme.test";
        var run = vm.SubmitContactCommand.ExecuteAsync(null);
        await World.WaitForPidAsync(pid);

        await vm.PrepareToCloseAsync();
        await vm.PrepareToCloseAsync();
        await run;

        Assert.Equal(SessionOutcome.Abandoned, world.Mock.State.Snapshot().Single().Outcome);
        Assert.Equal(1, world.Network.Requests.Count(path => path == "/session/close"));
        await World.WaitUntilGoneAsync(pid);
    }

    [Fact]
    public async Task Closing_without_a_run_does_nothing()
    {
        using var world = TwoPlaybooks();
        var vm = await LaunchedAsync(AppDeps.For(world));

        await vm.PrepareToCloseAsync();

        Assert.DoesNotContain("/session/close", world.Network.Requests);
    }

    [Fact]
    public async Task The_description_is_limited_to_1000_characters()
    {
        using var world = TwoPlaybooks();
        var vm = await LaunchedAsync(AppDeps.For(world));

        vm.Description = new string('x', 1_500);

        Assert.Equal(1_000, vm.Description.Length);
    }

    [Fact]
    public async Task Startup_never_throws_even_when_something_unexpected_fails()
    {
        using var world = TwoPlaybooks();
        var deps = AppDeps.For(world, new ExplodingClient());

        var vm = await LaunchedAsync(deps);

        Assert.Equal(AppScreen.Done, vm.Screen);
        Assert.True(vm.ShowPhone);
        Assert.False(vm.HasTicketLine);
    }

    [Fact]
    public async Task A_failing_registry_read_shows_the_not_set_up_screen_instead_of_crashing()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            foreach (Exception failure in new Exception[] { new SecurityException(), new IOException(), new UnauthorizedAccessException() })
            {
                var deps = AppComposition.Create(new AppPaths(dir, dir), NullAppLog.Instance, () => throw failure);
                var vm = new MainViewModel(deps);

                await vm.InitializeAsync();

                Assert.Equal(AppScreen.NotSetUp, vm.Screen);
                Assert.Contains("IT support", vm.PhoneLine);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class ExplodingClient : IRewstClient
    {
        public Task<OkResponse> HealthAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("boom");

        public Task<ManifestResponse> GetManifestAsync(ManifestRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException();

        public Task<SessionStartResponse> StartSessionAsync(SessionStartRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException();

        public Task<OkResponse> PostStepAsync(SessionStepRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException();

        public Task<SessionActionResponse> StartActionAsync(SessionActionRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException();

        public Task<SessionActionStatusResponse> GetActionStatusAsync(SessionActionStatusRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException();

        public Task<OkResponse> CloseSessionAsync(SessionCloseRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException();
    }
}

internal static class MainViewModelTestExtensions
{
    /// <summary>Presses the playbook's button.</summary>
    public static void ChoosePlaybook(this MainViewModel vm, string id)
    {
        var choice = vm.Groups.SelectMany(g => g.Choices).Single(c => c.Entry.Id == id);
        choice.Choose.Execute(choice.Entry);
    }
}

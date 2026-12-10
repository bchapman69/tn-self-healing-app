using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TnSelfHealing.Api;
using TnSelfHealing.App;
using TnSelfHealing.App.ViewModels;

namespace Core.Tests;

public sealed class HeadlessSmokeTests
{
    [AvaloniaFact]
    public async Task The_main_window_shows_a_button_for_every_playbook_in_the_sample_manifest()
    {
        var sample = JsonSerializer.Deserialize(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "manifest.sample.json")),
            RewstJsonContext.Default.ManifestResponse)!;
        using var world = new World(sample.Playbooks);
        foreach (var script in sample.Playbooks.SelectMany(p => p.Steps).Select(s => s.Script).OfType<string>().Distinct())
        {
            world.Script(script, "echo ok");
        }

        var viewModel = new MainViewModel(AppDeps.For(world));
        await viewModel.InitializeAsync();
        var window = new MainWindow(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var labels = window.GetVisualDescendants().OfType<Button>().Select(b => b.Content as string).ToList();

        Assert.Equal(AppScreen.Pick, viewModel.Screen);
        foreach (var playbook in sample.Playbooks)
        {
            Assert.Contains(playbook.Label, labels);
        }

        window.Close();
    }

    [AvaloniaFact]
    public async Task The_description_box_is_on_the_contact_screen_and_every_final_screen_has_a_Close_button()
    {
        using var world = new World([World.Playbook("mail.fix", 60, false, World.Local("Fixing mail", "a.ps1")) with { Category = "Email" }]);
        world.Script("a.ps1", "echo ok");
        var viewModel = new MainViewModel(AppDeps.For(world));
        await viewModel.InitializeAsync();
        var window = new MainWindow(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(VisibleDescriptionBoxes(window));

        viewModel.ChoosePlaybook("mail.fix");
        Dispatcher.UIThread.RunJobs();

        Assert.Single(VisibleDescriptionBoxes(window));

        viewModel.Name = "Pat";
        viewModel.Email = "pat@acme.test";
        await viewModel.SubmitContactCommand.ExecuteAsync(null);
        await viewModel.AnswerNoCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(AppScreen.Done, viewModel.Screen);
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Close");

        window.Close();
    }

    [AvaloniaFact]
    public async Task The_not_set_up_screen_has_a_Close_button()
    {
        using var world = new World([]);
        var viewModel = new MainViewModel(AppDeps.For(world, setUp: false));
        await viewModel.InitializeAsync();
        var window = new MainWindow(viewModel);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(AppScreen.NotSetUp, viewModel.Screen);
        Assert.Contains(window.GetVisualDescendants().OfType<Button>(), b => b.IsEffectivelyVisible && b.Content as string == "Close");

        window.Close();
    }

    private static List<TextBox> VisibleDescriptionBoxes(MainWindow window) =>
        window.GetVisualDescendants().OfType<TextBox>().Where(t => t.IsEffectivelyVisible && t.AcceptsReturn).ToList();
}

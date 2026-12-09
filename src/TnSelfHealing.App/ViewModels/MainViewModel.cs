using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TnSelfHealing.Api;
using TnSelfHealing.App.Services;
using TnSelfHealing.Core;

namespace TnSelfHealing.App.ViewModels;

public enum AppScreen
{
    Checking,
    NotSetUp,
    Pick,
    Contact,
    Running,
    Question,
    Done,
}

/// <summary>
/// Screen flow only. Everything about a run (ticket, steps, handoff, abandon) is the engine's;
/// this class shows its snapshots and passes the user's choices on.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    public const int MaxDescriptionLength = 1_000;

    private readonly AppDependencies _deps;
    private readonly RelayCommand<PlaybookEntry> _choosePlaybook;
    private readonly AsyncRelayCommand _submitContact;
    private AppScreen _screen = AppScreen.Checking;
    private bool _isOffline;
    private string _description = "";
    private string _name = "";
    private string _email = "";
    private string _phone = "";
    private string _contactError = "";
    private string _ticketText = "";
    private string _runMessage = "";
    private string _doneMessage = "";
    private bool _showPhone;
    private string _ticketLine = "";
    private PlaybookEntry? _selected;
    private SessionEngine? _engine;

    public MainViewModel(AppDependencies deps)
    {
        _deps = deps;
        _choosePlaybook = new RelayCommand<PlaybookEntry>(Choose);
        _submitContact = new AsyncRelayCommand(SubmitContactAsync);
        AnswerYesCommand = new AsyncRelayCommand(() => AnswerAsync(fixedIt: true));
        AnswerNoCommand = new AsyncRelayCommand(() => AnswerAsync(fixedIt: false));
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke());
        BackCommand = new RelayCommand(() => Screen = AppScreen.Pick);
    }

    /// <summary>Raised when the Close button on the last screen is pressed.</summary>
    public event Action? CloseRequested;

    public ObservableCollection<PlaybookGroup> Groups { get; } = [];

    public ObservableCollection<StepViewModel> Steps { get; } = [];

    public IAsyncRelayCommand SubmitContactCommand => _submitContact;

    public IAsyncRelayCommand AnswerYesCommand { get; }

    public IAsyncRelayCommand AnswerNoCommand { get; }

    public IRelayCommand CloseCommand { get; }

    public IRelayCommand BackCommand { get; }

    /// <summary>The run in progress, for callers that need to wait for it.</summary>
    public Task? RunTask { get; private set; }

    public AppScreen Screen
    {
        get => _screen;
        private set
        {
            if (SetProperty(ref _screen, value))
            {
                OnPropertyChanged(nameof(IsChecking));
                OnPropertyChanged(nameof(IsNotSetUp));
                OnPropertyChanged(nameof(IsPick));
                OnPropertyChanged(nameof(IsContact));
                OnPropertyChanged(nameof(IsRunning));
                OnPropertyChanged(nameof(IsQuestion));
                OnPropertyChanged(nameof(IsDone));
            }
        }
    }

    public bool IsChecking => Screen == AppScreen.Checking;

    public bool IsNotSetUp => Screen == AppScreen.NotSetUp;

    public bool IsPick => Screen == AppScreen.Pick;

    public bool IsContact => Screen == AppScreen.Contact;

    public bool IsRunning => Screen == AppScreen.Running;

    public bool IsQuestion => Screen == AppScreen.Question;

    public bool IsDone => Screen == AppScreen.Done;

    public bool IsOffline
    {
        get => _isOffline;
        private set => SetProperty(ref _isOffline, value);
    }

    /// <summary>True when there is no fix to offer, so the screen shows the phone number instead.</summary>
    public bool HasNoFixes => Groups.Count == 0;

    public string OfflineBanner => HasNoFixes
        ? "You're offline."
        : "You're offline — only the network fix is available.";

    public string NoFixesText => IsOffline
        ? "There's no fix we can try while you're offline."
        : "There's no fix available right now.";

    public string PhoneLine => string.IsNullOrWhiteSpace(_deps.SupportPhone)
        ? "Please call your IT support."
        : $"Please call {_deps.SupportPhone.Trim()}.";

    public string PhoneNumber => _deps.SupportPhone.Trim();

    public bool HasPhoneNumber => PhoneNumber.Length > 0;

    public string Description
    {
        get => _description;
        set => SetProperty(ref _description, value.Length > MaxDescriptionLength ? value[..MaxDescriptionLength] : value);
    }

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string Email
    {
        get => _email;
        set => SetProperty(ref _email, value);
    }

    public string Phone
    {
        get => _phone;
        set => SetProperty(ref _phone, value);
    }

    public string ContactError
    {
        get => _contactError;
        private set => SetProperty(ref _contactError, value);
    }

    public string SelectedLabel => _selected?.Label ?? "";

    public string TicketText
    {
        get => _ticketText;
        private set => SetProperty(ref _ticketText, value);
    }

    public string RunMessage
    {
        get => _runMessage;
        private set => SetProperty(ref _runMessage, value);
    }

    public string DoneMessage
    {
        get => _doneMessage;
        private set => SetProperty(ref _doneMessage, value);
    }

    /// <summary>The Done screen shows the support number in large text.</summary>
    public bool ShowPhone
    {
        get => _showPhone;
        private set => SetProperty(ref _showPhone, value);
    }

    /// <summary>The ticket number (or the pending-offline text) repeated on the Done screen; empty when there is no ticket.</summary>
    public string TicketLine
    {
        get => _ticketLine;
        private set
        {
            if (SetProperty(ref _ticketLine, value))
            {
                OnPropertyChanged(nameof(HasTicketLine));
            }
        }
    }

    public bool HasTicketLine => TicketLine.Length > 0;

    /// <summary>Checks the connection, replays any queued session, loads the playbooks and shows the first screen.</summary>
    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The window is started without awaiting this, so nothing may escape it.
            _deps.Log.Info($"Startup failed ({ex.GetType().Name}).");
            ShowDone("Something went wrong. Please call support.", Handoff.SupportPhone);
        }
    }

    private async Task InitializeCoreAsync()
    {
        Screen = AppScreen.Checking;
        var rewst = _deps.Rewst;
        if (rewst is null)
        {
            Screen = AppScreen.NotSetUp;
            return;
        }

        var reachable = true;
        try
        {
            await rewst.Client.HealthAsync();
        }
        catch (RewstUnavailableException)
        {
            reachable = false;
        }
        catch (RewstUnauthorizedException)
        {
            Screen = AppScreen.NotSetUp;
            return;
        }
        catch (Exception ex) when (ex is RewstRateLimitedException or RewstRejectedException)
        {
            // Rewst answered, so the PC is online.
        }

        if (reachable)
        {
            await ReplayQueueAsync(rewst);
        }

        ManifestResult manifest;
        try
        {
            manifest = await rewst.Manifest.LoadAsync(reachable);
        }
        catch (RewstUnauthorizedException)
        {
            Screen = AppScreen.NotSetUp;
            return;
        }

        if (manifest.UpdateRequired)
        {
            await HandOffForUpdateAsync(rewst);
            return;
        }

        IsOffline = !reachable;
        ShowPlaybooks(manifest.Playbooks);
    }

    /// <summary>Called before the window closes: abandons a run in progress and returns once it has stopped.</summary>
    public async Task PrepareToCloseAsync()
    {
        if (_engine is { Current.Phase: not SessionPhase.NotStarted and not SessionPhase.Finished })
        {
            await _engine.AbandonAsync();
        }
    }

    private async Task ReplayQueueAsync(RewstServices rewst)
    {
        try
        {
            await rewst.Queue.ReplayAsync(rewst.Client);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _deps.Log.Info($"The offline queue could not be replayed ({ex.GetType().Name}).");
        }
    }

    private async Task HandOffForUpdateAsync(RewstServices rewst)
    {
        var launched = true;
        try
        {
            await rewst.Launcher.LaunchAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _deps.Log.Info($"LogMeIn could not be launched ({ex.GetType().Name}).");
            launched = false;
        }

        ShowDone(
            launched
                ? "An update is on its way. A technician will connect shortly."
                : "An update is on its way. For help now, please call support.",
            launched ? Handoff.LogMeIn : Handoff.SupportPhone);
    }

    private void ShowPlaybooks(IReadOnlyList<PlaybookEntry> playbooks)
    {
        Groups.Clear();
        foreach (var group in playbooks.GroupBy(p => p.Category))
        {
            Groups.Add(new PlaybookGroup(group.Key, group.Select(p => new PlaybookChoice(p, _choosePlaybook)).ToList()));
        }

        OnPropertyChanged(nameof(HasNoFixes));
        OnPropertyChanged(nameof(NoFixesText));
        OnPropertyChanged(nameof(OfflineBanner));
        Screen = AppScreen.Pick;
    }

    private void Choose(PlaybookEntry? playbook)
    {
        if (playbook is null)
        {
            return;
        }

        _selected = playbook;
        OnPropertyChanged(nameof(SelectedLabel));
        var contact = _deps.Contacts.Load() ?? _deps.Prefill.Get();
        Name = contact.Name;
        Email = contact.Email;
        Phone = contact.Phone;
        ContactError = "";
        Screen = AppScreen.Contact;
    }

    private async Task SubmitContactAsync()
    {
        var problem = Validate();
        ContactError = problem;
        if (problem.Length > 0 || _selected is null || _deps.Rewst is null)
        {
            return;
        }

        _deps.Contacts.Save(new SavedContact(Name.Trim(), Email.Trim(), Phone.Trim()));

        var engine = _engine = _deps.Rewst.NewEngine();
        engine.Changed += snapshot => _deps.Dispatcher.Post(() => Apply(snapshot));
        Steps.Clear();
        TicketText = "Opening your ticket…";
        TicketLine = "";
        RunMessage = "";
        Screen = AppScreen.Running;

        var contact = new ContactInfo(Name.Trim(), Email.Trim(), Phone.Trim());
        RunTask = engine.StartAsync(_selected, Description.Trim(), contact, _deps.Hostname, rewstReachable: !IsOffline);
        await RunTask;
        Apply(engine.Current);
    }

    private string Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            return "Please enter your name.";
        }

        var email = Email.Trim();
        var at = email.IndexOf('@', StringComparison.Ordinal);
        return at > 0 && email.IndexOf('.', at + 1) > at + 1 && !email.EndsWith('.')
            ? ""
            : "Please enter a valid email address.";
    }

    private async Task AnswerAsync(bool fixedIt)
    {
        if (_engine is not null)
        {
            await _engine.AnswerAsync(fixedIt);
            Apply(_engine.Current);
        }
    }

    private void Apply(SessionSnapshot snapshot)
    {
        SyncSteps(snapshot.Steps);
        TicketText = snapshot.TicketId is { } id
            ? $"Your ticket number is {id}"
            : snapshot.TicketPending
                ? "Your ticket will be created when your PC is back online"
                : "Opening your ticket…";
        TicketLine = snapshot.TicketId is not null || snapshot.TicketPending ? TicketText : "";
        RunMessage = snapshot.Message;

        switch (snapshot.Phase)
        {
            case SessionPhase.AwaitingAnswer:
                Screen = AppScreen.Question;
                break;
            case SessionPhase.Finished:
                ShowDone(
                    snapshot.Handoff switch
                    {
                        Handoff.LogMeIn => "A technician will connect shortly.",
                        Handoff.SupportPhone => snapshot.Message,
                        _ => snapshot.Message,
                    },
                    snapshot.Handoff);
                break;
            default:
                Screen = AppScreen.Running;
                break;
        }
    }

    private void SyncSteps(IReadOnlyList<StepProgress> steps)
    {
        while (Steps.Count > steps.Count)
        {
            Steps.RemoveAt(Steps.Count - 1);
        }

        for (var i = 0; i < steps.Count; i++)
        {
            if (i >= Steps.Count)
            {
                Steps.Add(new StepViewModel(steps[i].Say));
            }

            Steps[i].State = steps[i].State;
        }
    }

    private void ShowDone(string message, Handoff handoff)
    {
        DoneMessage = message;
        ShowPhone = handoff == Handoff.SupportPhone;
        Screen = AppScreen.Done;
    }
}

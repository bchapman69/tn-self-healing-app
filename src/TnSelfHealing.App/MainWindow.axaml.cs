using Avalonia.Controls;
using TnSelfHealing.App.ViewModels;

namespace TnSelfHealing.App;

public sealed partial class MainWindow : Window
{
    private bool _closeApproved;

    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
        viewModel.CloseRequested += () => Close();
        Closing += async (_, e) =>
        {
            if (_closeApproved)
            {
                return;
            }

            // Abandon first, so the ticket and any running script are dealt with before the process ends.
            e.Cancel = true;
            await viewModel.PrepareToCloseAsync();
            _closeApproved = true;
            Close();
        };
    }
}

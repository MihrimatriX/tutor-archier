using System.ComponentModel;
using System.Windows;
using TutorArchier.UI.Services;
using TutorArchier.UI.ViewModels;
using TutorArchier.UI.Views.Pages;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace TutorArchier.UI.Views;

public partial class MainWindow : FluentWindow
{
    private readonly MainWindowViewModel _viewModel;
    private bool _sessionEnding;

    public MainWindow(MainWindowViewModel viewModel, IServiceProvider services, INavigationService navigation)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        // Windows shutting down or signing out doesn't wait for an answer; the job resumes next time anyway.
        Application.Current.SessionEnding += (_, _) => _sessionEnding = true;

        RootNavigation.SetServiceProvider(services);
        navigation.SetNavigationControl(RootNavigation);

        Loaded += async (_, _) =>
        {
            RootNavigation.Navigate(typeof(HomePage));
            await viewModel.InitializeAsync();
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_viewModel.IsJobRunning && !_sessionEnding
            && !Confirm.Ask("Bir birleştirme sürüyor. Uygulama kapanırsa durur; bir sonraki açılışta biten adımlar korunarak kendiliğinden devam eder.\n\nYine de kapatılsın mı?"))
        {
            e.Cancel = true;
        }
        base.OnClosing(e);
    }
}

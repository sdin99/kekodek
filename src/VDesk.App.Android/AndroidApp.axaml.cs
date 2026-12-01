using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using VDesk.App.Android.Security;
using VDesk.Application.Workspace;
using VDesk.Transports.Ssh;
using VDesk.UI.Mobile.ViewModels;
using VDesk.UI.Mobile.Views;

namespace VDesk.App.Android;

public partial class AndroidApp : Avalonia.Application
{
    private MobileShellViewModel? _shellVm;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var repo = new WorkspaceRepository();
        var vault = new AndroidKeystoreVaultService();
        var knownHosts = new KnownHostsStore();
        _shellVm = new MobileShellViewModel(repo, vault, knownHosts);
        _ = _shellVm.InitializeAsync();

        if (ApplicationLifetime is IActivityApplicationLifetime activityLifetime)
        {
            activityLifetime.MainViewFactory = () => new MobileShellView
            {
                DataContext = _shellVm
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewLifetime)
        {
            singleViewLifetime.MainView = new MobileShellView
            {
                DataContext = _shellVm
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}

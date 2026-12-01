using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using VDesk.App.Android.Security;
using VDesk.Application.Workspace;
using VDesk.Domain;
using VDesk.Transports.Ssh;
using VDesk.UI.Mobile.ViewModels;
using VDesk.UI.Mobile.Views;
using VDesk.UI.Shared.Themes;

namespace VDesk.App.Android;

public partial class AndroidApp : Avalonia.Application
{
    private MobileShellViewModel? _shellVm;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources["ContentControlThemeFontFamily"] =
            new FontFamily("fonts:Inter#Inter, fonts:NotoCjk#Noto Sans CJK KR");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var repo = new WorkspaceRepository();
        var vault = new AndroidKeystoreVaultService();
        var knownHosts = new KnownHostsStore();
        _shellVm = new MobileShellViewModel(repo, vault, knownHosts)
        {
            ThemePreferenceChanged = ApplyThemePreference
        };
        ActualThemeVariantChanged += (_, _) =>
        {
            ThemePalette.IsLight = ActualThemeVariant == ThemeVariant.Light;
            _shellVm?.NotifyThemeChanged();
        };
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

    private void ApplyThemePreference(AppThemePreference pref)
    {
        RequestedThemeVariant = pref switch
        {
            AppThemePreference.Light => ThemeVariant.Light,
            AppThemePreference.System => ThemeVariant.Default,
            _ => ThemeVariant.Dark
        };
        ThemePalette.IsLight = ActualThemeVariant == ThemeVariant.Light;
        _shellVm?.NotifyThemeChanged();
    }
}

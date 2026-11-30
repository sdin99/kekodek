using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using VDesk.UI.Shared.Themes;
using VDesk.Application.Abstractions;
using VDesk.Application.Localization;
using VDesk.Application.Workspace;
using VDesk.Domain;
using VDesk.Engines.HyperV;
using VDesk.Engines.Proxmox;
using VDesk.Engines.Containers;
using VDesk.Engines.Wsl;
using VDesk.Infrastructure.Windows;
using VDesk.Transports.Ftp;
using VDesk.Transports.Rdp.Windows;
using VDesk.Transports.Ssh;
using VDesk.Transports.Vnc;
using VDesk.UI.Shared.Abstractions;
using VDesk.UI.Shared.ViewModels;

namespace VDesk.App.Desktop;

public sealed partial class App : Avalonia.Application
{
    private ServiceProvider? _services;

    private sealed class HyperVAwareRdpSessionFactory(HyperVRuntimeEngine hyperV) : ISessionViewFactory
    {
        public bool CanHandle(TransportKind kind) => kind is TransportKind.Rdp or TransportKind.HyperVConsole;

        public ISessionControlHandle CreateSession(ConnectionNode node, string? decryptedSecret, Action<string> onStatus)
        {
            var view = new RdpNativeSessionView(node, decryptedSecret, onStatus);
            if (node.Transport == TransportKind.HyperVConsole && node.Runtime is { } rt)
            {
                view.IsHyperVVmCurrentlyOffCallback = async () =>
                {
                    try
                    {
                        var list = await hyperV.ListResourcesAsync();
                        var match = list.FirstOrDefault(r => string.Equals(r.ResourceId, rt.ResourceId, StringComparison.OrdinalIgnoreCase));
                        return match is { State: ResourceState.Off or ResourceState.Saved };
                    }
                    catch
                    {
                        return false;
                    }
                };
            }
            return view;
        }
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            NtfsAclHardener.HardenDirectory(AppBranding.DataDirectory);
            AppBranding.MigrateLegacyDataDirectoryIfNeeded(
                directoryHardener: NtfsAclHardener.HardenDirectory,
                fileHardener: NtfsAclHardener.HardenFile);

            var hyperVEngine = new HyperVRuntimeEngine();
            var wslEngine = new WslRuntimeEngine();
            var containerEngine = new ContainerRuntimeEngine();

            var services = new ServiceCollection();
            services.AddSingleton(_ => new WorkspaceRepository(
                directoryHardener: NtfsAclHardener.HardenDirectory,
                fileHardener: NtfsAclHardener.HardenFile));
            services.AddSingleton(_ => new LocalizationService("auto").MakeProcessDefault());
            services.AddSingleton<IVaultService>(_ => new WindowsVaultService());
            services.AddSingleton<IHostMonitor, WindowsHostMonitor>();
            services.AddSingleton<IElevationService, WindowsElevationService>();
            services.AddSingleton<IRuntimeEngine>(hyperVEngine);
            services.AddSingleton<IRuntimeEngine>(wslEngine);
            services.AddSingleton<IRuntimeEngine>(containerEngine);
            services.AddSingleton(_ => new KnownHostsStore(
                directoryHardener: NtfsAclHardener.HardenDirectory,
                fileHardener: NtfsAclHardener.HardenFile));
            services.AddSingleton<ISessionViewFactory>(_ => new HyperVAwareRdpSessionFactory(hyperVEngine));
            services.AddSingleton<ISessionViewFactory, SshSessionViewFactory>();
            services.AddSingleton<ISessionViewFactory, VfsFileTransferSessionFactory>();
            services.AddSingleton<ISessionViewFactory, VncSessionViewFactory>();
            services.AddSingleton<ISessionViewFactory, LocalPtySessionViewFactory>();
            services.AddSingleton<MainWorkbenchViewModel>();

            _services = services.BuildServiceProvider();

            var mainVm = _services.GetRequiredService<MainWorkbenchViewModel>();
            mainVm.ThemePreferenceChanged = pref =>
            {
                RequestedThemeVariant = pref switch
                {
                    AppThemePreference.Light => ThemeVariant.Light,
                    AppThemePreference.System => ThemeVariant.Default,
                    _ => ThemeVariant.Dark
                };
                ThemePalette.IsLight = ActualThemeVariant == ThemeVariant.Light;
            };
            ActualThemeVariantChanged += (_, _) =>
            {
                ThemePalette.IsLight = ActualThemeVariant == ThemeVariant.Light;
                mainVm.NotifyAllThemeBrushes();
            };
            mainVm.TerminalCursorBlinkChanged = blink => VtTerminalCanvas.GlobalBlinkCursor = blink;
            mainVm.SshConfigReader = () =>
            {
                var sshCfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");
                if (!File.Exists(sshCfg)) return [];
                var parsed = SshConfigImporter.ParseConfigText(File.ReadAllText(sshCfg));
                return parsed.Select(p => (p.Alias, p.HostName, p.Port, p.User, p.IdentityFile)).ToList();
            };
            mainVm.WslReclaimMemoryCallback = () => wslEngine.ReclaimCachedMemoryAsync();
            mainVm.WslShutdownAllCallback = () => wslEngine.ShutdownAllWslAsync();
            mainVm.ContainerPruneCallback = () => containerEngine.PruneStoppedContainersAsync();
            var vaultSvc = _services.GetRequiredService<IVaultService>();
            var knownHosts = _services.GetRequiredService<KnownHostsStore>();
            mainVm.ProxmoxEngineFactory = cfg => new ProxmoxRuntimeEngine(cfg, vaultSvc);
            mainVm.ProxmoxProbeTlsCallback = (url, tokId, secret) => ProxmoxRuntimeEngine.ProbeAndCaptureTlsPinAsync(url, tokId, secret);
            mainVm.RemoteNodeTerminalFactory = async (conn, secret, ct) =>
            {
                if (conn.Transport == TransportKind.Ssh)
                {
                    return await SshSessionView.ConnectRemoteBridgeAsync(conn, secret, knownHosts, ct);
                }
                return LocalPtySessionView.StartRemoteBridge(conn);
            };

            var window = new MainWindow { DataContext = mainVm };
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => _services?.Dispose();

            window.Show();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Render);
            await mainVm.InitializeAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}



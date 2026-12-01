using Avalonia.Controls;
using VDesk.Domain;
using VDesk.Transports.Ssh;
using VDesk.UI.Mobile.Controls;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.UI.Mobile.Views;

/// <summary>
/// Wraps standalone <see cref="SshSessionView"/> with <see cref="MobileTerminalKeyBar"/> docked at the bottom.
/// </summary>
public sealed class MobileSshSessionHost : UserControl, ISessionControlHandle
{
    private readonly SshSessionView _sshView;
    private readonly MobileTerminalKeyBar _keyBar;

    public Control View => this;
    public bool UseEnhancedMode
    {
        get => _sshView.UseEnhancedMode;
        set => _sshView.UseEnhancedMode = value;
    }

    public event Action? ExitedCleanly
    {
        add => _sshView.ExitedCleanly += value;
        remove => _sshView.ExitedCleanly -= value;
    }

    public event Action<VerifiedInteractiveLogin>? InteractiveLoginSucceeded
    {
        add => _sshView.InteractiveLoginSucceeded += value;
        remove => _sshView.InteractiveLoginSucceeded -= value;
    }

    public MobileSshSessionHost(
        ConnectionNode node,
        string? decryptedSecret,
        KnownHostsStore knownHosts,
        Action<string> onStatus)
    {
        _sshView = new SshSessionView(node, decryptedSecret, knownHosts, onStatus);
        _sshView.Terminal.SetFontSize(12.5);

        _keyBar = new MobileTerminalKeyBar();
        _keyBar.Attach(_sshView.Terminal);

        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { _sshView, _keyBar }
        };
        Grid.SetRow(_sshView, 0);
        Grid.SetRow(_keyBar, 1);

        Content = grid;
    }

    public void SetBlinkCursor(bool blink) => _sshView.Terminal.BlinkCursor = blink;
    public void Reconnect() => _sshView.Reconnect();
    public void FitResolution() => _sshView.FitResolution();
    public void Dispose() => _sshView.Dispose();
}

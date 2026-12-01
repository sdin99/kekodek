using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using VDesk.Application.Localization;
using VDesk.Domain;
using VDesk.Transports.Vnc;
using VDesk.UI.Shared.Abstractions;

namespace VDesk.UI.Mobile.Views;

/// <summary>
/// Wraps standalone <see cref="VncSessionView"/> with a touch-friendly action bar (Right-Click, Ctrl+Alt+Del, text sender).
/// </summary>
public sealed class MobileVncSessionHost : UserControl, ISessionControlHandle
{
    private readonly VncSessionView _vncView;
    private readonly TextBox _textBox;

    public Control View => this;
    public bool UseEnhancedMode
    {
        get => _vncView.UseEnhancedMode;
        set => _vncView.UseEnhancedMode = value;
    }

    public event Action? ExitedCleanly
    {
        add => _vncView.ExitedCleanly += value;
        remove => _vncView.ExitedCleanly -= value;
    }

    public event Action<VerifiedInteractiveLogin>? InteractiveLoginSucceeded
    {
        add => _vncView.InteractiveLoginSucceeded += value;
        remove => _vncView.InteractiveLoginSucceeded -= value;
    }

    public MobileVncSessionHost(ConnectionNode node, string? decryptedSecret, Action<string> onStatus)
    {
        _vncView = new VncSessionView(node, decryptedSecret, onStatus);

        var rightClickBtn = MakeBtn(LocalizationService.T("Mobile.RightClick"));
        rightClickBtn.Click += async (_, _) => await _vncView.SendRightClickAtLastPointerAsync();

        var cadBtn = MakeBtn("Ctrl+Alt+Del");
        cadBtn.Click += async (_, _) => await _vncView.SendCtrlAltDelAsync();

        _textBox = new TextBox
        {
            PlaceholderText = LocalizationService.T("Mobile.SendTextHint"),
            FontSize = 12,
            Classes = { "clean" }
        };
        _textBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) await FlushTextAsync();
        };

        var sendBtn = MakeBtn(LocalizationService.T("Mobile.SendBtn"), primary: true);
        sendBtn.Click += async (_, _) => await FlushTextAsync();

        var inputRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6,
            Children = { _textBox, sendBtn }
        };
        Grid.SetColumn(_textBox, 0);
        Grid.SetColumn(sendBtn, 1);

        var bar = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#10141F")),
            BorderBrush = new SolidColorBrush(Color.Parse("#22293B")),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(8, 6),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Children = { rightClickBtn, cadBtn }
                    },
                    inputRow
                }
            }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { _vncView, bar }
        };
        Grid.SetRow(_vncView, 0);
        Grid.SetRow(bar, 1);

        Content = root;
    }

    private async Task FlushTextAsync()
    {
        var txt = _textBox.Text;
        if (string.IsNullOrEmpty(txt)) return;
        _textBox.Text = string.Empty;
        await _vncView.SendTextAsync(txt);
    }

    private static Button MakeBtn(string label, bool primary = false) => new()
    {
        Content = label,
        FontSize = 11.5,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(Color.Parse(primary ? "#4F74F3" : "#1A2030")),
        BorderBrush = new SolidColorBrush(Color.Parse(primary ? "#4F74F3" : "#283148")),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(10, 5)
    };

    public void Reconnect() => _vncView.Reconnect();
    public void FitResolution() => _vncView.FitResolution();
    public void Dispose() => _vncView.Dispose();
}

using System.Globalization;
using Avalonia.Data.Converters;
using VDesk.Domain;

namespace VDesk.UI.Shared.Controls;

public sealed class UpperTransportConverter : IValueConverter
{
    public static readonly UpperTransportConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is TransportKind kind
            ? kind switch
            {
                TransportKind.Rdp => "RDP",
                TransportKind.Ssh => "SSH",
                TransportKind.Vnc => "VNC",
                TransportKind.Sftp => "SFTP",
                TransportKind.Ftp => "FTP",
                TransportKind.HyperVConsole => "Hyper-V (2179)",
                TransportKind.LocalPty => "Local PTY",
                _ => kind.ToString().ToUpperInvariant()
            }
            : value?.ToString();

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

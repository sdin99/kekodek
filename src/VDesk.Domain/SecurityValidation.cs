using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace VDesk.Domain;

public sealed class VaultLockedException : InvalidOperationException
{
    public VaultLockedException()
        : base("The credential vault is locked. Unlock with the master password before accessing secrets.")
    {
    }
}

public static partial class SecurityValidator
{
    [GeneratedRegex(@"^[a-fA-F0-9]{12,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerIdHexRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CredentialIdRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9가-힣\u3040-\u30FF\u4E00-\u9FFF._ ()-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeResourceNameRegex();

    [GeneratedRegex(@"(?i)(password|passwd|secret|token|authorization)\s*[:=]\s*([^\s,;""']+)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"(?i)([a-z]:\\Users\\)([^\\]+)(\\)", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserPathRegex();

        public static string ValidateContainerId(string? id, string paramName = "containerId")
    {
        if (string.IsNullOrWhiteSpace(id) || !ContainerIdHexRegex().IsMatch(id.Trim()))
        {
            throw new ArgumentException($"Invalid hexadecimal container identifier for '{paramName}'.", paramName);
        }

        return id.Trim().ToLowerInvariant();
    }

    public static string ValidateCredentialId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || !CredentialIdRegex().IsMatch(id))
        {
            throw new ArgumentException("Invalid credential identifier format.", nameof(id));
        }

        return id;
    }

    /// <summary>
    /// Strict GUID validation that makes WQL injection mathematically impossible.
    /// </summary>
    public static string ValidateGuid(string? raw, string paramName = "id")
    {
        if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParse(raw.Trim(), out var parsed) || parsed == Guid.Empty)
        {
            throw new ArgumentException($"Invalid GUID value for '{paramName}'.", paramName);
        }

        return parsed.ToString("D").ToUpperInvariant();
    }

    public static string ValidateSafeResourceName(string? name, string paramName = "name")
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException($"'{paramName}' cannot be empty.", paramName);
        }

        var trimmed = name.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) || !SafeResourceNameRegex().IsMatch(trimmed))
        {
            throw new ArgumentException(
                $"'{paramName}' contains disallowed characters or invalid length (1-64 allowed).",
                paramName);
        }

        return trimmed;
    }

        public static string ValidateIpv4OrCidr(string? raw, string paramName = "remoteIp")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException($"'{paramName}' cannot be empty.", paramName);
        }

        var trimmed = raw.Trim();
        var slashIdx = trimmed.IndexOf('/');
        if (slashIdx < 0)
        {
            return ValidateIpv4HostAddress(trimmed, paramName);
        }

        var ipPart = trimmed[..slashIdx];
        var prefixPart = trimmed[(slashIdx + 1)..];
        if (!IPAddress.TryParse(ipPart, out var parsed) ||
            parsed.AddressFamily != AddressFamily.InterNetwork ||
            !int.TryParse(prefixPart, out var prefix) ||
            prefix is < 0 or > 32)
        {
            throw new ArgumentException($"Invalid IPv4 CIDR notation for '{paramName}'.", paramName);
        }

        return $"{parsed}/{prefix}";
    }

    public static string ValidateIpv4HostAddress(string? ip, string paramName = "ip")
    {
        if (string.IsNullOrWhiteSpace(ip) ||
            !IPAddress.TryParse(ip.Trim(), out var parsed) ||
            parsed.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.Any.Equals(parsed) ||
            IPAddress.Broadcast.Equals(parsed))
        {
            throw new ArgumentException($"Invalid IPv4 host address for '{paramName}'.", paramName);
        }

        return parsed.ToString();
    }

    public static string ValidateHostOrAddress(string? rawHost, string paramName = "host")
    {
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            throw new ArgumentException($"'{paramName}' cannot be empty.", paramName);
        }

        var trimmed = rawHost.Trim();
        if (trimmed.Length > 253 || trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '?' or '#'))
        {
            throw new ArgumentException($"Invalid host or IP address for '{paramName}'.", paramName);
        }

        return trimmed;
    }

    public static int ValidatePort(int port, string paramName = "port")
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(paramName, "Port must be between 1 and 65535.");
        }

        return port;
    }

    public static string ValidateSafeFilePath(
        string? path,
        IReadOnlyCollection<string> allowedExtensions,
        bool mustExist,
        string paramName = "path")
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
        {
            throw new ArgumentException($"File path '{paramName}' is empty or invalid.", paramName);
        }

        var trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new ArgumentException("UNC and Win32 device paths are not permitted.", paramName);
        }

        if (ContainsDotDotSegment(trimmed))
        {
            throw new ArgumentException("Relative path traversal segments ('..') are not permitted.", paramName);
        }

        var full = Path.GetFullPath(trimmed);
        if (!Path.IsPathFullyQualified(full))
        {
            throw new ArgumentException("Path must be fully qualified.", paramName);
        }

        var ext = Path.GetExtension(full);
        if (allowedExtensions.Count > 0 &&
            !allowedExtensions.Any(a => string.Equals(a, ext, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                $"Extension '{ext}' is not allowed. Expected: {string.Join(", ", allowedExtensions)}.",
                paramName);
        }

        if (File.Exists(full))
        {
            var attrs = File.GetAttributes(full);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new ArgumentException("Symbolic links and reparse points are rejected for security.", paramName);
            }
        }
        else if (mustExist)
        {
            throw new FileNotFoundException($"Required file does not exist: {full}", full);
        }

        return full;
    }

    public static string ValidateSafeDirectoryPath(string? path, string paramName = "directoryPath")
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
        {
            throw new ArgumentException($"Directory path '{paramName}' is empty or invalid.", paramName);
        }

        var trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || ContainsDotDotSegment(trimmed))
        {
            throw new ArgumentException("UNC, device, or traversal paths are not permitted.", paramName);
        }

        var full = Path.GetFullPath(trimmed);
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(winDir) &&
            full.StartsWith(winDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Cannot target the operating system directory.", paramName);
        }

        if (Directory.Exists(full))
        {
            var attrs = File.GetAttributes(full);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new ArgumentException("Directory reparse points/junctions are rejected for security.", paramName);
            }
        }

        return full;
    }

    public static string EscapePowerShellSingleQuoted(string value)
    {
        if (value.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            throw new ArgumentException("Control characters are forbidden in script literals.", nameof(value));
        }

        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    public static string RedactSensitiveText(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var step1 = SecretKeyValueRegex().Replace(input, "$1=[REDACTED]");
        return WindowsUserPathRegex().Replace(step1, "$1<redacted>$3");
    }

    private static bool ContainsDotDotSegment(string rawPath)
    {
        var segments = rawPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s => s == "..");
    }
}



using VDesk.Domain;

namespace VDesk.Engines.Wsl;

public sealed record ParsedWslDistro(string Name, ResourceState State, int Version, bool IsDefault);

public static class WslOutputParser
{
    public static IReadOnlyList<ParsedWslDistro> ParseListVerbose(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)) return [];

        // Strip any stray UTF-16 null chars if console encoding ever leaked
        var cleaned = rawOutput.Replace("\0", string.Empty, StringComparison.Ordinal);
        var list = new List<ParsedWslDistro>();

        using var reader = new StringReader(cleaned);
        string? line;
        var isFirstNonEmpty = true;

        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            // Skip header row (e.g. "NAME STATE VERSION")
            if (isFirstNonEmpty)
            {
                isFirstNonEmpty = false;
                if (trimmed.Contains("VERSION", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("STATE", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            var isDefault = trimmed.StartsWith('*');
            if (isDefault) trimmed = trimmed[1..].TrimStart();

            var tokens = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 3) continue;
            if (!int.TryParse(tokens[^1], out var wslVer)) continue;

            var stateRaw = tokens[^2];
            var name = string.Join(' ', tokens[..^2]);

            // Exclude Docker Desktop internal utility VMs if desired? Keep visible or mark cleanly; validate safe name
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['\'', '"', ';', '|', '&', '\r', '\n']) >= 0)
            {
                continue;
            }

            var state = stateRaw.ToLowerInvariant() switch
            {
                "running" => ResourceState.Running,
                "stopped" => ResourceState.Off,
                "installing" or "starting" => ResourceState.Starting,
                _ => ResourceState.Off
            };

            list.Add(new ParsedWslDistro(name, state, wslVer, isDefault));
        }

        return list;
    }
}

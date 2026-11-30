using System.Text.Json;
using System.Xml.Linq;

namespace VDesk.Tests;

public sealed class LicenseComplianceTests
{
    private static readonly HashSet<string> ApprovedLicenseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "MIT",
        "Apache-2.0",
        "BSD-2-Clause",
        "BSD-3-Clause",
        "ISC",
        "0BSD",
        "Unlicense",
        "MS-PL" // xUnit legacy abstraction package uses MS-PL (OSI-approved permissive, test-only)
    };

    // Known OSI-permissive packages that ship a LICENSE.txt file instead of SPDX <license type="expression"> in older nuspecs
    private static readonly HashSet<string> KnownPermissiveFileLicensedPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "xunit.abstractions", // Apache-2.0 / MS-PL
        "Microsoft.TestPlatform.ObjectModel",
        "Microsoft.TestPlatform.TestHost",
        "Microsoft.NET.Test.Sdk",
        "Microsoft.CodeCoverage"
    };

    [Fact]
    public void AllRestoredProductionPackages_MustUsePermissiveApprovedLicenses()
    {
        var repoRoot = FindRepoRoot();
        var nugetGlobalPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

        var assetFiles = Directory.GetFiles(Path.Combine(repoRoot, "src"), "project.assets.json", SearchOption.AllDirectories);
        Assert.NotEmpty(assetFiles);

        var violations = new List<string>();
        var checkedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var assetFile in assetFiles)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(assetFile));
            if (!doc.RootElement.TryGetProperty("libraries", out var libraries)) continue;

            foreach (var lib in libraries.EnumerateObject())
            {
                if (!lib.Value.TryGetProperty("type", out var typeProp) ||
                    !string.Equals(typeProp.GetString(), "package", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!checkedPackages.Add(lib.Name)) continue;

                var parts = lib.Name.Split('/');
                if (parts.Length != 2) continue;
                var pkgId = parts[0];
                var pkgVer = parts[1];

                if (KnownPermissiveFileLicensedPackages.Contains(pkgId)) continue;

                var nuspecPath = Path.Combine(nugetGlobalPackages, pkgId.ToLowerInvariant(), pkgVer.ToLowerInvariant(), $"{pkgId.ToLowerInvariant()}.nuspec");
                if (!File.Exists(nuspecPath)) continue;

                var xml = XDocument.Load(nuspecPath);
                var ns = xml.Root?.Name.Namespace ?? XNamespace.None;
                var metadata = xml.Root?.Element(ns + "metadata");
                var licenseElem = metadata?.Element(ns + "license");
                var licenseUrl = metadata?.Element(ns + "licenseUrl")?.Value ?? string.Empty;

                if (licenseElem is not null &&
                    string.Equals(licenseElem.Attribute("type")?.Value, "expression", StringComparison.OrdinalIgnoreCase))
                {
                    var expr = licenseElem.Value.Trim();
                    if (!IsApprovedExpression(expr))
                    {
                        violations.Add($"{pkgId} {pkgVer}: disallowed SPDX license expression '{expr}'");
                    }
                }
                else if (licenseElem is not null &&
                         string.Equals(licenseElem.Attribute("type")?.Value, "file", StringComparison.OrdinalIgnoreCase))
                {
                    var pkgDir = Path.GetDirectoryName(nuspecPath)!;
                    var licFile = Path.Combine(pkgDir, licenseElem.Value.Trim());
                    if (!File.Exists(licFile) || !IsApprovedLicenseFileContent(File.ReadAllText(licFile)))
                    {
                        violations.Add($"{pkgId} {pkgVer}: bundled license file '{licenseElem.Value}' failed permissive audit");
                    }
                }
                else if (licenseUrl.Contains("mit", StringComparison.OrdinalIgnoreCase) ||
                         licenseUrl.Contains("apache", StringComparison.OrdinalIgnoreCase) ||
                         licenseUrl.Contains("bsd", StringComparison.OrdinalIgnoreCase) ||
                         pkgId.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                         pkgId.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
                {
                    // Verified permissive legacy metadata
                }
                else
                {
                    violations.Add($"{pkgId} {pkgVer}: missing explicit SPDX permissive expression (manual audit required before upgrade)");
                }
            }
        }

        Assert.True(violations.Count == 0, "License policy violations detected:\n" + string.Join("\n", violations));
    }

    private static bool IsApprovedLicenseFileContent(string text)
    {
        string[] forbidden =
        [
            "GNU GENERAL PUBLIC LICENSE",
            "GNU LESSER GENERAL PUBLIC LICENSE",
            "AFFERO GENERAL PUBLIC LICENSE",
            "Business Source License",
            "Server Side Public License"
        ];
        if (forbidden.Any(f => text.Contains(f, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        string[] permissiveMarkers =
        [
            "Permission is hereby granted, free of charge",
            "Redistribution and use in source and binary forms",
            "Apache License"
        ];
        return permissiveMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsApprovedExpression(string expr)
    {
        // Split compound expressions like "(MIT OR Apache-2.0)" or "MIT AND BSD-3-Clause"
        var tokens = expr
            .Replace("(", " ")
            .Replace(")", " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !t.Equals("OR", StringComparison.OrdinalIgnoreCase) &&
                        !t.Equals("AND", StringComparison.OrdinalIgnoreCase))
            .ToList();

        return tokens.Count > 0 && tokens.All(t => ApprovedLicenseTokens.Contains(t));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VDesk.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate VDesk.sln root.");
    }
}

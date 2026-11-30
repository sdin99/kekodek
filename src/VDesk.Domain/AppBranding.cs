using System.Reflection;

namespace VDesk.Domain;

public static class AppBranding
{
    public const string LegacyAppId = "dev.vdesk.client";
    public const string LegacyDataFolderName = "VDesk";

    public static string DisplayName { get; } = ReadMetadata("AppDisplayName", "Kekodek");
    public static string AppId { get; } = ReadMetadata("AppId", "dev.kekodek.client");
    public static string DataFolderName { get; } = ReadMetadata("AppDataFolderName", "Kekodek");

    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), DataFolderName);

    public static string LegacyDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), LegacyDataFolderName);

    /// <summary>
    /// Seamlessly migrates existing user workspace, SSH known_hosts, and encrypted Vault secrets
    /// from legacy %APPDATA%\VDesk to %APPDATA%\Kekodek on first launch without deleting the original backup.
    /// Rejects symbolic links / reparse points at every step.
    /// </summary>
    public static bool MigrateLegacyDataDirectoryIfNeeded(
        string? targetDirOverride = null,
        string? legacyDirOverride = null,
        Action<string>? directoryHardener = null,
        Action<string>? fileHardener = null)
    {
        var targetDir = targetDirOverride ?? DataDirectory;
        var legacyDir = legacyDirOverride ?? LegacyDataDirectory;

        if (string.Equals(Path.GetFullPath(targetDir), Path.GetFullPath(legacyDir), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Directory.Exists(legacyDir))
        {
            return false;
        }

        var legacyInfo = new DirectoryInfo(legacyDir);
        if ((legacyInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        // Only auto-migrate when the new Kekodek directory has no workspace.json or vault.key.json yet.
        var targetWorkspace = Path.Combine(targetDir, "workspace.json");
        var targetVaultKey = Path.Combine(targetDir, "vault", "vault.key.json");
        if (File.Exists(targetWorkspace) || File.Exists(targetVaultKey))
        {
            return false;
        }

        Directory.CreateDirectory(targetDir);
        directoryHardener?.Invoke(targetDir);

        var copiedAny = false;
        foreach (var rootFile in new[] { "workspace.json", "known_hosts.json" })
        {
            var src = Path.Combine(legacyDir, rootFile);
            var dst = Path.Combine(targetDir, rootFile);
            if (TryCopySafeRegularFile(src, dst, fileHardener))
            {
                copiedAny = true;
            }
        }

        var legacyVault = Path.Combine(legacyDir, "vault");
        if (Directory.Exists(legacyVault))
        {
            var legacyVaultInfo = new DirectoryInfo(legacyVault);
            if ((legacyVaultInfo.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                var targetVault = Path.Combine(targetDir, "vault");
                Directory.CreateDirectory(targetVault);
                directoryHardener?.Invoke(targetVault);

                foreach (var srcFile in Directory.EnumerateFiles(legacyVault))
                {
                    var name = Path.GetFileName(srcFile);
                    if (!name.EndsWith(".vsec", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(name, "vault.key.json", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var dstFile = Path.Combine(targetVault, name);
                    if (TryCopySafeRegularFile(srcFile, dstFile, fileHardener))
                    {
                        copiedAny = true;
                    }
                }
            }
        }

        return copiedAny;
    }

    private static bool TryCopySafeRegularFile(string src, string dst, Action<string>? fileHardener)
    {
        if (!File.Exists(src) || File.Exists(dst))
        {
            return false;
        }

        var info = new FileInfo(src);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        File.Copy(src, dst, overwrite: false);
        fileHardener?.Invoke(dst);
        return true;
    }

    private static string ReadMetadata(string key, string fallback)
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppBranding).Assembly;
        var val = asm
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.Ordinal))
            ?.Value;
        return string.IsNullOrWhiteSpace(val) ? fallback : val;
    }
}

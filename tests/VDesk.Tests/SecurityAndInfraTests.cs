using System.Security.Cryptography;
using System.Text;
using VDesk.Domain;
#if WINDOWS_TESTS
using VDesk.Engines.HyperV;
using VDesk.Infrastructure.Windows;
#endif

namespace VDesk.Tests;

public sealed class SecurityAndInfraTests
{
    [Fact]
    public void StandardPreset_BlocksDrivePrinterSmartCardAndMicByDefault()
    {
        var standard = SessionSecurityPolicy.FromPreset(SecurityPreset.Standard);
        Assert.False(standard.AllowDrives);
        Assert.False(standard.AllowPrinters);
        Assert.False(standard.AllowSmartCards);
        Assert.False(standard.AllowComPorts);
        Assert.False(standard.AllowAudioRecording);
        Assert.True(standard.VerifyServerIdentity);
    }

    [Theory]
    [InlineData("' OR Name LIKE '%' --")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("5EBDFB02-A321-44AD-A9AE-5EFC42A1B7FD; DROP")]
    public void ValidateGuid_RejectsWqlInjectionPayloads(string malicious)
    {
        Assert.Throws<ArgumentException>(() => SecurityValidator.ValidateGuid(malicious));
    }

    [Theory]
    [InlineData("vm'; calc.exe #")]
    [InlineData(@"..\..\Windows\System32")]
    [InlineData("vm$(whoami)")]
    public void ValidateSafeResourceName_RejectsCommandAndTraversalPayloads(string malicious)
    {
        Assert.Throws<ArgumentException>(() => SecurityValidator.ValidateSafeResourceName(malicious));
    }

    [Theory]
    [InlineData(@"\\evil-server\share\boot.iso")]
    [InlineData(@"C:\Hyper-V\..\..\Windows\System32\cmd.exe")]
    [InlineData(@"C:\ISOs\installer.exe")]
    public void ValidateSafeFilePath_RejectsUncTraversalAndWrongExtension(string badPath)
    {
        Assert.Throws<ArgumentException>(() =>
            SecurityValidator.ValidateSafeFilePath(badPath, [".iso"], mustExist: false));
    }

    [Fact]
    public void RedactSensitiveText_MasksSecretsAndWindowsUserProfilePaths()
    {
        var raw = @"Failed for C:\Users\alice\AppData\Roaming\VDesk with password=SuperSecret123! token: abc999";
        var redacted = SecurityValidator.RedactSensitiveText(raw);

        Assert.DoesNotContain("SuperSecret123!", redacted);
        Assert.DoesNotContain("abc999", redacted);
        Assert.DoesNotContain(@"\alice\", redacted);
        Assert.Contains(@"C:\Users\<redacted>\", redacted);
    }

#if WINDOWS_TESTS
    [Fact]
    public async Task WindowsVault_EncryptsWithDpapiAndAad_AndRejectsFileSwap()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"vdesk-vault-test-{Guid.NewGuid():N}");
        try
        {
            using var vault = new WindowsVaultService(tempDir);

            // Verify NTFS ACL inheritance was stripped on vault directory
            var acl = new DirectoryInfo(tempDir).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);

            const string secretA = "SshKey-Passphrase-Alpha-9988!";
            await vault.SetSecretAsync("cred_alpha", secretA);
            await vault.SetSecretAsync("cred_beta", "Other-Secret");

            var rawBlob = await File.ReadAllBytesAsync(Path.Combine(tempDir, "cred_alpha.vsec"));
            Assert.DoesNotContain("Alpha-9988", Encoding.UTF8.GetString(rawBlob));

            var roundTrip = await vault.GetSecretAsync("cred_alpha");
            Assert.Equal(secretA, roundTrip);

            // Attempt credential swap attack: copy cred_alpha.vsec over cred_beta.vsec
            File.Copy(
                Path.Combine(tempDir, "cred_alpha.vsec"),
                Path.Combine(tempDir, "cred_beta.vsec"),
                overwrite: true);

            await Assert.ThrowsAnyAsync<CryptographicException>(() => vault.GetSecretAsync("cred_beta"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsVault_SupportsMasterPasswordLockUnlockAndIdleAutoLock()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"vdesk-vault-mp-{Guid.NewGuid():N}");
        try
        {
            using (var vault = new WindowsVaultService(tempDir, autoLockTimeout: TimeSpan.FromMilliseconds(120)))
            {
                await vault.SetSecretAsync("bank_vm", "TopSecretPin#2026");
                Assert.False(vault.HasMasterPassword);

                await vault.EnableMasterPasswordAsync("CorrectHorseBatteryStaple!");
                Assert.True(vault.HasMasterPassword);
                Assert.False(vault.IsLocked);

                vault.Lock();
                Assert.True(vault.IsLocked);
                await Assert.ThrowsAsync<VaultLockedException>(() => vault.GetSecretAsync("bank_vm"));

                // Wrong password fails cleanly
                Assert.False(await vault.UnlockAsync("WrongPassword123"));
                Assert.True(vault.IsLocked);

                // Correct password unlocks and preserves pre-existing secret
                Assert.True(await vault.UnlockAsync("CorrectHorseBatteryStaple!"));
                Assert.Equal("TopSecretPin#2026", await vault.GetSecretAsync("bank_vm"));

                // Idle timeout auto-wipes key in memory
                await Task.Delay(200);
                Assert.True(vault.IsLocked);
                await Assert.ThrowsAsync<VaultLockedException>(() => vault.GetSecretAsync("bank_vm"));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsHostMonitor_ReturnsValidMemoryAndCpuBounds()
    {
        var monitor = new WindowsHostMonitor();
        var first = await monitor.SampleAsync();
        await Task.Delay(50);
        var second = await monitor.SampleAsync();

        Assert.True(first.TotalMemoryMB > 512);
        Assert.InRange(second.CpuPercent, 0, 100);
    }

    [Fact]
    public async Task LegacyVDeskAppDataAndDpapiVault_MigrateAndUnlockSeamlesslyInKekodek()
    {
        var legacyRoot = Path.Combine(Path.GetTempPath(), $"legacy-vdesk-{Guid.NewGuid():N}");
        var targetRoot = Path.Combine(Path.GetTempPath(), $"target-kekodek-{Guid.NewGuid():N}");
        try
        {
            var legacyVaultDir = Path.Combine(legacyRoot, "vault");
            Directory.CreateDirectory(legacyVaultDir);
            await File.WriteAllTextAsync(Path.Combine(legacyRoot, "workspace.json"), """{"schemaVersion":2}""");

            // Simulate a pre-existing VDesk vault encrypted with legacy DPAPI entropy ("VDesk.Vault.DPAPI.v1:dev.vdesk.client")
            var dek = RandomNumberGenerator.GetBytes(32);
            var legacyEntropy = Encoding.UTF8.GetBytes("VDesk.Vault.DPAPI.v1:dev.vdesk.client");
            var legacyWrapped = ProtectedData.Protect(dek, legacyEntropy, DataProtectionScope.CurrentUser);
            await File.WriteAllTextAsync(
                Path.Combine(legacyVaultDir, "vault.key.json"),
                $$"""{"Mode":"dpapi","Iterations":0,"WrappedDekBase64":"{{Convert.ToBase64String(legacyWrapped)}}"}""");

            // Encrypt a legacy secret blob ("legacy_cred.vsec") using that DEK
            const string credentialId = "legacy_cred";
            const string expectedSecret = "Migrated-From-VDesk-2026!";
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var plain = Encoding.UTF8.GetBytes(expectedSecret);
            var cipher = new byte[plain.Length];
            using (var aes = new AesGcm(dek, 16))
            {
                aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(credentialId));
            }
            var blob = new byte[1 + 12 + 16 + cipher.Length];
            blob[0] = 1;
            Buffer.BlockCopy(nonce, 0, blob, 1, 12);
            Buffer.BlockCopy(tag, 0, blob, 13, 16);
            Buffer.BlockCopy(cipher, 0, blob, 29, cipher.Length);
            await File.WriteAllBytesAsync(Path.Combine(legacyVaultDir, $"{credentialId}.vsec"), blob);

            // Migrate legacy VDesk folder -> Kekodek folder
            Assert.Equal("Kekodek", AppBranding.DisplayName);
            Assert.Equal("dev.kekodek.client", AppBranding.AppId);
            var migrated = AppBranding.MigrateLegacyDataDirectoryIfNeeded(targetRoot, legacyRoot);
            Assert.True(migrated);
            Assert.True(File.Exists(Path.Combine(targetRoot, "workspace.json")));

            // Open migrated vault with Kekodek WindowsVaultService and verify seamless decryption
            using var kekodekVault = new WindowsVaultService(Path.Combine(targetRoot, "vault"));
            var unlockedSecret = await kekodekVault.GetSecretAsync(credentialId);
            Assert.Equal(expectedSecret, unlockedSecret);
        }
        finally
        {
            if (Directory.Exists(legacyRoot)) Directory.Delete(legacyRoot, recursive: true);
            if (Directory.Exists(targetRoot)) Directory.Delete(targetRoot, recursive: true);
        }
    }

    [Fact]
    public async Task HyperVEngine_RejectsWqlInjectionAndRunsDiagnosticsSafely()
    {
        var engine = new HyperVRuntimeEngine();
        await Assert.ThrowsAsync<ArgumentException>(() => engine.StartAsync("not-a-guid' OR 1=1"));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.ApplySnapshotAsync(Guid.NewGuid().ToString(), "bad-snap'"));

        var checks = await engine.DiagnoseAsync();
        Assert.NotEmpty(checks);
    }
#endif
}

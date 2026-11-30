using System.Text.Json;
using VDesk.Application.Localization;
using VDesk.Transports.Ssh;

namespace VDesk.Tests;

public sealed class SshAndLocaleParityTests
{
    [Fact]
    public void AllFourLocales_HaveIdenticalTranslationKeySets()
    {
        var asm = typeof(LocalizationService).Assembly;
        var localeResources = asm.GetManifestResourceNames()
            .Where(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n)
            .ToList();

        Assert.Equal(4, localeResources.Count);

        HashSet<string>? baselineKeys = null;
        foreach (var res in localeResources)
        {
            using var stream = asm.GetManifestResourceStream(res)!;
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
            var keys = dict.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

            baselineKeys ??= keys;
            Assert.Equal(baselineKeys.Count, keys.Count);
            Assert.Subset(baselineKeys, keys);
        }
    }

    [Fact]
    public void EnglishLocaleCatalog_AndWorkbenchItems_ContainZeroHangulCharacters()
    {
        var loc = new LocalizationService("en");
        try
        {
            var asm = typeof(LocalizationService).Assembly;
            var enRes = asm.GetManifestResourceNames().Single(n => n.EndsWith("en-US.json", StringComparison.OrdinalIgnoreCase));
            using var stream = asm.GetManifestResourceStream(enRes)!;
            var enDict = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;

            foreach (var (key, val) in enDict)
            {
                Assert.False(
                    System.Text.RegularExpressions.Regex.IsMatch(val, @"[\uAC00-\uD7A3]"),
                    $"en-US.json key '{key}' unexpectedly contains Korean text: '{val}'");
            }

            // Verify NodeItemViewModel & SessionTabViewModel localized badges/states in English mode
            var remoteNode = new VDesk.Domain.ConnectionNode
            {
                Name = "hubdb",
                Host = "192.168.0.79",
                Port = 20992,
                Transport = VDesk.Domain.TransportKind.Ssh,
                SecurityPolicy = VDesk.Domain.SessionSecurityPolicy.FromPreset(VDesk.Domain.SecurityPreset.Standard)
            };
            var nodeVm = new VDesk.UI.Shared.ViewModels.NodeItemViewModel(remoteNode, null);
            Assert.Equal("Remote", nodeVm.StatePillText);
            Assert.Equal("Standard", nodeVm.SecurityBadge);

            using var tabVm = new VDesk.UI.Shared.ViewModels.SessionTabViewModel(remoteNode, null, "Connected");
            Assert.Equal("Standard", tabVm.PresetShortBadge);
            Assert.DoesNotMatch(@"[\uAC00-\uD7A3]", tabVm.SecurityShieldText);

            // Live switch back to Korean updates badges dynamically
            loc.SetLanguage("ko");
            nodeVm.RefreshLocalizedTexts();
            tabVm.RefreshLocalizedTexts();
            Assert.Equal("원격", nodeVm.StatePillText);
            Assert.Equal("표준", nodeVm.SecurityBadge);
            Assert.Equal("표준", tabVm.PresetShortBadge);
        }
        finally
        {
            loc.SetLanguage("auto");
        }
    }

    [Fact]
    public void KnownHostsStore_EnforcesTofuAndBlocksChangedMitmHostKeys()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"vdesk-kh-{Guid.NewGuid():N}.json");
        try
        {
            var store = new KnownHostsStore(tempFile);
            byte[] keyV1 = [1, 2, 3, 4, 5, 6, 7, 8, 9];
            byte[] keyAttacker = [9, 9, 9, 9, 9, 9, 9, 9, 9];

            var first = store.Evaluate("192.168.0.42", 22, "ssh-ed25519", keyV1);
            Assert.Equal(HostKeyCheckStatus.UnknownFirstSeen, first.Status);

            store.PinHostKey("192.168.0.42", 22, "ssh-ed25519", first.PresentedFingerprint);
            var second = store.Evaluate("192.168.0.42", 22, "ssh-ed25519", keyV1);
            Assert.Equal(HostKeyCheckStatus.TrustedMatch, second.Status);

            var mitm = store.Evaluate("192.168.0.42", 22, "ssh-ed25519", keyAttacker);
            Assert.Equal(HostKeyCheckStatus.MismatchDanger, mitm.Status);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void SshConfigImporter_ImportsSafeHostsAndIgnoresProxyCommandRce()
    {
        const string sampleConfig = """
            Host *
                ServerAliveInterval 60

            Host pve-homelab
                HostName 192.168.0.42
                User root
                Port 2222
                ProxyCommand powershell.exe -Command calc.exe

            Host evil;rm -rf
                HostName 10.0.0.5
            """;

        var imported = SshConfigImporter.ParseConfigText(sampleConfig);
        Assert.Single(imported);
        Assert.Equal("pve-homelab", imported[0].Alias);
        Assert.Equal("192.168.0.42", imported[0].HostName);
        Assert.Equal(2222, imported[0].Port);
        Assert.Equal("root", imported[0].User);
    }

    [Fact]
    public void VtScreenBuffer_HandlesInlineShellEditingAndAlternateScreenForVim()
    {
        var vt = new VtScreenBuffer(80, 24);

        // Simulate bash prompt + typing "lsx" + backspace (\b\x1b[K) -> "ls"
        vt.Feed("\x1b[01;32muser@ubuntu\x1b[0m:~$ lsx\b\x1b[K");
        Assert.Equal("user@ubuntu:~$ ls", vt.DumpScreenText());

        // Enter vim alternate screen (?1049h), draw vim content, then exit (?1049l) -> original shell prompt restored!
        vt.Feed("\x1b[?1049h\x1b[H~ VIM BUFFER ~");
        Assert.Contains("VIM BUFFER", vt.DumpScreenText());

        vt.Feed("\x1b[?1049l");
        Assert.Equal("user@ubuntu:~$ ls", vt.DumpScreenText());
    }

    [Fact]
    public void VtScreenBuffer_TracksRowVersionsWideCjkDecGraphicsAndBracketedPaste()
    {
        var vt = new VtScreenBuffer(40, 10);
        var initialRow0Version = vt.GetRowVersion(0);
        var initialRow1Version = vt.GetRowVersion(1);

        // Wide Korean glyphs advance cursor by 2 columns and leave clean DumpScreenText()
        vt.Feed("한글ABC");
        Assert.NotEqual(initialRow0Version, vt.GetRowVersion(0));
        Assert.Equal(initialRow1Version, vt.GetRowVersion(1));
        Assert.True(vt.GetVisibleCell(0, 1, 0).IsWideContinuation);
        Assert.True(vt.GetVisibleCell(0, 3, 0).IsWideContinuation);
        Assert.Equal(7, vt.CursorCol);
        Assert.Equal("한글ABC", vt.DumpScreenText());

        // DEC Special Graphics charset ESC ( 0 maps box-drawing runes (htop/tmux/nmtui) and ESC ( B restores ASCII
        vt.Feed("\r\n\x1b(0lqqk\x1b(B OK");
        Assert.Contains("┌──┐ OK", vt.DumpScreenText());

        // Bracketed paste mode toggle (?2004h / ?2004l)
        Assert.False(vt.BracketedPasteMode);
        vt.Feed("\x1b[?2004h");
        Assert.True(vt.BracketedPasteMode);
        vt.Feed("\x1b[?2004l");
        Assert.False(vt.BracketedPasteMode);
    }

    [Fact]
    public void VtScreenBuffer_PreservesRowReferencesAndVersionsAcrossScrollAndPrioritizesAeadSshCiphers()
    {
        var vt = new VtScreenBuffer(40, 5);
        vt.Feed("Line-0\r\nLine-1\r\nLine-2\r\nLine-3\r\nLine-4");

        var row1Before = vt.GetVisibleRow(1, 0)!;
        var row1VersionBefore = row1Before.Version;

        // Scrolling 1 line up must shift row1 -> row0 by reference with zero cache/version invalidation!
        vt.Feed("\r\nLine-5");
        var row0After = vt.GetVisibleRow(0, 0)!;
        Assert.Same(row1Before, row0After);
        Assert.Equal(row1VersionBefore, row0After.Version);
        Assert.Equal(1, vt.ScrollbackCount);

        // SshAuthBuilder prioritizes hardware AEAD ciphers & Curve25519 KEX
        var node = new VDesk.Domain.ConnectionNode
        {
            Name = "ssh-fast",
            Transport = VDesk.Domain.TransportKind.Ssh,
            Host = "10.0.0.5",
            Port = 22,
            Username = "ubuntu"
        };
        var (info, disposables) = SshAuthBuilder.BuildConnectionInfo(node, "pw123");
        try
        {
            Assert.Equal("aes128-gcm@openssh.com", info.Encryptions.Keys.First());
            Assert.Equal("curve25519-sha256", info.KeyExchangeAlgorithms.Keys.First());
        }
        finally
        {
            foreach (var d in disposables) d.Dispose();
        }
    }
}

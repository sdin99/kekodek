using VDesk.Domain;
#if WINDOWS_TESTS
using VDesk.Engines.HyperV;
using VDesk.Transports.Rdp.Windows;
#endif

namespace VDesk.Tests;

public sealed class RdpTransportTests
{
#if WINDOWS_TESTS
    [Fact]
    public void HyperVConsole_IsolatedPolicy_BuildsSafeVmbusParametersAndBlocksRedirections()
    {
        var vmGuid = Guid.NewGuid().ToString();
        var node = new ConnectionNode
        {
            Name = "Isolated-VM",
            Transport = TransportKind.HyperVConsole,
            Host = "localhost",
            Port = 2179,
            SecurityPolicy = SessionSecurityPolicy.FromPreset(SecurityPreset.Isolated),
            Runtime = new RuntimeBinding { EngineId = "hyperv", ResourceId = vmGuid }
        };

        var p = RdpConnectionParameterBuilder.Build(node);
        Assert.Equal("localhost", p.Server);
        Assert.Equal(2179, p.Port);
        Assert.EndsWith(";EnhancedMode=1", p.PreconnectionBlob);
        Assert.False(p.NegotiateSecurityLayer);
        Assert.False(p.RedirectClipboard);
        Assert.False(p.RedirectDrives);
        Assert.False(p.RedirectPrinters);
        Assert.False(p.RedirectSmartCards);
        Assert.False(p.RedirectDevices);
        Assert.False(p.AudioCaptureRedirectionMode);

        // Custom policy with USB enabled maps RedirectDevices = true cleanly
        var usbNode = node with
        {
            SecurityPolicy = node.SecurityPolicy with { Preset = SecurityPreset.Custom, AllowUsbDevices = true, AllowDrives = true }
        };
        var usbParams = RdpConnectionParameterBuilder.Build(usbNode);
        Assert.True(usbParams.RedirectDevices);
        Assert.True(usbParams.RedirectDrives);

        // Basic mode toggle strips EnhancedMode=1 for Linux/BIOS guests
        var basic = RdpConnectionParameterBuilder.Build(node, overrideEnhancedMode: false);
        Assert.DoesNotContain("EnhancedMode", basic.PreconnectionBlob);
    }

    [Fact]
    public void ViewportAspectRatio_PreventsHorizontalSquishingAndFillsMatchingAspect()
    {
        // 1. 4:3 Basic console (1024x768) inside 16:9 fullscreen monitor (1920x1080) -> pillarboxed 1440x1080 at X=240
        var pillar = RdpNativeSessionView.ComputeViewportBounds(1920, 1080, 1024, 768, preserveAspectRatio: true);
        Assert.Equal((240, 0, 1440, 1080), pillar);

        // 2. 16:9 remote desktop (1920x1080) inside narrow center pane (820x750) -> letterboxed 820x461 at Y=144 (no horizontal squishing!)
        var letter = RdpNativeSessionView.ComputeViewportBounds(820, 750, 1920, 1080, preserveAspectRatio: true);
        Assert.Equal(0, letter.X);
        Assert.Equal(820, letter.Width);
        Assert.Equal(461, letter.Height);
        Assert.Equal(144, letter.Y);

        // 3. Matching 16:9 resolution (1920x1080 inside 1920x1080) -> 100% edge-to-edge full bleed
        var exact = RdpNativeSessionView.ComputeViewportBounds(1920, 1080, 1920, 1080, preserveAspectRatio: true);
        Assert.Equal((0, 0, 1920, 1080), exact);

        // 4. Stretch mode when user explicitly unchecks PreserveAspectRatio
        var stretch = RdpNativeSessionView.ComputeViewportBounds(1920, 1080, 1024, 768, preserveAspectRatio: false);
        Assert.Equal((0, 0, 1920, 1080), stretch);
    }

    [Fact]
    public void PreLoginDisplayRenegotiation_ResizesLogonScreenSilentlyAndProtectsActiveOrInteractiveSessions()
    {
        // 1. Pre-login (LogonUI.exe) with Vault / saved credentials + maximized window (860x662 -> 2020x1242) -> renegotiate crisp native size!
        Assert.True(RdpNativeSessionView.ShouldRenegotiatePreLoginDisplay(
            hadActiveSession: true,
            loginCompleted: false,
            isReconnecting: false,
            isBasicConsole: false,
            usedSilentAuth: true,
            currentRemoteWidth: 860,
            currentRemoteHeight: 662,
            targetWidth: 2020,
            targetHeight: 1242));

        // 2. Tiny jitter (< 48px) does not trigger unnecessary pre-login reconnects
        Assert.False(RdpNativeSessionView.ShouldRenegotiatePreLoginDisplay(
            hadActiveSession: true,
            loginCompleted: false,
            isReconnecting: false,
            isBasicConsole: false,
            usedSilentAuth: true,
            currentRemoteWidth: 1280,
            currentRemoteHeight: 800,
            targetWidth: 1300,
            targetHeight: 812));

        // 3. Post-login sessions use dynamic DisplayControl channel and never force-reconnect
        Assert.False(RdpNativeSessionView.ShouldRenegotiatePreLoginDisplay(
            hadActiveSession: true,
            loginCompleted: true,
            isReconnecting: false,
            isBasicConsole: false,
            usedSilentAuth: true,
            currentRemoteWidth: 860,
            currentRemoteHeight: 662,
            targetWidth: 2020,
            targetHeight: 1242));

        // 4. Interactive-prompt sessions do not trigger duplicate password dialogs before login
        Assert.False(RdpNativeSessionView.ShouldRenegotiatePreLoginDisplay(
            hadActiveSession: true,
            loginCompleted: false,
            isReconnecting: false,
            isBasicConsole: false,
            usedSilentAuth: false,
            currentRemoteWidth: 860,
            currentRemoteHeight: 662,
            targetWidth: 2020,
            targetHeight: 1242));
    }

    [Fact]
    public void RemoteMobileScancodeBuilder_MapsAsciiSymbolsModifiersAndHangulToggleCleanly()
    {
        // 1. Shifted symbol '@' (key '2' = 0x03 wrapped in Left Shift 0x2A)
        Assert.True(RdpNativeSessionView.TryBuildScancodeChord("@", ctrl: false, shift: false, alt: false, win: false, out var atUp, out var atData));
        Assert.Equal([0, 0, -1, -1], atUp);
        Assert.Equal([0x002A0001, 0x00030001, unchecked((int)0xC0030001), unchecked((int)0xC02A0001)], atData);

        // 2. Sticky Ctrl+C ('c' = 0x2E wrapped in Left Ctrl 0x1D, without spurious Shift)
        Assert.True(RdpNativeSessionView.TryBuildScancodeChord("c", ctrl: true, shift: false, alt: false, win: false, out var ccUp, out var ccData));
        Assert.Equal([0, 0, -1, -1], ccUp);
        Assert.Equal([0x001D0001, 0x002E0001, unchecked((int)0xC02E0001), unchecked((int)0xC01D0001)], ccData);

        // 3. Korean Hangul toggle ('Hangul' -> extended Right-Alt 0x01380001)
        Assert.True(RdpNativeSessionView.TryBuildScancodeChord("Hangul", ctrl: false, shift: false, alt: false, win: false, out var koUp, out var koData));
        Assert.Equal([0, -1], koUp);
        Assert.Equal([0x01380001, unchecked((int)0xC1380001)], koData);

        // 4. Composed Hangul syllable ('안') returns false so SendKeyText dispatches Unicode WM_CHAR
        Assert.False(RdpNativeSessionView.TryBuildScancodeChord("안", ctrl: false, shift: false, alt: false, win: false, out _, out _));
    }

    [Fact]
    public void HyperVWmiDiagnostics_Explains32775ClusterStorageAndGuardsInvalidStates()
    {
        // Idempotent skips prevent unnecessary 32775 errors on already-saved or already-off VMs
        Assert.True(HyperVWmiDiagnostics.ShouldSkipIdempotentStateChange(currentEnabledState: 32769, requestedState: 32769));
        Assert.True(HyperVWmiDiagnostics.ShouldSkipIdempotentStateChange(currentEnabledState: 6, requestedState: 32769));
        Assert.True(HyperVWmiDiagnostics.ShouldSkipIdempotentStateChange(currentEnabledState: 2, requestedState: 2));
        Assert.False(HyperVWmiDiagnostics.ShouldSkipIdempotentStateChange(currentEnabledState: 2, requestedState: 32769));

        // Saving an Off (3) VM throws an actionable message before hitting WMI (verified in both Korean and English)
        var scopedLoc = new VDesk.Application.Localization.LocalizationService("ko");
        var offExKo = Assert.Throws<InvalidOperationException>(() =>
            HyperVWmiDiagnostics.ValidateStatePreconditionOrThrow(currentEnabledState: 3, requestedState: 32769));
        Assert.Contains("꺼져 있는", offExKo.Message);

        var fciMsgKo = HyperVWmiDiagnostics.FormatWmiFailureMessage(
            "RequestStateChange",
            returnValue: 32775,
            requestedState: 32769,
            currentEnabledState: 2,
            hasSharedStorage: true);
        Assert.Contains("공유 클러스터 디스크", fciMsgKo);
        Assert.Contains("정상 종료", fciMsgKo);
        Assert.Contains("32775", fciMsgKo);

        scopedLoc.SetLanguage("en");
        var offExEn = Assert.Throws<InvalidOperationException>(() =>
            HyperVWmiDiagnostics.ValidateStatePreconditionOrThrow(currentEnabledState: 3, requestedState: 32769));
        Assert.Contains("Off", offExEn.Message);
        Assert.DoesNotMatch(@"[\uAC00-\uD7A3]", offExEn.Message);

        var fciMsgEn = HyperVWmiDiagnostics.FormatWmiFailureMessage(
            "RequestStateChange",
            returnValue: 32775,
            requestedState: 32769,
            currentEnabledState: 2,
            hasSharedStorage: true);
        Assert.Contains("shared cluster disks", fciMsgEn);
        Assert.Contains("Shut Down", fciMsgEn);
        Assert.DoesNotMatch(@"[\uAC00-\uD7A3]", fciMsgEn);
    }

    [Fact]
    public void ExternalRdp_EnforcesCertificateVerificationAndRejectsMaliciousHost()
    {
        var node = new ConnectionNode
        {
            Name = "External-Server",
            Transport = TransportKind.Rdp,
            Host = "10.20.30.40",
            Port = 3389,
            SecurityPolicy = SessionSecurityPolicy.FromPreset(SecurityPreset.Standard)
        };

        var p = RdpConnectionParameterBuilder.Build(node);
        Assert.True(p.NegotiateSecurityLayer);
        Assert.Equal(2u, p.AuthenticationLevel);
        Assert.False(p.RedirectDrives);

        var badNode = node with { Host = "10.0.0.1; evil" };
        Assert.Throws<ArgumentException>(() => RdpConnectionParameterBuilder.Build(badNode));
    }
#endif
}

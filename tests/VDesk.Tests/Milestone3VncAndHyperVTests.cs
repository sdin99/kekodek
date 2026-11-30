using VDesk.Domain;
using VDesk.Transports.Vnc;
#if WINDOWS_TESTS
using VDesk.Infrastructure.Windows;
#endif

namespace VDesk.Tests;

public sealed class Milestone3VncAndHyperVTests
{
    [Fact]
    public void RfbProtocolCrypto_BitReversesDesKeyAndProducesDeterministic16ByteResponse()
    {
        Assert.Equal(0x80, RfbProtocolCrypto.ReverseByteBits(0x01));
        Assert.Equal(0x40, RfbProtocolCrypto.ReverseByteBits(0x02));

        byte[] challenge = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        var resp = RfbProtocolCrypto.ComputeVncAuthResponse(challenge, "vncpass!");
        Assert.Equal(16, resp.Length);
    }

    [Fact]
    public void RfbProtocolCrypto_RejectsOutOfBoundsMaliciousServerRectangles()
    {
        RfbProtocolCrypto.ValidateRectangleBounds(0, 0, 1920, 1080, 1920, 1080);
        Assert.Throws<InvalidDataException>(() =>
            RfbProtocolCrypto.ValidateRectangleBounds(1800, 1000, 200, 200, 1920, 1080));
    }

    [Fact]
    public void ValidateIpv4OrCidr_AcceptsValidSubnetsAndRejectsInjection()
    {
        Assert.Equal("192.168.0.10", SecurityValidator.ValidateIpv4OrCidr("192.168.0.10"));
        Assert.Equal("10.0.0.0/8", SecurityValidator.ValidateIpv4OrCidr("10.0.0.0/8"));
        Assert.Throws<ArgumentException>(() => SecurityValidator.ValidateIpv4OrCidr("10.0.0.0/99"));
        Assert.Throws<ArgumentException>(() => SecurityValidator.ValidateIpv4OrCidr("10.0.0.1'; calc"));
    }

#if WINDOWS_TESTS
    [Fact]
    public void WindowsElevationService_BuildsSafeSwitchAndAclPreviews()
    {
        var svc = new WindowsElevationService();
        var sw = svc.BuildCreateVirtualSwitchPreview("CKA-Isolated", "Private");
        Assert.Contains("New-VMSwitch -Name 'CKA-Isolated' -SwitchType Private", sw.ScriptContent);

        var acl = svc.BuildCustomExtendedAclRulePreview("Media-Box", "Outbound", "Allow", "TCP", "192.168.0.10", 445, 250);
        Assert.Contains("-RemoteIPAddress '192.168.0.10' -Protocol TCP -RemotePort 445 -Stateful $true -Weight 250", acl.ScriptContent);
    }
#endif
}

namespace VDesk.Transports.Rdp.Windows;

/// <summary>
/// Full Win32 OLE/ActiveX site container (IOleClientSite, IOleInPlaceSite, message routing) for mstscax.dll.
/// Prevents AccessViolation and STA freezes that occur when invoking MsRdpClient outside an AxHost site.
/// </summary>
internal sealed class RdpAxHost : System.Windows.Forms.AxHost
{
    // Verified MsRdpClient NotSafeForScripting CLSIDs on Windows 10/11 (v11 -> v10 -> v9 fallback)
    private static readonly string[] CandidateClsids =
    [
        "a0c63c30-f08d-4ab4-907c-34905d770c7d", // MsRdpClient10NotSafeForScripting
        "8b918b82-7985-4c24-89df-c33ad2bbfbcd", // MsRdpClient9NotSafeForScripting
        "a3bc03a0-041d-42e3-ad22-882b7865c9c5"  // MsRdpClient8NotSafeForScripting
    ];

    private RdpAxHost(string clsid) : base(clsid)
    {
    }

    public static RdpAxHost CreateBestAvailable()
    {
        foreach (var clsid in CandidateClsids)
        {
            var type = Type.GetTypeFromCLSID(Guid.Parse(clsid), throwOnError: false);
            if (type is not null)
            {
                return new RdpAxHost(clsid);
            }
        }

        throw new PlatformNotSupportedException("Microsoft Remote Desktop ActiveX control (mstscax.dll) is not registered on this system.");
    }

    public object? GetOcxInstance() => GetOcx();
}

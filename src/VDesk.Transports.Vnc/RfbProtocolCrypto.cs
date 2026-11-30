using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace VDesk.Transports.Vnc;

/// <summary>
/// Pure RFC 6143 (RFB 3.8) VNC challenge-response helper and strict framebuffer bounds validator.
/// Zero third-party VNC dependency (eliminates GPL/LGPL copyleft contamination risk completely).
/// </summary>
public static class RfbProtocolCrypto
{
    /// <summary>
    /// Encrypts the 16-byte server challenge using the RFC 6143 Section 7.2.2 bit-reversed 8-byte DES key,
    /// then immediately wipes key buffers with CryptographicOperations.ZeroMemory.
    /// </summary>
    public static byte[] ComputeVncAuthResponse(ReadOnlySpan<byte> challenge16, string password)
    {
        if (challenge16.Length != 16)
        {
            throw new ArgumentException("VNC challenge must be exactly 16 bytes.", nameof(challenge16));
        }

        Span<byte> key8 = stackalloc byte[8];
        key8.Clear();

        var pwdBytes = Encoding.UTF8.GetBytes(password ?? string.Empty);
        try
        {
            var copyLen = Math.Min(8, pwdBytes.Length);
            for (var i = 0; i < copyLen; i++)
            {
                key8[i] = ReverseByteBits(pwdBytes[i]);
            }

            using var des = DES.Create();
            des.Mode = CipherMode.ECB;
            des.Padding = PaddingMode.None;
            var keyArr = key8.ToArray();
            try
            {
                des.Key = keyArr;
                using var encryptor = des.CreateEncryptor();
                var input = challenge16.ToArray();
                return encryptor.TransformFinalBlock(input, 0, 16);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keyArr);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwdBytes);
            CryptographicOperations.ZeroMemory(key8);
        }
    }

    public static byte ReverseByteBits(byte b)
    {
        b = (byte)(((b & 0xF0) >> 4) | ((b & 0x0F) << 4));
        b = (byte)(((b & 0xCC) >> 2) | ((b & 0x33) << 2));
        b = (byte)(((b & 0xAA) >> 1) | ((b & 0x55) << 1));
        return b;
    }

    public static void ValidateRectangleBounds(int x, int y, int width, int height, int fbWidth, int fbHeight)
    {
        if (x < 0 || y < 0 || width < 0 || height < 0 ||
            x + width > fbWidth || y + height > fbHeight)
        {
            throw new InvalidDataException($"Malicious or out-of-bounds VNC rectangle ({x},{y} {width}×{height} vs {fbWidth}×{fbHeight}).");
        }
    }

    public static byte[] BuildSetBgra32PixelFormatMessage()
    {
        var msg = new byte[20];
        msg[0] = 0;  // SetPixelFormat
        msg[4] = 32; // bits-per-pixel
        msg[5] = 24; // depth
        msg[6] = 0;  // big-endian-flag = false (little-endian BGRA matches WriteableBitmap.Bgra8888)
        msg[7] = 1;  // true-colour-flag = true
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(8, 2), 255);  // red-max
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(10, 2), 255); // green-max
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(12, 2), 255); // blue-max
        msg[14] = 16; // red-shift
        msg[15] = 8;  // green-shift
        msg[16] = 0;  // blue-shift
        return msg;
    }
}

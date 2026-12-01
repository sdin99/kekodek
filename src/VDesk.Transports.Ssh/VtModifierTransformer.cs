namespace VDesk.Transports.Ssh;

/// <summary>
/// Pure helper that converts soft-keyboard UTF-8 input into VT100/Xterm control or ESC-prefixed sequences
/// when a mobile sticky modifier (Ctrl / Alt) is active.
/// </summary>
public static class VtModifierTransformer
{
    public static byte[] ApplyModifiers(ReadOnlySpan<byte> raw, bool ctrl, bool alt)
    {
        if (raw.IsEmpty) return [];
        if (!ctrl && !alt) return raw.ToArray();

        byte[] payload;
        if (ctrl && raw.Length == 1)
        {
            var b = raw[0];
            var mapped = b switch
            {
                >= (byte)'a' and <= (byte)'z' => (byte)(b - 'a' + 1),
                >= (byte)'A' and <= (byte)'Z' => (byte)(b - 'A' + 1),
                (byte)'@' or (byte)' ' => (byte)0x00,
                (byte)'[' => (byte)0x1B,
                (byte)'\\' => (byte)0x1C,
                (byte)']' => (byte)0x1D,
                (byte)'^' => (byte)0x1E,
                (byte)'_' or (byte)'/' => (byte)0x1F,
                (byte)'?' => (byte)0x7F,
                _ => b
            };
            payload = [mapped];
        }
        else
        {
            payload = raw.ToArray();
        }

        if (alt)
        {
            var prefixed = new byte[1 + payload.Length];
            prefixed[0] = 0x1B; // ESC prefix for Meta/Alt
            Buffer.BlockCopy(payload, 0, prefixed, 1, payload.Length);
            return prefixed;
        }

        return payload;
    }
}

using System.Security.Cryptography;
using System.Text;

namespace Parcel.Core.Rooms;

/// <summary>Short messages under the room's key: nonce, text, tag. What they are about is bound to them.</summary>
public static class Seal
{
    public static byte[] Close(byte[] key, ReadOnlySpan<byte> text, string about)
    {
        var all = new byte[12 + text.Length + 16];
        RandomNumberGenerator.Fill(all.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(all.AsSpan(0, 12), text, all.AsSpan(12, text.Length), all.AsSpan(12 + text.Length), Encoding.UTF8.GetBytes(about));
        return all;
    }

    /// <summary>Null when it was not made with this key for this purpose.</summary>
    public static byte[]? Open(byte[] key, ReadOnlySpan<byte> all, string about)
    {
        if (all.Length < 28) return null;
        var text = new byte[all.Length - 28];
        using var aes = new AesGcm(key, 16);
        try { aes.Decrypt(all[..12], all[12..^16], all[^16..], text, Encoding.UTF8.GetBytes(about)); return text; }
        catch (AuthenticationTagMismatchException) { return null; }
    }
}

using System.Security.Cryptography;
using System.Text;

namespace Parcel.Core.Rooms;

/// <summary>
/// What lets somebody into a room: the server's address and a code of 12 letters. The server never learns the code, only an
/// id made from it, so it can neither read what goes through it nor let itself into the room.
/// </summary>
public sealed class Invite
{
    // Without I, L, O and U, which are read wrong.
    const string Letters = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public string Host { get; }
    public int Port { get; }
    public string Code { get; }
    /// <summary>The address as it was typed, without the usual port.</summary>
    public string Address => (Host.Contains(':') ? $"[{Host}]" : Host) + (Port == Note.DefaultPort ? "" : $":{Port}");

    Invite(string host, int port, string code) => (Host, Port, Code) = (host, port, code);

    public override string ToString() => $"{Address}/{Code[..4]}-{Code[4..8]}-{Code[8..]}";

    public static Invite? New(string address) =>
        At(address) is { } at ? new Invite(at.Host, at.Port, RandomNumberGenerator.GetString(Letters, 12)) : null;

    public static Invite? Parse(string text)
    {
        text = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        var cut = text.LastIndexOf('/');
        if (cut < 1 || At(text[..cut]) is not { } at) return null;
        var code = text[(cut + 1)..].Replace("-", "").ToUpperInvariant().Replace('O', '0').Replace('I', '1').Replace('L', '1');
        return code.Length == 12 && code.All(Letters.Contains) ? new Invite(at.Host, at.Port, code) : null;
    }

    /// <summary>"host", "host:port", "1.2.3.4" or "[v6]:port".</summary>
    public static (string Host, int Port)? At(string address)
    {
        address = address.Trim();
        if (address.Contains("://")) address = address[(address.IndexOf("://") + 3)..];
        address = address.TrimEnd('/');
        var (host, port) = (address, Note.DefaultPort);
        if (address.StartsWith('['))
        {
            var end = address.IndexOf(']');
            if (end < 0) return null;
            host = address[1..end];
            if (end + 1 < address.Length && (address[end + 1] != ':' || !int.TryParse(address[(end + 2)..], out port))) return null;
        }
        else if (address.Count(c => c == ':') == 1)
        {
            var at = address.IndexOf(':');
            host = address[..at];
            if (!int.TryParse(address[(at + 1)..], out port)) return null;
        }
        return Uri.CheckHostName(host) != UriHostNameType.Unknown && port is > 0 and < 65536 ? (host, port) : null;
    }

    /// <summary>Slow on purpose: nobody, the server included, shall find a code by trying.</summary>
    public (string Room, byte[] Key) Secrets()
    {
        var all = Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(Code), "parcel room 1"u8, 300_000, HashAlgorithmName.SHA256, 48);
        return (Convert.ToHexStringLower(all.AsSpan(0, 16)), all[16..]);
    }
}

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

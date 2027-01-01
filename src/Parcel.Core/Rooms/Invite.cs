using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.EC;
using Org.BouncyCastle.Math;

namespace Parcel.Core.Rooms;

/// <summary>
/// What lets somebody into a room: where the server's SSH is and a code of 12 letters. The server never learns the code, only
/// an id and a public key made from it, so it can neither read what goes through it nor let itself into the room.
/// </summary>
public sealed class Invite
{
    // Without I, L, O and U, which are read wrong.
    const string Letters = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public string User { get; }
    public string Host { get; }
    public int Port { get; }
    public string Code { get; }
    /// <summary>Without the usual port.</summary>
    public string Address => $"{User}@{(Host.Contains(':') ? $"[{Host}]" : Host)}{(Port == 22 ? "" : $":{Port}")}";

    Invite(string user, string host, int port, string code) => (User, Host, Port, Code) = (user, host, port, code);

    public override string ToString() => $"{Address}/{Code[..4]}-{Code[4..8]}-{Code[8..]}";

    public static Invite New(string user, string host, int port) => new(user, host, port, RandomNumberGenerator.GetString(Letters, 12));

    public static Invite? Parse(string text)
    {
        text = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        var (cut, name) = (text.LastIndexOf('/'), text.LastIndexOf('@'));
        if (name < 1 || cut < name || At(text[(name + 1)..cut]) is not { } at) return null;
        var code = text[(cut + 1)..].Replace("-", "").ToUpperInvariant().Replace('O', '0').Replace('I', '1').Replace('L', '1');
        return code.Length == 12 && code.All(Letters.Contains) ? new Invite(text[..name], at.Host, at.Port, code) : null;
    }

    /// <summary>"host", "host:port", "1.2.3.4" or "[v6]:port".</summary>
    static (string Host, int Port)? At(string address)
    {
        var (host, port) = (address, 22);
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

    Parts? parts;

    /// <summary>Slow on purpose: nobody, the server included, shall find a code by trying.</summary>
    public Parts Secrets()
    {
        if (parts is not null) return parts;
        var all = Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(Code), "parcel room 1"u8, 300_000, HashAlgorithmName.SHA256, 80);
        return parts = new Parts(Convert.ToHexStringLower(all.AsSpan(0, 16)), all[16..48], all[48..]);
    }

    /// <summary>What a code stands for: the room's name on the server, the key of what is sealed, and the key that opens the server's door.</summary>
    public sealed class Parts(string room, byte[] key, byte[] login)
    {
        public string Room => room;
        public byte[] Key => key;

        /// <summary>A P-256 key. Its public half is worked out here: not every system does that by itself.</summary>
        public ECDsa Login()
        {
            var point = CustomNamedCurves.GetByName("P-256").G.Multiply(new BigInteger(1, login)).Normalize();
            return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = login, Q = new ECPoint { X = point.AffineXCoord.GetEncoded(), Y = point.AffineYCoord.GetEncoded() } });
        }

        public string LoginLine() { using var key = Login(); return KeyFiles.Line(key); }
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

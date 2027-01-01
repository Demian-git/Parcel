using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Parcel.Core.Rooms;

/// <summary>An encrypted connection between two members, straight or through the server. Any number may send, one reads.</summary>
public sealed class Tunnel : IDisposable
{
    public const int Most = 256 * 1024;
    static readonly TimeSpan Silence = TimeSpan.FromSeconds(45);

    readonly Socket? socket;
    readonly Stream stream;
    readonly AesGcm sending, reading;
    readonly SemaphoreSlim turn = new(1);
    readonly byte[] outgoing = new byte[4 + Most + 16], incoming = new byte[Most + 16], text = new byte[Most];
    ulong sent, read;
    int closed;

    /// <summary>Not through the server.</summary>
    public bool Direct { get; }

    Tunnel(Socket? socket, Stream stream, byte[] send, byte[] receive, bool direct) =>
        (this.socket, this.stream, sending, reading, Direct) = (socket, stream, new AesGcm(send, 16), new AesGcm(receive, 16), direct);

    /// <summary>The same messages to or from a file that lies on the server, from message number <paramref name="first"/> on.</summary>
    public static Tunnel Onto(Stream stream, byte[] key, ulong first) => new(null, stream, key, key, false) { sent = first, read = first };

    /// <summary>What a message takes up, and how many were read.</summary>
    public static long SizeOf(int body) => 4 + 1 + body + 16;
    public ulong Count => read;

    public const int Greeting = 16 + 16 + 32;

    /// <summary>
    /// Both show that they have the key of this meeting, and make new keys for this connection. <paramref name="heard"/> is
    /// the other's greeting when it was read already. Null: it is somebody else.
    /// </summary>
    public static async Task<Tunnel?> GreetAsync(Socket socket, byte[] meeting, byte[] key, bool lead, bool direct, byte[]? heard, CancellationToken ct)
    {
        var stream = new NetworkStream(socket, ownsSocket: true);
        var own = new byte[Greeting];
        meeting.CopyTo(own, 0);
        RandomNumberGenerator.Fill(own.AsSpan(16, 16));
        Sign(key, lead, own.AsSpan(16, 16)).CopyTo(own, 32);
        await stream.WriteAsync(own, ct);
        if (heard is null) await stream.ReadExactlyAsync(heard = new byte[Greeting], ct);
        if (!heard.AsSpan(0, 16).SequenceEqual(meeting) || !CryptographicOperations.FixedTimeEquals(heard.AsSpan(32), Sign(key, !lead, heard.AsSpan(16, 16)))) { stream.Dispose(); return null; }
        var (first, second) = lead ? (own, heard) : (heard, own);
        byte[] salt = [.. first.AsSpan(16, 16), .. second.AsSpan(16, 16)];
        var keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, key, 64, salt, "parcel tunnel"u8.ToArray());
        return lead ? new Tunnel(socket, stream, keys[..32], keys[32..], direct) : new Tunnel(socket, stream, keys[32..], keys[..32], direct);
    }

    static byte[] Sign(byte[] key, bool lead, ReadOnlySpan<byte> random) => HMACSHA256.HashData(key, (byte[])[(byte)(lead ? 1 : 2), .. random]);

    public async Task SendAsync(byte kind, ReadOnlyMemory<byte> body, CancellationToken ct = default)
    {
        await turn.WaitAsync(ct);
        try
        {
            var size = body.Length + 1;
            if (size > Most) throw new ArgumentException("Too long.");
            Seal(kind, body.Span, size);
            // A frame that was begun has to be finished, or the other side reads nonsense.
            await stream.WriteAsync(outgoing.AsMemory(0, 4 + size + 16), CancellationToken.None);
        }
        finally { turn.Release(); }

        void Seal(byte kind, ReadOnlySpan<byte> body, int size)
        {
            Span<byte> nonce = stackalloc byte[12];
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], sent++);
            BinaryPrimitives.WriteInt32BigEndian(outgoing, size + 16);
            outgoing[4] = kind;
            body.CopyTo(outgoing.AsSpan(5));
            sending.Encrypt(nonce, outgoing.AsSpan(4, size), outgoing.AsSpan(4, size), outgoing.AsSpan(4 + size, 16));
        }
    }

    /// <summary>The next message. Its bytes are good until the next call.</summary>
    public async Task<(byte Kind, ReadOnlyMemory<byte> Body)> ReadAsync(CancellationToken ct = default)
    {
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
        quiet.CancelAfter(Silence);
        try
        {
            await stream.ReadExactlyAsync(incoming.AsMemory(0, 4), quiet.Token);
            var size = BinaryPrimitives.ReadInt32BigEndian(incoming) - 16;
            if (size is < 1 or > Most) throw new InvalidDataException("Wrong length.");
            await stream.ReadExactlyAsync(incoming.AsMemory(0, size + 16), quiet.Token);
            Open(size);
            return (text[0], text.AsMemory(1, size - 1));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("Nothing was heard for too long."); }
        catch (CryptographicException e) { throw new InvalidDataException("Changed on the way.", e); }

        void Open(int size)
        {
            Span<byte> nonce = stackalloc byte[12];
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], read++);
            reading.Decrypt(nonce, incoming.AsSpan(0, size), incoming.AsSpan(size, 16), text.AsSpan(0, size));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        // At once and without a rest in TIME_WAIT: the same two ports have to meet again after a break.
        if (socket is not null) try { socket.LingerState = new LingerOption(true, 0); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        stream.Dispose();
    }
}

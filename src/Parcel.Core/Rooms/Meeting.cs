using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Parcel.Core.Rooms;

/// <summary>How two members find each other, sent sealed through the server.</summary>
public sealed class Call
{
    public required byte[] Meeting { get; set; }
    /// <summary>False: the answer to a call.</summary>
    public bool First { get; set; }
    /// <summary>A key made for this meeting only: what was sent stays unreadable even for those who learn the room's key later.</summary>
    public required byte[] Key { get; set; }
    public required string[] Ends { get; set; }
    public string? Token { get; set; }
}

/// <summary>
/// One try of two members to connect. Both dial every address of the other at the same time, also from the port they listen
/// on: routers and firewalls let in what comes from where they just sent something. The relay joins the race late.
/// </summary>
sealed class Meeting : IDisposable
{
    /// <summary>How long a straight way is looked for before the server carries it.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    readonly ECDiffieHellman own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    readonly TaskCompletionSource<byte[]> key = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Channel<(Socket, byte[])> came = Channel.CreateUnbounded<(Socket, byte[])>();
    readonly byte[] room;

    public byte[] Id { get; }
    public bool Lead { get; }
    public string Token { get; }
    public byte[] Public => own.PublicKey.ExportSubjectPublicKeyInfo();

    public Meeting(byte[] room, byte[]? id = null, string? token = null)
    {
        (this.room, Lead) = (room, id is null);
        Id = id ?? RandomNumberGenerator.GetBytes(16);
        Token = token ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    }

    public void Know(byte[] other)
    {
        using var theirs = ECDiffieHellman.Create();
        theirs.ImportSubjectPublicKeyInfo(other, out _);
        key.TrySetResult(HKDF.DeriveKey(HashAlgorithmName.SHA256, own.DeriveRawSecretAgreement(theirs.PublicKey), 32, room, [.. "parcel meeting"u8, .. Id]));
    }

    /// <summary>A connection that came in by itself and named this meeting.</summary>
    public void Came(Socket socket, byte[] greeting) { if (!came.Writer.TryWrite((socket, greeting))) socket.Dispose(); }

    public async Task<Tunnel?> MeetAsync(IEnumerable<IPEndPoint> ends, int port, Func<CancellationToken, Task<Stream?>> relay, bool straight, CancellationToken stop)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(stop);
        over.CancelAfter(Patience + TimeSpan.FromSeconds(12));
        var ct = over.Token;
        var secret = await key.Task.WaitAsync(ct);
        var won = new TaskCompletionSource<Tunnel?>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<Task> ways = [];
        if (straight)
        {
            ways.Add(Guard(async () => { await foreach (var (socket, greeting) in came.Reader.ReadAllAsync(ct)) _ = Guard(() => TryAsync(new NetworkStream(socket, true), socket, greeting)); }));
            foreach (var end in ends)
            {
                ways.Add(Guard(() => DialAsync(end, 0)));
                ways.Add(Guard(() => DialAsync(end, port)));
            }
        }
        ways.Add(Guard(async () =>
        {
            if (straight) await Task.Delay(Patience, ct);
            if (await relay(ct) is { } stream) await TryAsync(stream, null, null);
        }));
        _ = Task.WhenAll(ways).ContinueWith(_ => won.TrySetResult(null), TaskScheduler.Default);
        using (ct.Register(() => won.TrySetResult(null)))
        {
            var tunnel = await won.Task;
            await over.CancelAsync();
            came.Writer.TryComplete();
            while (came.Reader.TryRead(out var late)) late.Item1.Dispose();
            return tunnel;
        }

        async Task DialAsync(IPEndPoint end, int from)
        {
            while (!ct.IsCancellationRequested)
            {
                var socket = Sock.New(from);
                try { await socket.ConnectAsync(Sock.Fit(end, socket), ct); }
                catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
                {
                    socket.Dispose();
                    await Task.Delay(300, ct);
                    continue;
                }
                await TryAsync(new NetworkStream(socket, true), socket, null);
                return;
            }
        }

        // Without a socket it is the way through the server.
        async Task TryAsync(Stream stream, Socket? socket, byte[]? greeting)
        {
            if (socket is not null) socket.NoDelay = true;
            Tunnel? tunnel = null;
            try
            {
                tunnel = await Tunnel.GreetAsync(stream, socket, Id, secret, Lead, socket is not null, greeting, ct);
                if (tunnel is null) return;
                // Several may come about. One side chooses, and the other goes along.
                if (Lead)
                {
                    if (!won.TrySetResult(tunnel)) { tunnel.Dispose(); return; }
                    await tunnel.SendAsync(0, default, CancellationToken.None);
                }
                else
                {
                    await tunnel.ReadAsync(ct);
                    if (!won.TrySetResult(tunnel)) tunnel.Dispose();
                }
            }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                if (won.Task is { IsCompletedSuccessfully: true, Result: { } chosen } && chosen == tunnel) return;
                tunnel?.Dispose();
                stream.Dispose();
            }
        }

        static async Task Guard(Func<Task> way) { try { await way(); } catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or InvalidDataException) { } }
    }

    public void Dispose() => own.Dispose();
}

/// <summary>Sockets that can share the port this app listens on.</summary>
static class Sock
{
    public static Socket New(int port)
    {
        var six = Socket.OSSupportsIPv6;
        var socket = new Socket(six ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (six) socket.DualMode = true;
        if (port < 0) return socket;
        if (port > 0) socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try { if (port > 0) socket.Bind(new IPEndPoint(six ? IPAddress.IPv6Any : IPAddress.Any, port)); }
        catch { socket.Dispose(); throw; }
        return socket;
    }

    /// <summary>Listens on a port that New(port) can dial from as well.</summary>
    public static Socket Listen()
    {
        for (var tries = 0; ; tries++)
        {
            try
            {
                var socket = New(RandomNumberGenerator.GetInt32(20000, 60000));
                try { socket.Listen(16); return socket; } catch { socket.Dispose(); throw; }
            }
            catch (SocketException) when (tries < 20) { }
        }
    }

    public static IPEndPoint Fit(IPEndPoint end, Socket socket) =>
        socket.AddressFamily == AddressFamily.InterNetworkV6 && end.AddressFamily == AddressFamily.InterNetwork ? new IPEndPoint(end.Address.MapToIPv6(), end.Port) : end;

    public static IPEndPoint Plain(IPEndPoint end) => end.Address.IsIPv4MappedToIPv6 ? new IPEndPoint(end.Address.MapToIPv4(), end.Port) : end;

    /// <summary>This PC's own addresses, as others in the same house reach it.</summary>
    public static List<IPAddress> Own()
    {
        var all = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            // The one with a way out first, before those of virtual machines.
            .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254.") || a is { AddressFamily: AddressFamily.InterNetworkV6, IsIPv6LinkLocal: false, IsIPv6SiteLocal: false })
            .Distinct().Take(12).ToList();
        return all.Count > 0 ? all : [IPAddress.Loopback];
    }
}

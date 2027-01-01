using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Parcel.Core.Rooms;

namespace Parcel.Hosting;

/// <summary>
/// Opens rooms, tells their members of each other and passes their sealed notes on. Where two cannot reach each other it
/// joins their connections, and sees only encrypted bytes. What members leave in a room lies encrypted on its shelf.
/// </summary>
public sealed class RoomServer : IAsyncDisposable
{
    const int MostMembers = 32, MostRooms = 1000, MostFromOne = 200;

    sealed class Seat(string id, byte[] blob, Socket socket)
    {
        public readonly string Id = id;
        public readonly byte[] Blob = blob;
        public readonly Socket Socket = socket;
        public readonly Channel<Note> Out = Channel.CreateBounded<Note>(256);
        /// <summary>Somebody who does not keep up is let go: they come back by themselves.</summary>
        public void Say(Note note) { if (!Out.Writer.TryWrite(note)) Socket.Dispose(); }
    }

    sealed class Hall { public readonly Dictionary<string, Seat> Seats = []; public DateTime Empty; }

    readonly Lock gate = new();
    readonly Dictionary<string, Hall> halls = [];
    readonly Dictionary<string, (Socket Socket, TaskCompletionSource<Socket> Other)> waiting = [];
    readonly ConcurrentDictionary<IPAddress, int> from = [];
    readonly CancellationTokenSource stop = new();
    readonly Socket listener;
    readonly string key;
    readonly TimeSpan keep;
    readonly Shelf shelf;

    public int Port => ((IPEndPoint)listener.LocalEndPoint!).Port;
    public long Relayed;

    /// <param name="folder">Where files that are left in rooms lie.</param>
    /// <param name="space">How much of them in all. Zero: none.</param>
    /// <param name="longest">How long one may stay.</param>
    /// <param name="keep">How long an empty room without files stays open.</param>
    public RoomServer(int port, string key, string folder, long space, TimeSpan longest, TimeSpan? keep = null)
    {
        shelf = new Shelf(folder, space, longest);
        (this.key, this.keep) = (key, keep ?? TimeSpan.FromMinutes(10));
        var six = Socket.OSSupportsIPv6;
        listener = new Socket(six ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (six) listener.DualMode = true;
        if (!OperatingSystem.IsWindows()) listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Bind(new IPEndPoint(six ? IPAddress.IPv6Any : IPAddress.Any, port));
        listener.Listen(128);
        _ = Task.Run(AcceptAsync);
        _ = Task.Run(SweepAsync);
    }

    async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var socket = await listener.AcceptAsync(stop.Token);
                _ = Task.Run(() => ServeAsync(socket));
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException) { if (!stop.IsCancellationRequested) await Task.Delay(50); }
        }
    }

    async Task ServeAsync(Socket socket)
    {
        IPEndPoint seen;
        try { seen = (IPEndPoint)socket.RemoteEndPoint!; } catch (Exception e) when (e is SocketException or ObjectDisposedException) { socket.Dispose(); return; }
        if (seen.Address.IsIPv4MappedToIPv6) seen = new IPEndPoint(seen.Address.MapToIPv4(), seen.Port);
        try
        {
            if (from.AddOrUpdate(seen.Address, 1, (_, n) => n + 1) > MostFromOne) return;
            socket.NoDelay = true;
            using var end = stop.Token.Register(socket.Dispose);
            await using var stream = new NetworkStream(socket, false);
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var nonce = RandomNumberGenerator.GetBytes(16);
            await Wire.SendAsync(stream, new Note { Kind = "hello", Speaks = Note.Version, Nonce = nonce }, soon.Token);
            var first = await Wire.ReadAsync(stream, soon.Token);
            if (first.Room is not { Length: 32 }) return;
            if (first is { Kind: "relay", Token: { Length: 32 } token }) await RelayAsync(socket, stream, first.Room, token);
            else if (first.Kind == "put")
            {
                if (!Open(first.Room)) { await Wire.SendAsync(stream, new Note { Kind = "no", Why = "room" }, soon.Token); return; }
                var (why, fresh) = await shelf.PutAsync(socket, stream, first, stop.Token);
                if (fresh is not null) Tell(first.Room, new Note { Kind = "shelf", File = fresh });
                await Wire.SendAsync(stream, new Note { Kind = why is null ? "stored" : "no", Why = why }, stop.Token);
            }
            else if (first.Kind == "get") await shelf.GetAsync(stream, first, stop.Token);
            else if (first.Kind == "drop")
            {
                if (shelf.Drop(first)) Tell(first.Room, new Note { Kind = "gone", Id = first.Id });
                await Wire.SendAsync(stream, new Note { Kind = "ok" }, soon.Token);
            }
            else if (first is { Kind: "join", Secret: { Length: 16 } secret, Blob: { Length: < 1024 } blob }) await SitAsync(socket, stream, seen, first, nonce, Room.IdOf(secret), blob);
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            socket.Dispose();
            if (from.AddOrUpdate(seen.Address, 0, (_, n) => n - 1) <= 0) from.TryRemove(KeyValuePair.Create(seen.Address, 0));
        }
    }

    bool Open(string room) { lock (gate) return halls.ContainsKey(room) || shelf.Has(room); }

    void Tell(string room, Note note) { lock (gate) if (halls.TryGetValue(room, out var hall)) foreach (var seat in hall.Seats.Values) seat.Say(note); }

    async Task SitAsync(Socket socket, NetworkStream stream, IPEndPoint seen, Note join, byte[] nonce, string id, byte[] blob)
    {
        var (why, seat, others) = ((string?)null, new Seat(id, blob, socket), new List<Note.Member>());
        var mayOpen = join.Proof is { } proof && CryptographicOperations.FixedTimeEquals(proof, Room.ProofOf(key, nonce, join.Room!));
        // A wrong key is an answer of its own, also when the room is there. And it costs time.
        if (join.Proof is not null && !mayOpen) { await Task.Delay(1000, stop.Token); why = "key"; }
        lock (gate)
        {
            if (why is null && !halls.TryGetValue(join.Room!, out _))
                if (!mayOpen && !shelf.Has(join.Room!)) why = "room"; else if (halls.Count >= MostRooms) why = "full"; else halls[join.Room!] = new Hall();
            if (why is null)
            {
                var hall = halls[join.Room!];
                if (hall.Seats.Remove(id, out var old)) old.Socket.Dispose();
                if (hall.Seats.Count >= MostMembers) why = "full";
                else
                {
                    others.AddRange(hall.Seats.Values.Select(s => new Note.Member(s.Id, s.Blob)));
                    seat.Say(new Note { Kind = "joined", Id = id, Seen = seen.ToString(), Members = others, Seconds = (long)shelf.Longest.TotalSeconds });
                    foreach (var lying in shelf.In(join.Room!)) seat.Say(new Note { Kind = "shelf", File = lying });
                    foreach (var other in hall.Seats.Values) other.Say(new Note { Kind = "came", Id = id, Blob = blob });
                    hall.Seats[id] = seat;
                }
            }
        }
        if (why is not null) { await Wire.SendAsync(stream, new Note { Kind = "no", Why = why }); return; }
        string? bye = null;
        try
        {
            var writing = Task.Run(async () =>
            {
                try { await foreach (var note in seat.Out.Reader.ReadAllAsync(stop.Token)) await Wire.SendAsync(stream, note, stop.Token); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
            });
            while (true)
            {
                using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(50));
                var note = await Wire.ReadAsync(stream, quiet.Token);
                if (note.Kind == "leave") { bye = "bye"; return; }
                if (note.Kind == "ping") seat.Say(new Note { Kind = "pong" });
                if (note is not { Kind: "say", Id: { } to, Blob: { } sealed_ }) continue;
                lock (gate) if (halls.TryGetValue(join.Room!, out var hall) && hall.Seats.TryGetValue(to, out var other)) other.Say(new Note { Kind = "say", Id = id, Blob = sealed_ });
            }
        }
        finally
        {
            seat.Out.Writer.TryComplete();
            lock (gate)
                if (halls.TryGetValue(join.Room!, out var hall) && hall.Seats.TryGetValue(id, out var now) && now == seat)
                {
                    hall.Seats.Remove(id);
                    hall.Empty = DateTime.UtcNow;
                    foreach (var other in hall.Seats.Values) other.Say(new Note { Kind = "left", Id = id, Why = bye });
                }
        }
    }

    async Task RelayAsync(Socket socket, NetworkStream stream, string room, string token)
    {
        var name = room + token;
        TaskCompletionSource<Socket>? partner = null;
        Socket? other = null;
        lock (gate)
        {
            if (!halls.ContainsKey(room)) return;
            if (waiting.Remove(name, out var first)) (other, partner) = (first.Socket, first.Other);
            else waiting[name] = (socket, partner = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        if (other is null)
        {
            // The second one carries both ways. This one only waits until that is over.
            var done = partner.Task;
            try { await done.WaitAsync(TimeSpan.FromSeconds(20), stop.Token); } catch (TimeoutException) { lock (gate) if (waiting.Remove(name)) return; await done; }
            return;
        }
        try
        {
            await using var there = new NetworkStream(other, false);
            await Wire.SendAsync(there, new Note { Kind = "go" });
            await Wire.SendAsync(stream, new Note { Kind = "go" });
            await Task.WhenAny(CarryAsync(stream, there), CarryAsync(there, stream));
        }
        finally { partner!.TrySetResult(socket); other.Dispose(); socket.Dispose(); }

        async Task CarryAsync(NetworkStream a, NetworkStream b)
        {
            var buffer = new byte[128 * 1024];
            try { while (await a.ReadAsync(buffer, stop.Token) is > 0 and var n) { await b.WriteAsync(buffer.AsMemory(0, n), stop.Token); Interlocked.Add(ref Relayed, n); } }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }
    }

    async Task SweepAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(1000, stop.Token);
                foreach (var (room, id) in shelf.Sweep()) Tell(room, new Note { Kind = "gone", Id = id });
                lock (gate) foreach (var (name, _) in halls.Where(h => h.Value.Seats.Count == 0 && DateTime.UtcNow - h.Value.Empty > keep).ToList()) halls.Remove(name);
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync() { await stop.CancelAsync(); listener.Dispose(); }
}

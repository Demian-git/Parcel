using System.Net.Sockets;
using System.Threading.Channels;
using Parcel.Core.Rooms;

namespace Parcel.Hosting;

/// <summary>
/// Keeps rooms, tells their members of each other and passes their sealed notes on. Where two cannot reach each other it
/// joins their connections, and sees only encrypted bytes. What members leave in a room lies encrypted on its shelf.
/// </summary>
public sealed class RoomServer : IAsyncDisposable
{
    const int MostMembers = 32;

    sealed class Seat(string id, byte[] blob, Socket socket)
    {
        public readonly string Id = id;
        public readonly byte[] Blob = blob;
        public readonly Socket Socket = socket;
        public readonly Channel<Note> Out = Channel.CreateBounded<Note>(256);
        /// <summary>Somebody who does not keep up is let go: they come back by themselves.</summary>
        public void Say(Note note) { if (!Out.Writer.TryWrite(note)) Socket.Dispose(); }
    }

    sealed class Hall { public readonly Dictionary<string, Seat> Seats = []; }

    readonly Lock gate = new();
    readonly Dictionary<string, Hall> halls = [];
    readonly Dictionary<string, (Socket Socket, TaskCompletionSource<Socket> Other)> waiting = [];
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Socket listener;
    readonly Doors? doors;
    readonly TimeSpan keep;
    readonly Shelf shelf;

    public long Relayed;
    /// <summary>There is no room any more, or a newer server takes over.</summary>
    public Task Over => over.Task;

    /// <param name="folder">Where files that are left in rooms lie.</param>
    /// <param name="doors">The list of rooms. Null: every room that somebody comes to, for tests.</param>
    /// <param name="limit">For tests: how much may lie there, in place of what the disk has.</param>
    /// <param name="keep">How long a room without people and files stays.</param>
    public RoomServer(Socket listener, string folder, Doors? doors, long? limit = null, TimeSpan? keep = null)
    {
        (this.listener, this.doors, this.keep) = (listener, doors, keep ?? TimeSpan.FromDays(1));
        shelf = new Shelf(folder, limit);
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
        try
        {
            using var end = stop.Token.Register(socket.Dispose);
            await using var stream = new NetworkStream(socket, false);
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // From this PC's own side, before a word of whoever comes.
            var from = await Wire.ReadAsync(stream, soon.Token);
            if (from.Kind == "stop") { over.TrySetResult(); await Task.Delay(-1, stop.Token); }
            if (from is not { Kind: "from", Room: { } room }) return;
            await Wire.SendAsync(stream, new Note { Kind = "hello", Speaks = Note.Version }, soon.Token);
            var first = await Wire.ReadAsync(stream, soon.Token);
            if (first.Room != room) return;
            if (first is { Kind: "relay", Token: { Length: 32 } token }) await RelayAsync(socket, stream, room, token);
            else if (first.Kind == "put")
            {
                var (why, fresh) = await shelf.PutAsync(socket, stream, first, stop.Token);
                if (fresh is not null) Tell(room, new Note { Kind = "shelf", File = fresh });
                await Wire.SendAsync(stream, new Note { Kind = why is null ? "stored" : "no", Why = why }, stop.Token);
            }
            else if (first.Kind == "get") await shelf.GetAsync(stream, first, stop.Token);
            else if (first.Kind == "drop")
            {
                if (shelf.Drop(first)) Tell(room, new Note { Kind = "gone", Id = first.Id });
                await Wire.SendAsync(stream, new Note { Kind = "ok" }, soon.Token);
            }
            else if (first is { Kind: "join", Secret: { Length: 16 } secret, Blob: { Length: < 1024 } blob }) await SitAsync(socket, stream, from.Seen, room, Room.IdOf(secret), blob);
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or OperationCanceledException or ObjectDisposedException) { }
        finally { socket.Dispose(); }
    }

    void Tell(string room, Note note) { lock (gate) if (halls.TryGetValue(room, out var hall)) foreach (var seat in hall.Seats.Values) seat.Say(note); }

    async Task SitAsync(Socket socket, NetworkStream stream, string? seen, string room, string id, byte[] blob)
    {
        var seat = new Seat(id, blob, socket);
        bool full;
        lock (gate)
        {
            if (!halls.TryGetValue(room, out var hall)) halls[room] = hall = new Hall();
            if (hall.Seats.Remove(id, out var old)) old.Socket.Dispose();
            full = hall.Seats.Count >= MostMembers;
            if (!full)
            {
                seat.Say(new Note { Kind = "joined", Id = id, Seen = seen, Members = [.. hall.Seats.Values.Select(s => new Note.Member(s.Id, s.Blob))] });
                foreach (var lying in shelf.In(room)) seat.Say(new Note { Kind = "shelf", File = lying });
                foreach (var other in hall.Seats.Values) other.Say(new Note { Kind = "came", Id = id, Blob = blob });
                hall.Seats[id] = seat;
            }
        }
        if (full) { await Wire.SendAsync(stream, new Note { Kind = "no", Why = "full" }); return; }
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
                lock (gate) if (halls.TryGetValue(room, out var hall) && hall.Seats.TryGetValue(to, out var other)) other.Say(new Note { Kind = "say", Id = id, Blob = sealed_ });
            }
        }
        finally
        {
            seat.Out.Writer.TryComplete();
            lock (gate)
                if (halls.TryGetValue(room, out var hall) && hall.Seats.TryGetValue(id, out var now) && now == seat)
                {
                    hall.Seats.Remove(id);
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
        // Since when a room is without people and files. Before this server started nobody knows.
        Dictionary<string, DateTime> empty = [];
        try
        {
            for (var second = 1; ; second++)
            {
                await Task.Delay(1000, stop.Token);
                foreach (var (room, id) in shelf.Sweep()) Tell(room, new Note { Kind = "gone", Id = id });
                lock (gate) foreach (var (room, hall) in halls.Where(h => h.Value.Seats.Count == 0).ToList()) halls.Remove(room);
                if (doors is null || second % 30 != 0) continue;
                try
                {
                    var rooms = doors.Rooms();
                    foreach (var room in rooms)
                    {
                        bool used;
                        lock (gate) used = halls.ContainsKey(room) || shelf.Has(room);
                        if (used) empty.Remove(room);
                        else if (empty.TryAdd(room, DateTime.UtcNow) || DateTime.UtcNow - empty[room] < keep) continue;
                        else { doors.Remove(room); empty.Remove(room); }
                    }
                    lock (gate) if (doors.Rooms().Count == 0 && halls.Count == 0) { over.TrySetResult(); return; }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"The list of rooms: {e.Message}"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync() { await stop.CancelAsync(); listener.Dispose(); }
}

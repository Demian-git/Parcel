using System.Net.Sockets;
using System.Threading.Channels;
using Parcel.Core.Rooms;

namespace Parcel.Hosting;

/// <summary>
/// Keeps the room of this computer, tells its members of each other and passes their notes on. Where two cannot reach each other
/// it joins their connections, and sees only encrypted bytes. What members leave in the room lies encrypted on its shelf.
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

    readonly Lock gate = new();
    readonly Dictionary<string, Seat> seats = [];
    readonly Dictionary<string, (Socket Socket, TaskCompletionSource<Socket> Other)> waiting = [];
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource over = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Socket listener;
    readonly byte[] key;
    readonly TimeSpan keep;
    readonly Shelf shelf;

    public long Relayed;
    /// <summary>Nobody and nothing is in the room any more, or a newer server takes over.</summary>
    public Task Over => over.Task;

    /// <param name="folder">Where files that are left in the room lie.</param>
    /// <param name="key">What members seal their notes with. Only they get it, over SSH.</param>
    /// <param name="limit">For tests: how much may lie there, in place of what the disk has.</param>
    /// <param name="keep">How long the server stays without people and files.</param>
    public RoomServer(Socket listener, string folder, byte[] key, long? limit = null, TimeSpan? keep = null)
    {
        (this.listener, this.key, this.keep) = (listener, key, keep ?? TimeSpan.FromMinutes(1));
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
            var who = Spot.Who(socket);
            if (who is { } user && !Spot.IsPerson(user)) return;
            // From this computer's own side, before a word of whoever comes.
            var from = await Wire.ReadAsync(stream, soon.Token);
            // The own account has a new program, or another one has a newer one.
            if (from.Kind == "stop" && (who == Spot.Me || from.Speaks > Note.Version)) { over.TrySetResult(); await Task.Delay(-1, stop.Token); }
            if (from.Kind != "from") return;
            await Wire.SendAsync(stream, new Note { Kind = "hello", Speaks = Note.Version, Key = key }, soon.Token);
            var first = await Wire.ReadAsync(stream, soon.Token);
            if (first is { Kind: "relay", Token: { Length: 32 } token }) await RelayAsync(socket, stream, token);
            else if (first.Kind == "put")
            {
                var (why, fresh) = await shelf.PutAsync(socket, stream, first, stop.Token);
                if (fresh is not null) Tell(new Note { Kind = "shelf", File = fresh });
                await Wire.SendAsync(stream, new Note { Kind = why is null ? "stored" : "no", Why = why }, stop.Token);
            }
            else if (first.Kind == "get") await shelf.GetAsync(stream, first, stop.Token);
            else if (first.Kind == "drop")
            {
                if (shelf.Drop(first)) Tell(new Note { Kind = "gone", Id = first.Id });
                await Wire.SendAsync(stream, new Note { Kind = "ok" }, soon.Token);
            }
            else if (first is { Kind: "join", Secret: { Length: 16 } secret, Blob: { Length: < 1024 } blob }) await SitAsync(socket, stream, from.Seen, Room.IdOf(secret), blob);
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or OperationCanceledException or ObjectDisposedException) { }
        finally { socket.Dispose(); }
    }

    void Tell(Note note) { lock (gate) foreach (var seat in seats.Values) seat.Say(note); }

    async Task SitAsync(Socket socket, NetworkStream stream, string? seen, string id, byte[] blob)
    {
        var seat = new Seat(id, blob, socket);
        bool full;
        lock (gate)
        {
            if (seats.Remove(id, out var old)) old.Socket.Dispose();
            full = seats.Count >= MostMembers;
            if (!full)
            {
                seat.Say(new Note { Kind = "joined", Id = id, Seen = seen, Members = [.. seats.Values.Select(s => new Note.Member(s.Id, s.Blob))] });
                foreach (var lying in shelf.All) seat.Say(new Note { Kind = "shelf", File = lying });
                foreach (var other in seats.Values) other.Say(new Note { Kind = "came", Id = id, Blob = blob });
                seats[id] = seat;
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
                lock (gate) if (seats.TryGetValue(to, out var other)) other.Say(new Note { Kind = "say", Id = id, Blob = sealed_ });
            }
        }
        finally
        {
            seat.Out.Writer.TryComplete();
            lock (gate)
                if (seats.TryGetValue(id, out var now) && now == seat)
                {
                    seats.Remove(id);
                    foreach (var other in seats.Values) other.Say(new Note { Kind = "left", Id = id, Why = bye });
                }
        }
    }

    async Task RelayAsync(Socket socket, NetworkStream stream, string token)
    {
        TaskCompletionSource<Socket>? partner = null;
        Socket? other = null;
        lock (gate)
        {
            if (seats.Count == 0) return;
            if (waiting.Remove(token, out var first)) (other, partner) = (first.Socket, first.Other);
            else waiting[token] = (socket, partner = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        if (other is null)
        {
            // The second one carries both ways. This one only waits until that is over.
            var done = partner.Task;
            try { await done.WaitAsync(TimeSpan.FromSeconds(20), stop.Token); } catch (TimeoutException) { lock (gate) if (waiting.Remove(token)) return; await done; }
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
        var used = DateTime.UtcNow;
        try
        {
            while (true)
            {
                await Task.Delay(1000, stop.Token);
                foreach (var id in shelf.Sweep()) Tell(new Note { Kind = "gone", Id = id });
                lock (gate) if (seats.Count > 0 || !shelf.Empty) used = DateTime.UtcNow;
                if (DateTime.UtcNow - used > keep) { over.TrySetResult(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync() { await stop.CancelAsync(); listener.Dispose(); }
}

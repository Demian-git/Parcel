using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace Parcel.Core.Rooms;

public enum PeerState { Linking, Direct, Relayed, Away }

/// <summary>Another member of the room.</summary>
public sealed class Peer
{
    public required string Id { get; init; }
    public string Name { get; internal set; } = "";
    public PeerState State => Tunnel is { } t ? t.Direct ? PeerState.Direct : PeerState.Relayed : Gone is null ? PeerState.Linking : PeerState.Away;

    internal Tunnel? Tunnel;
    internal Channel<Word>? Takes;
    internal CancellationTokenSource? Trying;
    /// <summary>Since when the server does not see this member any more.</summary>
    internal DateTime? Gone;
}

/// <summary>The server answered, and said no.</summary>
public sealed class RefusedException(string why) : InvalidOperationException(why);

public enum RoomState { Joining, In, Lost, Closed }

/// <summary>
/// A room this app is in. The server tells who is there and passes sealed calls on; each two members then hold one connection,
/// and everything about files goes over that. It outlives the server being away.
/// </summary>
public sealed partial class Room : IAsyncDisposable
{
    static readonly TimeSpan Grace = TimeSpan.FromSeconds(45);

    readonly Lock gate = new();
    readonly CancellationTokenSource stop = new();
    readonly byte[] secret;
    readonly Dictionary<string, Peer> peers = [];
    readonly List<Transfer> transfers = [];
    readonly Dictionary<string, Meeting> meetings = [];
    readonly string name, downloads;
    readonly string? serverKey;
    readonly Socket listener = Sock.Listen();
    readonly TaskCompletionSource joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource again = new();
    string room = "";
    byte[] key = [];
    string? seen;
    Stream? server;
    readonly SemaphoreSlim turn = new(1);
    Task work = Task.CompletedTask;

    public Invite Invite { get; }
    public string Me { get; }
    public RoomState State { get; private set; } = RoomState.Joining;
    /// <summary>Why it is closed or lost.</summary>
    public string? Trouble { get; private set; }
    public Peer[] Peers { get { lock (gate) return [.. peers.Values.OrderBy(p => p.Name).ThenBy(p => p.Id)]; } }
    public Transfer[] Transfers { get { lock (gate) return [.. transfers]; } }
    public event Action? Changed;
    /// <summary>Somebody wants to send something.</summary>
    public event Action<Transfer>? Offered;

    /// <summary>Tests turn it off to see the way through the server.</summary>
    internal bool Straight { get; init; } = true;
    int Port => ((IPEndPoint)listener.LocalEndPoint!).Port;

    Room(Invite invite, string? serverKey, string name, string downloads, byte[]? device)
    {
        // The same PC is the same member when it comes back, and may take away what it put on the shelf.
        secret = HMACSHA256.HashData(device ?? RandomNumberGenerator.GetBytes(32), System.Text.Encoding.ASCII.GetBytes(invite.Code))[..16];
        (Invite, this.serverKey, this.name, this.downloads) = (invite, serverKey, name, downloads);
        Me = IdOf(secret);
    }

    public static string IdOf(byte[] secret) => Convert.ToHexStringLower(SHA256.HashData(secret).AsSpan(0, 8));

    /// <summary>Opens a room (with the server's key) or joins one. Throws an InvalidOperationException that says what is wrong.</summary>
    public static async Task<Room> EnterAsync(Invite invite, string? serverKey, string name, string downloads, byte[]? device = null, bool straight = true, CancellationToken ct = default)
    {
        var made = new Room(invite, serverKey, name, downloads, device) { Straight = straight };
        made.work = Task.Run(made.StayAsync, CancellationToken.None);
        _ = Task.Run(made.ListenAsync, CancellationToken.None);
        _ = Task.Run(made.TidyAsync, CancellationToken.None);
        try { await made.joined.Task.WaitAsync(TimeSpan.FromSeconds(25), ct); return made; }
        catch (Exception e)
        {
            await made.DisposeAsync();
            if (e is TimeoutException) throw new InvalidOperationException("서버가 답하지 않습니다.");
            throw;
        }
    }

    void Tell() => Changed?.Invoke();

    // ---- The server

    /// <summary>The network changed: do not wait for the next try.</summary>
    public void TryNow() => again.TrySetResult();

    async Task StayAsync()
    {
        (room, key) = Invite.Secrets();
        for (var tries = 0; !stop.IsCancellationRequested; tries++)
        {
            again = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try { await TalkAsync(); }
            catch (RefusedException e)
            {
                // The server said no. At the first time that is the answer; later the one who opened the room may bring it back.
                if (joined.TrySetException(e)) return;
                Lost(e.Message);
            }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                if (stop.IsCancellationRequested) break;
                var why = e is InvalidDataException ? "Parcel 방 서버가 아닙니다. 주소와 포트를 확인하세요." : e is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } ? "서버 주소를 찾지 못했습니다." : "서버에 연결하지 못했습니다.";
                if (joined.TrySetException(new InvalidOperationException(why))) return;
                if (State == RoomState.In) tries = 0;
                Lost(why);
            }
            try { await again.Task.WaitAsync(TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(tries, 5))), stop.Token); } catch (TimeoutException) { } catch (OperationCanceledException) { break; }
        }

        void Lost(string why) { (State, Trouble) = (RoomState.Lost, why); Tell(); }
    }

    /// <summary>From the port this app listens on: what the server sees of it is then the door in the router for others.</summary>
    async Task<Socket> DialServerAsync(bool fromPort, CancellationToken ct)
    {
        var socket = Sock.New(-1);
        if (fromPort) try { socket.Dispose(); socket = Sock.New(Port); } catch (SocketException) { socket = Sock.New(-1); fromPort = false; }
        socket.NoDelay = true;
        try
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(10));
            var addresses = await Dns.GetHostAddressesAsync(Invite.Host, quick.Token);
            // IPv4 first: its routers are the ones that need the door.
            SocketException? last = null;
            foreach (var address in addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
                try { await socket.ConnectAsync(Sock.Fit(new IPEndPoint(address, Invite.Port), socket), quick.Token); return socket; }
                catch (SocketException e)
                {
                    last = e;
                    socket.Dispose();
                    try { socket = Sock.New(fromPort && e.SocketErrorCode != SocketError.AddressAlreadyInUse ? Port : -1); } catch (SocketException) { socket = Sock.New(-1); }
                    socket.NoDelay = true;
                }
            throw last ?? new SocketException((int)SocketError.HostNotFound);
        }
        catch { socket.Dispose(); throw; }
    }

    async Task TalkAsync()
    {
        var socket = await DialServerAsync(true, stop.Token);
        await using var stream = new NetworkStream(socket, true);
        using var _ = stop.Token.Register(socket.Dispose);
        using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var hello = await Wire.ReadAsync(stream, soon.Token);
        if (hello.Kind != "hello" || hello.Nonce is null) throw new InvalidDataException("Not a room server.");
        if (hello.Speaks != Note.Version) throw new RefusedException(hello.Speaks > Note.Version ? "서버가 더 새 버전입니다. Parcel을 업데이트하세요." : "서버가 옛 버전입니다. 서버의 parcel-room을 새로 설치하세요.");
        await Wire.SendAsync(stream, new Note
        {
            Kind = "join", Room = room, Secret = secret,
            Proof = serverKey is null ? null : ProofOf(serverKey, hello.Nonce, room),
            Blob = Seal.Close(key, JsonSerializer.SerializeToUtf8Bytes(new Card { Name = name }, RoomJson.Default.Card), "card " + Me),
        }, soon.Token);
        var answer = await Wire.ReadAsync(stream, soon.Token);
        if (answer.Kind != "joined")
            throw new RefusedException(answer.Why switch
            {
                "key" => "방 만들기 열쇠가 맞지 않습니다.",
                "room" => "그런 방이 없습니다. 초대 코드를 확인하고, 방을 만든 사람이 들어와 있는지 물어보세요.",
                "full" => "방이나 서버가 가득 찼습니다.",
                _ => "서버가 거절했습니다.",
            });
        seen = answer.Seen;
        Stock(answer);
        lock (gate)
        {
            var here = (answer.Members ?? []).Select(m => m.Id).ToHashSet();
            foreach (var peer in peers.Values.Where(p => !here.Contains(p.Id))) peer.Gone ??= DateTime.UtcNow;
        }
        foreach (var member in answer.Members ?? []) Came(member.Id, member.Blob);
        await turn.WaitAsync();
        server = stream;
        turn.Release();
        (State, Trouble) = (RoomState.In, null);
        joined.TrySetResult();
        Tell();

        using var end = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var ping = Task.Run(async () => { while (true) { await Task.Delay(TimeSpan.FromSeconds(15), end.Token); await SayAsync(new Note { Kind = "ping" }); } });
        try
        {
            while (true)
            {
                using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(50));
                var note = await Wire.ReadAsync(stream, quiet.Token);
                switch (note)
                {
                    case { Kind: "came", Id: { } id, Blob: { } blob }: Came(id, blob); break;
                    case { Kind: "left", Id: { } id }: lock (gate) if (peers.TryGetValue(id, out var left)) left.Gone = note.Why == "bye" ? DateTime.MinValue : left.Gone ?? DateTime.UtcNow; Tell(); break;
                    case { Kind: "shelf", File: { } lying }: Lay(lying); Tell(); break;
                    case { Kind: "gone", Id: { } id }: lock (gate) shelf.Remove(id); Tell(); break;
                    case { Kind: "say", Id: { } id, Blob: { } blob }: Called(id, blob); break;
                }
            }
        }
        finally { await end.CancelAsync(); await turn.WaitAsync(); server = null; turn.Release(); }
    }

    /// <summary>Shows that one has the server's key, without sending it.</summary>
    public static byte[] ProofOf(string serverKey, byte[] nonce, string room) =>
        HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(serverKey.Trim()), (byte[])[.. nonce, .. System.Text.Encoding.ASCII.GetBytes(room)]);

    async Task SayAsync(Note note)
    {
        await turn.WaitAsync();
        try { if (server is { } to) await Wire.SendAsync(to, note, stop.Token); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        finally { turn.Release(); }
    }

    void Came(string id, byte[] blob)
    {
        // Somebody who does not know the code cannot make this, so the server cannot put anybody in.
        if (id == Me || Seal.Open(key, blob, "card " + id) is not { } text || JsonSerializer.Deserialize(text, RoomJson.Default.Card) is not { } card) return;
        Peer peer;
        lock (gate)
        {
            if (!peers.TryGetValue(id, out peer!)) peers[id] = peer = new Peer { Id = id };
            peer.Name = new string([.. card.Name.Where(c => !char.IsControl(c)).Take(40)]).Trim() is { Length: > 0 } n ? n : "이름 없음";
            peer.Gone = null;
        }
        Seek(peer);
        Tell();
    }

    // ---- Connections to members

    /// <summary>Of two, the one with the smaller id calls. The other answers.</summary>
    void Seek(Peer peer)
    {
        if (string.CompareOrdinal(Me, peer.Id) > 0) return;
        CancellationTokenSource trying;
        lock (gate)
        {
            if (peer.Tunnel is not null || peer.Trying is not null || peer.Gone is not null || stop.IsCancellationRequested) return;
            peer.Trying = trying = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        }
        _ = Task.Run(async () =>
        {
            try
            {
                for (var tries = 0; peer.Tunnel is null && peer.Gone is null; tries++)
                {
                    if (tries > 0) await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * tries)), trying.Token);
                    var meeting = new Meeting(key);
                    lock (gate) meetings[Convert.ToHexString(meeting.Id)] = meeting;
                    await SendCallAsync(peer, meeting);
                    await MeetAsync(peer, meeting, trying.Token);
                }
            }
            catch (OperationCanceledException) { }
            finally { lock (gate) if (peer.Trying == trying) peer.Trying = null; }
            if (peer.Tunnel is null && peer.Gone is null) Seek(peer);
        });
    }

    Task SendCallAsync(Peer peer, Meeting meeting)
    {
        List<string> ends = [.. Sock.Own().Select(a => new IPEndPoint(a, Port).ToString())];
        if (seen is not null && !ends.Contains(seen)) ends.Insert(0, seen);
        var call = new Call { Meeting = meeting.Id, First = meeting.Lead, Key = meeting.Public, Token = meeting.Token, Ends = [.. ends] };
        return SayAsync(new Note { Kind = "say", Id = peer.Id, Blob = Seal.Close(key, JsonSerializer.SerializeToUtf8Bytes(call, RoomJson.Default.Call), $"call {Me} {peer.Id}") });
    }

    readonly Dictionary<string, string[]> theirs = [];

    void Called(string from, byte[] blob)
    {
        if (Seal.Open(key, blob, $"call {from} {Me}") is not { } text || JsonSerializer.Deserialize(text, RoomJson.Default.Call) is not { Meeting.Length: 16, Token.Length: 32 } call) return;
        Peer? peer;
        Meeting? meeting;
        var name = Convert.ToHexString(call.Meeting);
        CancellationTokenSource? trying = null;
        lock (gate)
        {
            if (!peers.TryGetValue(from, out peer)) return;
            theirs[name] = call.Ends;
            if (call.First)
            {
                // The other calls only when it has no connection, so mine is dead as well.
                if (string.CompareOrdinal(Me, from) < 0 || meetings.ContainsKey(name)) return;
                peer.Trying?.Cancel();
                peer.Trying = trying = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                meetings[name] = meeting = new Meeting(key, call.Meeting, call.Token);
            }
            else if (!meetings.TryGetValue(name, out meeting) || !meeting.Lead) return;
        }
        try { meeting.Know(call.Key); } catch (CryptographicException) { return; }
        if (trying is null) return;
        peer.Tunnel?.Dispose();
        _ = Task.Run(async () =>
        {
            try { await SendCallAsync(peer, meeting); await MeetAsync(peer, meeting, trying.Token); }
            catch (OperationCanceledException) { }
            finally { lock (gate) if (peer.Trying == trying) peer.Trying = null; }
        });
    }

    async Task MeetAsync(Peer peer, Meeting meeting, CancellationToken ct)
    {
        var name = Convert.ToHexString(meeting.Id);
        try
        {
            var tunnel = await meeting.MeetAsync(Ends(), Port, RelayAsync, Straight, ct);
            if (tunnel is not null) Up(peer, tunnel);
        }
        catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
        finally { lock (gate) { meetings.Remove(name); theirs.Remove(name); } meeting.Dispose(); }

        // Known once the other's key is, which is when this is read.
        IEnumerable<IPEndPoint> Ends()
        {
            string[] ends;
            lock (gate) ends = theirs.GetValueOrDefault(name) ?? [];
            foreach (var end in ends.Take(16)) if (IPEndPoint.TryParse(end, out var at) && at.Port > 0) yield return at;
        }

        async Task<Socket?> RelayAsync(CancellationToken ct)
        {
            var socket = await DialServerAsync(false, ct);
            try
            {
                var stream = new NetworkStream(socket, false);
                await Wire.ReadAsync(stream, ct);
                await Wire.SendAsync(stream, new Note { Kind = "relay", Room = room, Token = meeting.Token }, ct);
                if ((await Wire.ReadAsync(stream, ct)).Kind == "go") return socket;
            }
            catch { socket.Dispose(); throw; }
            socket.Dispose();
            return null;
        }
    }

    async Task ListenAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await listener.AcceptAsync(stop.Token); }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { if (stop.IsCancellationRequested) return; await Task.Delay(100); continue; }
            _ = Task.Run(async () =>
            {
                try
                {
                    var greeting = new byte[Tunnel.Greeting];
                    using var soon = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    soon.CancelAfter(TimeSpan.FromSeconds(10));
                    for (var have = 0; have < greeting.Length;)
                        have += await socket.ReceiveAsync(greeting.AsMemory(have), soon.Token) is > 0 and var n ? n : throw new IOException();
                    Meeting? meeting;
                    lock (gate) meetings.TryGetValue(Convert.ToHexString(greeting.AsSpan(0, 16)), out meeting);
                    if (meeting is null) socket.Dispose(); else meeting.Came(socket, greeting);
                }
                catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { socket.Dispose(); }
            });
        }
    }

    void Up(Peer peer, Tunnel tunnel)
    {
        Transfer[] open;
        Channel<Word> takes;
        lock (gate)
        {
            if (stop.IsCancellationRequested) { tunnel.Dispose(); return; }
            peer.Tunnel?.Dispose();
            peer.Tunnel = tunnel;
            peer.Takes = takes = Channel.CreateUnbounded<Word>();
            open = [.. transfers.Where(t => t.Peer == peer && !t.Over)];
        }
        _ = Task.Run(async () =>
        {
            using var end = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var pump = Task.Run(() => PumpAsync(peer, tunnel, takes, end.Token));
            var ping = Task.Run(async () => { try { while (true) { await Task.Delay(TimeSpan.FromSeconds(12), end.Token); await SendAsync(tunnel, new Word { Kind = "ping" }); } } catch (OperationCanceledException) { } });
            try
            {
                // Where things stood when the last connection broke.
                foreach (var t in open)
                    if (t.Outgoing) await SendAsync(tunnel, OfferOf(t));
                    else if (t.Incoming is { } half) await SendAsync(tunnel, new Word { Kind = "take", T = t.Id, Item = half.Next, At = half.At });
                await HearAsync(peer, tunnel, end.Token);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException or SocketException) { }
            await end.CancelAsync();
            tunnel.Dispose();
            await pump;
            lock (gate)
            {
                if (peer.Tunnel != tunnel) return;
                peer.Tunnel = null;
                foreach (var t in transfers.Where(t => t.Peer == peer && t.State == TransferState.Running)) { t.State = TransferState.Waiting; t.Incoming?.Pause(); }
            }
            Seek(peer);
            Tell();
        });
        Tell();
    }

    // ---- Files

    static async Task SendAsync(Tunnel tunnel, Word word)
    {
        try { await tunnel.SendAsync(1, JsonSerializer.SerializeToUtf8Bytes(word, RoomJson.Default.Word)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException) { }
    }

    void Send(Peer peer, Word word) { if (peer.Tunnel is { } tunnel) _ = SendAsync(tunnel, word); }

    static Word OfferOf(Transfer t) => new() { Kind = "offer", T = t.Id, Name = t.Name, Files = t.Files, Total = t.Total };

    /// <summary>Offers files and folders to members. Each of them decides alone.</summary>
    public async Task OfferAsync(IEnumerable<Peer> to, IReadOnlyCollection<string> paths)
    {
        var items = await Task.Run(() => Transfer.List(paths));
        if (items.Count == 0) return;
        var (title, files) = Sum(items);
        foreach (var peer in to)
        {
            var transfer = new Transfer { Peer = peer, Outgoing = true, Name = title, Files = files, Total = items.Sum(i => i.Size), Items = items };
            lock (gate) transfers.Insert(0, transfer);
            Send(peer, OfferOf(transfer));
        }
        Tell();
    }

    static (string Title, int Files) Sum(List<Transfer.Item> items)
    {
        var tops = items.Select(i => i.Path.Split('/')[0]).Distinct().ToList();
        return (tops.Count == 1 ? tops[0] : $"{tops[0]} 외 {tops.Count - 1}개", items.Count(i => !i.Dir));
    }

    public void Accept(Transfer t)
    {
        lock (gate)
        {
            if (t.Outgoing || t.Peer is null || t.State != TransferState.Offered) return;
            if (!Fits(t.Total)) { t.Trouble = "이 PC에 남은 공간이 모자랍니다."; Changed?.Invoke(); return; }
            (t.Incoming, t.State, t.Trouble) = (new Incoming(downloads), TransferState.Waiting, null);
        }
        Send(t.Peer, new Word { Kind = "take", T = t.Id });
        Tell();
    }

    bool Fits(long size)
    {
        Directory.CreateDirectory(downloads);
        try { return new DriveInfo(Path.GetFullPath(downloads)).AvailableFreeSpace > size; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Declines an offer, or stops what is under way, on both sides.</summary>
    public void Stop(Transfer t)
    {
        bool offered;
        lock (gate)
        {
            if (t.Over) return;
            offered = t.State == TransferState.Offered && !t.Outgoing;
            End(t, offered ? TransferState.Declined : TransferState.Stopped, null);
        }
        if (t.Peer is { } peer) Send(peer, new Word { Kind = offered ? "no" : "stop", T = t.Id });
        Tell();
    }

    /// <summary>Takes finished ones off the list.</summary>
    public void Clear() { lock (gate) transfers.RemoveAll(t => t.Over); Tell(); }

    /// <summary>Inside the gate.</summary>
    static void End(Transfer t, TransferState state, string? trouble)
    {
        if (t.Over) return;
        (t.State, t.Trouble) = (state, trouble);
        if (t.Incoming is { } incoming) { t.Saved = incoming.First; incoming.Dispose(); t.Incoming = null; }
        t.Items = [];
        t.Cut?.Cancel();
    }

    async Task HearAsync(Peer peer, Tunnel tunnel, CancellationToken ct)
    {
        Transfer? current = null;
        while (true)
        {
            var (kind, body) = await tunnel.ReadAsync(ct);
            if (kind == 2)
            {
                lock (gate)
                {
                    if (current is not { State: TransferState.Running, Incoming: { } into }) continue;
                    try { into.Write(body.Span); Interlocked.Add(ref current.done, body.Length); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { Fail(current, e); }
                }
                continue;
            }
            if (kind != 1 || JsonSerializer.Deserialize(body.Span, RoomJson.Default.Word) is not { } word) continue;
            if (word.Kind == "ping") continue;
            if (word.Kind == "bye")
            {
                lock (gate) peer.Gone = DateTime.MinValue;
                return;
            }
            Transfer? t, fresh = null;
            lock (gate)
            {
                t = transfers.Find(x => x.Id == word.T && x.Peer == peer);
                switch (word.Kind)
                {
                    case "offer" when t is null && word.T is { Length: 32 } && transfers.Count(x => x.Peer == peer && x.State == TransferState.Offered) < 50:
                        var title = new string([.. (word.Name ?? "").Where(c => !char.IsControl(c)).Take(200)]);
                        transfers.Insert(0, fresh = new Transfer { Id = word.T, Peer = peer, Name = title, Files = word.Files, Total = Math.Max(0, word.Total) });
                        break;
                    // It was sent again after a break: tell what became of it.
                    case "offer" when t is { Outgoing: false, Over: true }:
                        Send(peer, new Word { Kind = t.State switch { TransferState.Done => "got", TransferState.Declined => "no", _ => "stop" }, T = t.Id });
                        break;
                    case "take" when t is { Outgoing: true, Over: false }: t.State = TransferState.Waiting; peer.Takes?.Writer.TryWrite(word); break;
                    case "take": Send(peer, new Word { Kind = "stop", T = word.T }); break;
                    case "no" when t is { Outgoing: true }: End(t, TransferState.Declined, null); break;
                    case "stop" when t is not null: End(t, word.Why is null ? TransferState.Stopped : TransferState.Failed, word.Why is null ? null : "상대 쪽에서 멈췄습니다: " + word.Why); break;
                    case "got" when t is { Outgoing: true }: Interlocked.Exchange(ref t.done, t.Total); End(t, TransferState.Done, null); break;
                    case "item" when t is { Outgoing: false, Over: false, Incoming: { } into }:
                        current = t;
                        t.State = TransferState.Running;
                        try { into.Begin(word); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException) { Fail(t, e); }
                        break;
                    case "end" when t is { Outgoing: false, Over: false, Incoming: { } into }:
                        if (into.Next != word.Item) { Fail(t, new InvalidDataException("다 오지 않았습니다.")); break; }
                        End(t, TransferState.Done, null);
                        Send(peer, new Word { Kind = "got", T = t.Id });
                        break;
                }
            }
            if (fresh is not null) Offered?.Invoke(fresh);
            Tell();
        }

        void Fail(Transfer t, Exception e)
        {
            End(t, TransferState.Failed, e is InvalidDataException ? e.Message : "파일을 저장하지 못했습니다. " + e.Message);
            Send(peer, new Word { Kind = "stop", T = t.Id, Why = "파일을 저장하지 못했습니다." });
            Tell();
        }
    }

    /// <summary>Sends what was taken, one after the other.</summary>
    async Task PumpAsync(Peer peer, Tunnel tunnel, Channel<Word> takes, CancellationToken ct)
    {
        var buffer = new byte[Tunnel.Most - 1];
        try
        {
            await foreach (var take in takes.Reader.ReadAllAsync(ct))
            {
                Transfer? t;
                List<Transfer.Item> items;
                lock (gate)
                {
                    t = transfers.Find(x => x.Id == take.T && x.Peer == peer);
                    if (t is null || t.Over) continue;
                    items = t.Items;
                    if (take.Item < 0 || take.Item > items.Count || take.At < 0) continue;
                    t.State = TransferState.Running;
                    Interlocked.Exchange(ref t.done, items.Take(take.Item).Sum(i => i.Size) + take.At);
                }
                Tell();
                string? why = null;
                for (var i = take.Item; i < items.Count && why is null && !t.Over; i++) why = await OneAsync(t, items[i], i, i == take.Item ? take.At : 0);
                if (t.Over) continue;
                if (why is null) { await SendAsync(tunnel, new Word { Kind = "end", T = t.Id, Item = items.Count }); continue; }
                lock (gate) End(t, TransferState.Failed, why);
                await SendAsync(tunnel, new Word { Kind = "stop", T = t.Id, Why = why });
                Tell();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or SocketException) { }

        async Task<string?> OneAsync(Transfer t, Transfer.Item item, int number, long at)
        {
            var head = new Word { Kind = "item", T = t.Id, Item = number, At = at, Path = item.Path, Size = item.Size, Time = item.Time, Dir = item.Dir };
            if (item.Dir || item.Size == 0) { await SendAsync(tunnel, head); return null; }
            FileStream file;
            try
            {
                file = new FileStream(item.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (file.Length != item.Size || File.GetLastWriteTimeUtc(item.Full) != item.Time) { file.Dispose(); return $"보내기 전에 파일이 바뀌었습니다: {item.Path}"; }
                file.Position = at;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"파일을 읽지 못했습니다: {item.Path}"; }
            await using (file)
            {
                await SendAsync(tunnel, head);
                for (var left = item.Size - at; left > 0 && !t.Over;)
                {
                    int got;
                    try { got = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)), ct); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"파일을 읽지 못했습니다: {item.Path}"; }
                    if (got == 0) return $"보내는 중에 파일이 바뀌었습니다: {item.Path}";
                    await tunnel.SendAsync(2, buffer.AsMemory(0, got), ct);
                    Interlocked.Add(ref t.done, got);
                    left -= got;
                }
            }
            return null;
        }
    }

    // ---- Leaving

    /// <summary>Members who are gone for a while, or said goodbye, are taken off.</summary>
    async Task TidyAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(1000, stop.Token);
                var changed = false;
                lock (gate)
                    foreach (var peer in peers.Values.Where(p => p.Gone is { } since && p.Tunnel is null && DateTime.UtcNow - since > Grace).ToList())
                    {
                        peer.Trying?.Cancel();
                        peers.Remove(peer.Id);
                        foreach (var t in transfers.Where(t => t.Peer == peer)) End(t, TransferState.Failed, "상대가 방에서 나갔습니다.");
                        changed = true;
                    }
                if (changed) Tell();
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (State == RoomState.Closed) return;
        State = RoomState.Closed;
        Tunnel[] open;
        lock (gate) open = [.. peers.Values.Select(p => p.Tunnel).OfType<Tunnel>()];
        try { await Task.WhenAll(open.Select(t => SendAsync(t, new Word { Kind = "bye" })).Append(SayAsync(new Note { Kind = "leave" }))).WaitAsync(TimeSpan.FromSeconds(2)); } catch (TimeoutException) { }
        // The others hang up when they have read the goodbye. Cut off earlier, it could be lost.
        for (var i = 0; i < 75 && Peers.Any(p => p.Tunnel is not null); i++) await Task.Delay(20);
        await stop.CancelAsync();
        listener.Dispose();
        lock (gate)
        {
            foreach (var tunnel in open) tunnel.Dispose();
            foreach (var t in transfers) End(t, TransferState.Stopped, null);
        }
        try { await work.WaitAsync(TimeSpan.FromSeconds(3)); } catch (TimeoutException) { }
        Tell();
    }
}

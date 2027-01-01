using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Parcel.Core.Rooms;
using Parcel.Hosting;
using Xunit;

namespace Parcel.Tests;

/// <summary>Straight to a test's server, without the SSH before it.</summary>
public sealed class TestDoor(int server) : IDoor
{
    public async Task<Stream> OpenAsync(int port, CancellationToken ct)
    {
        var socket = Sock.New(port > 0 ? port : -1);
        try { await socket.ConnectAsync(Sock.Fit(new IPEndPoint(IPAddress.Loopback, server), socket), ct); }
        catch { socket.Dispose(); throw; }
        var stream = new NetworkStream(socket, true);
        await Wire.SendAsync(stream, new Note { Kind = "from", Room = Room, Seen = $"127.0.0.1:{((IPEndPoint)socket.LocalEndPoint!).Port}" }, ct);
        return stream;
    }

    public required string Room { get; init; }
}

/// <summary>A real server and real members on this PC, each with folders of their own.</summary>
public abstract class RoomTests : IAsyncDisposable
{
    protected readonly string home = Directory.CreateTempSubdirectory("parcel-room-").FullName;
    protected RoomServer server = null!;
    protected int port;
    protected readonly List<Room> rooms = [];

    protected RoomTests() => Serve();

    /// <summary>A server on the same port as the last one, which has to be gone.</summary>
    protected void Serve(long? space = null)
    {
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
        listener.Listen(128);
        port = ((IPEndPoint)listener.LocalEndPoint!).Port;
        server = new RoomServer(listener, Path.Combine(home, "server"), null, space ?? 1_000_000_000);
    }

    protected string Downloads(string name) => Path.Combine(home, name);
    protected static Invite Fresh() => Invite.New("kim", "room.example.com", 22);
    protected IDoor DoorOf(Invite invite) => new TestDoor(port) { Room = invite.Secrets().Room };

    protected async Task<Room> EnterAsync(Invite invite, string name, bool straight = true, byte[]? device = null)
    {
        var room = await Room.EnterAsync(invite, name, Downloads(name), device, DoorOf(invite), straight);
        lock (rooms) rooms.Add(room);
        return room;
    }

    protected static async Task Until(Func<bool> done, string what, int seconds = 30, int pause = 20)
    {
        for (var watch = Stopwatch.StartNew(); !done(); await Task.Delay(pause)) if (watch.Elapsed.TotalSeconds > seconds) Assert.Fail("Not in time: " + what);
    }

    protected string Make(string path, int size)
    {
        var full = Path.Combine(home, "from", path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, RandomNumberGenerator.GetBytes(size));
        return full;
    }

    protected static void Same(string a, string b) => Assert.Equal(SHA256.HashData(File.ReadAllBytes(a)), SHA256.HashData(File.ReadAllBytes(b)));

    public async ValueTask DisposeAsync()
    {
        foreach (var room in rooms) await room.DisposeAsync();
        await server.DisposeAsync();
        await Task.Delay(100);
        try { Directory.Delete(home, true); } catch (IOException) { }
    }
}

public sealed class DirectRoomTests : RoomTests
{
    [Fact]
    public async Task Everybody_gets_files_straight_from_the_sender()
    {
        var invite = Fresh();
        var a = await EnterAsync(invite, "가람");
        var (b, c) = (await EnterAsync(Invite.Parse(invite.ToString().ToLowerInvariant())!, "나리"), await EnterAsync(invite, "다온"));
        await Until(() => rooms.All(r => r.Peers.Length == 2 && r.Peers.All(p => p.State == PeerState.Direct)), "all connected");
        Assert.Equal(["나리", "다온"], a.Peers.Select(p => p.Name));

        var big = Make("여행/사진/큰 파일.bin", 40_000_000);
        Make("여행/빈 파일.txt", 0);
        Directory.CreateDirectory(Path.Combine(home, "from", "여행", "빈 폴더"));
        File.SetLastWriteTimeUtc(big, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        // Something of that name is here already, and stays.
        Directory.CreateDirectory(Path.Combine(Downloads("나리"), "여행"));
        await a.OfferAsync(a.Peers, [Path.Combine(home, "from", "여행")]);
        await Until(() => b.Transfers.Length == 1 && c.Transfers.Length == 1, "offers");
        var (tb, tc) = (b.Transfers[0], c.Transfers[0]);
        Assert.Equal(("여행", 2, 40_000_000L), (tb.Name, tb.Files, tb.Total));
        Assert.False(Directory.Exists(Downloads("다온")));
        b.Accept(tb);
        c.Stop(tc);
        await Until(() => a.Transfers.All(t => t.Over), "both ends");
        Assert.Equal([TransferState.Declined, TransferState.Done], a.Transfers.Select(t => t.State));
        Assert.Equal(TransferState.Done, tb.State);
        var got = Path.Combine(Downloads("나리"), "여행 (2)");
        Assert.Equal(got, tb.Saved);
        Same(big, Path.Combine(got, "사진", "큰 파일.bin"));
        Assert.Equal(File.GetLastWriteTimeUtc(big), File.GetLastWriteTimeUtc(Path.Combine(got, "사진", "큰 파일.bin")));
        Assert.True(File.Exists(Path.Combine(got, "빈 파일.txt")) && Directory.Exists(Path.Combine(got, "빈 폴더")));
        Assert.Equal(0, server.Relayed);

        // Connections between members do without the server. Both ways at once.
        await server.DisposeAsync();
        await Until(() => rooms.All(r => r.State == RoomState.Lost), "the server is missed");
        var (one, two) = (Make("하나.bin", 20_000_000), Make("둘.bin", 20_000_000));
        await Task.WhenAll(a.OfferAsync(a.Peers.Where(p => p.Name == "나리"), [one]), b.OfferAsync(b.Peers.Where(p => p.Name == "가람"), [two]));
        await Until(() => a.Transfers[0].State == TransferState.Offered && a.Transfers.Any(t => !t.Outgoing) && b.Transfers.Any(t => t.Name == "하나.bin"), "offers without the server");
        a.Accept(a.Transfers.First(t => !t.Outgoing));
        b.Accept(b.Transfers.First(t => t.Name == "하나.bin"));
        await Until(() => a.Transfers.Concat(b.Transfers).All(t => t.Over), "both ways");
        Same(one, Path.Combine(Downloads("나리"), "하나.bin"));
        Same(two, Path.Combine(Downloads("가람"), "둘.bin"));

        // The server comes back and knows nothing. All find each other again.
        Serve();
        foreach (var r in rooms) r.TryNow();
        await Until(() => rooms.All(r => r.State == RoomState.In), "back", 40);
        await c.DisposeAsync();
        await Until(() => a.Peers.Length == 1 && b.Peers.Length == 1, "a goodbye is seen at once", 5);
    }
}

public sealed class RelayRoomTests : RoomTests
{
    [Fact]
    public async Task Where_no_straight_way_is_the_server_carries_and_breaks_are_mended()
    {
        var invite = Fresh();
        var a = await EnterAsync(invite, "가람", straight: false);
        var b = await EnterAsync(invite, "나리", straight: false);
        await Until(() => a.Peers is [{ State: PeerState.Relayed }] && b.Peers is [{ State: PeerState.Relayed }], "relayed");
        var big = Make("큰 파일.bin", 150_000_000);
        await a.OfferAsync(a.Peers, [big, Make("작은 파일.bin", 1000)]);
        await Until(() => b.Transfers.Length == 1, "offer");
        Assert.Equal("큰 파일.bin 외 1개", b.Transfers[0].Name);
        b.Accept(b.Transfers[0]);
        await Until(() => b.Transfers[0].Done > 5_000_000, "under way", pause: 0);
        // The server dies in the middle and comes back with nothing in its memory.
        await server.DisposeAsync();
        var first = server.Relayed;
        Assert.InRange(first, 5_000_000, 149_000_000);
        await Until(() => b.Transfers[0].State == TransferState.Waiting, "the break is seen");
        Serve();
        foreach (var r in rooms) r.TryNow();
        await Until(() => a.Transfers[0].Over && b.Transfers[0].Over, "the rest", 60);
        Assert.Equal((TransferState.Done, TransferState.Done), (a.Transfers[0].State, b.Transfers[0].State));
        Same(big, Path.Combine(Downloads("나리"), "큰 파일.bin"));
        // It went on where it was, and did not begin again.
        Assert.True(first + server.Relayed < 165_000_000, $"{first} + {server.Relayed}");

        // Stopped by the one who gets it: nothing half stays.
        await a.OfferAsync(a.Peers, [big]);
        await Until(() => b.Transfers.Length == 2, "offer");
        b.Accept(b.Transfers[0]);
        await Until(() => b.Transfers[0].Done > 1_000_000, "under way");
        b.Stop(b.Transfers[0]);
        await Until(() => a.Transfers[0].State == TransferState.Stopped, "stopped on both sides");
        Assert.Equal(["작은 파일.bin", "큰 파일.bin"], Directory.GetFiles(Downloads("나리")).Select(Path.GetFileName).Order());
    }
}

public sealed class ShelfRoomTests : RoomTests
{
    [Fact]
    public async Task What_is_left_in_a_room_is_there_for_all_until_its_time_is_over()
    {
        var invite = Fresh();
        var device = RandomNumberGenerator.GetBytes(32);
        var a = await EnterAsync(invite, "가람", device: device);
        var b = await EnterAsync(invite, "나리");
        var big = Make("앨범/큰 파일.bin", 120_000_000);
        var small = Make("앨범/글.txt", 10);
        File.WriteAllText(small, "아주 비밀스러운 글");
        await a.LeaveAsync([Path.Combine(home, "from", "앨범")], TimeSpan.FromHours(1));
        // The server breaks off in the middle of the upload.
        await Until(() => a.Transfers[0].Done > 5_000_000, "under way", pause: 0);
        await server.DisposeAsync();
        Assert.Empty(b.Shelf);
        Serve();
        await Until(() => a.Transfers[0].Over, "uploaded");
        Assert.Equal((TransferState.Done, null), (a.Transfers[0].State, a.Transfers[0].Trouble));
        foreach (var r in rooms) r.TryNow();
        await Until(() => a.Shelf.Length == 1 && b.Shelf.Length == 1, "seen by both");
        var left = b.Shelf[0];
        Assert.Equal(("앨범", "가람", false, 2), (left.Name, left.By, left.Mine, left.Files));
        Assert.InRange(left.Until - DateTime.UtcNow, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
        Assert.True(a.Shelf[0].Mine);

        // On the server nothing of it can be read, not even a name.
        var stored = Directory.GetFiles(Path.Combine(home, "server"), "*", SearchOption.AllDirectories);
        Assert.Equal(2, stored.Length);
        foreach (var file in stored)
            foreach (var word in new[] { "앨범", "글.txt", "가람", "비밀스러운" }) Assert.Equal(-1, File.ReadAllBytes(file).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(word)));

        // Everybody leaves, the server starts anew, and it is still there. Others come later.
        foreach (var r in rooms) await r.DisposeAsync();
        await server.DisposeAsync();
        Serve();
        var late = await EnterAsync(invite, "다온");
        await Until(() => late.Shelf.Length == 1, "still there");
        late.Fetch(late.Shelf[0]);
        await Until(() => late.Transfers[0].Done > 5_000_000, "under way", pause: 0);
        await server.DisposeAsync();
        Serve();
        await Until(() => late.Transfers[0].Over, "downloaded", 60);
        Assert.Equal((TransferState.Done, null), (late.Transfers[0].State, late.Transfers[0].Trouble));
        Same(big, Path.Combine(Downloads("다온"), "앨범", "큰 파일.bin"));
        Same(small, Path.Combine(Downloads("다온"), "앨범", "글.txt"));

        // Only who put it there takes it away, also after coming back.
        late.TryNow();
        await Until(() => late.State == RoomState.In, "back");
        await late.RemoveAsync(late.Shelf[0]);
        Assert.Single(late.Shelf);
        var again = await EnterAsync(invite, "가람", device: device);
        await Until(() => again.Shelf is [{ Mine: true }], "mine");
        await again.LeaveAsync([small], TimeSpan.FromSeconds(2));
        await Until(() => late.Shelf.Length == 2, "a second one");
        await again.RemoveAsync(again.Shelf.Single(l => l.Name == "앨범"));
        await Until(() => late.Shelf is [{ Name: "글.txt" }], "taken away");
        await Until(() => late.Shelf.Length == 0 && Directory.GetFileSystemEntries(Path.Combine(home, "server")).Length == 0, "its time is over", 8);
    }
}

public sealed class DoorRoomTests : RoomTests
{
    [Fact]
    public async Task A_full_server_and_a_wrong_one_are_told()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        // For everybody who comes: a test beside this one may knock at a wrong port.
        _ = Task.Run(async () => { try { while (true) _ = GreetAsync(await silent.AcceptTcpClientAsync()); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { } });
        static async Task GreetAsync(TcpClient guest)
        {
            using (guest) try { await guest.GetStream().WriteAsync("SSH-2.0-OpenSSH_9.9\r\n"u8.ToArray()); await guest.GetStream().CopyToAsync(Stream.Null); } catch (IOException) { }
        }
        var wrong = new TestDoor(((IPEndPoint)silent.LocalEndpoint).Port) { Room = "x" };
        Assert.Contains("방이 열리지 않습니다", (await Assert.ThrowsAsync<InvalidOperationException>(() => Room.EnterAsync(Fresh(), "누구", Downloads("누구"), door: wrong))).Message);

        await server.DisposeAsync();
        Serve(space: 1000);
        var a = await EnterAsync(Fresh(), "가람");
        await a.LeaveAsync([Make("크다.bin", 5000)], TimeSpan.FromHours(1));
        await Until(() => a.Transfers[0].Over, "too big");
        Assert.Equal((TransferState.Failed, "서버에 남은 공간이 모자랍니다."), (a.Transfers[0].State, a.Transfers[0].Trouble));
    }

    [Fact]
    public async Task Nonsense_from_a_member_stops_nobody()
    {
        var invite = Fresh();
        var a = await EnterAsync(invite, "가람");
        var (room, key) = (invite.Secrets().Room, invite.Secrets().Key);
        foreach (var card in new[] { "{}", "not json", "{\"name\":null}", "{\"name\":\"나리\"}" })
        {
            await using var stream = await DoorOf(invite).OpenAsync(0, default);
            await Wire.ReadAsync(stream);
            var secret = RandomNumberGenerator.GetBytes(16);
            var me = Room.IdOf(secret);
            byte[] Sealed(string text, string about) => Seal.Close(key, System.Text.Encoding.UTF8.GetBytes(text), about);
            await Wire.SendAsync(stream, new Note { Kind = "join", Room = room, Secret = secret, Blob = Sealed(card, "card " + me) });
            Assert.Equal("joined", (await Wire.ReadAsync(stream)).Kind);
            foreach (var call in new[] { "{}", "x", "{\"meeting\":\"AAAAAAAAAAAAAAAAAAAAAA==\",\"first\":true,\"key\":\"AAAA\",\"ends\":[\"x\",null],\"token\":\"00000000000000000000000000000000\"}" })
                await Wire.SendAsync(stream, new Note { Kind = "say", Id = a.Me, Blob = Sealed(call, $"call {me} {a.Me}") });
            await Wire.SendAsync(stream, new Note { Kind = "say", Id = a.Me, Blob = [1, 2, 3] });
            if (card.Contains("나리")) await Until(() => a.Peers.Any(p => p.Name == "나리"), "the one good card");
            else { await Task.Delay(150); Assert.Empty(a.Peers); }
            await Wire.SendAsync(stream, new Note { Kind = "leave" });
            // As the app does: the server hangs up when it has read the goodbye. Cut off with something unread, Windows drops it.
            try { while (true) await Wire.ReadAsync(stream).WaitAsync(TimeSpan.FromSeconds(10)); } catch (IOException) { }
        }
        await Until(() => a.Peers.Length == 0, "gone again");
        Assert.Equal(RoomState.In, a.State);
        var b = await EnterAsync(invite, "다온");
        await Until(() => b.Peers is [{ State: PeerState.Direct }], "still works");

        // No place for what comes: told, not crashed.
        File.WriteAllText(Downloads("다온"), "a file where the folder should be");
        await a.OfferAsync(a.Peers, [Make("x.bin", 10)]);
        await Until(() => b.Transfers.Length == 1, "offer");
        b.Accept(b.Transfers[0]);
        await Until(() => a.Transfers[0].Over && b.Transfers[0].Over, "failed on both sides");
        Assert.Equal((TransferState.Failed, TransferState.Failed), (a.Transfers[0].State, b.Transfers[0].State));
    }

    [Fact]
    public void Invites_are_read_as_people_type_them()
    {
        var invite = Fresh();
        Assert.Matches("^kim@room.example.com/[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$", invite.ToString());
        var typed = Invite.Parse($" {invite.ToString().Split('/')[0]}/{invite.Code.ToLowerInvariant()}\n")!;
        Assert.Equal((invite.Secrets().Room, invite.Secrets().LoginLine()), (typed.Secrets().Room, typed.Secrets().LoginLine()));
        var other = Invite.Parse("a@b@1.2.3.4:99/oOiL-aaaa-bbbb")!;
        Assert.Equal(("a@b", "1.2.3.4", 99, "0011AAAABBBB"), (other.User, other.Host, other.Port, other.Code));
        Assert.Equal("kim@[fe80::1]:99", Invite.New("kim", "fe80::1", 99).Address);
        Assert.Equal("fe80::1", Invite.Parse("kim@[fe80::1]:99/AAAA-BBBB-CCCC")!.Host);
        foreach (var bad in new[] { "", "abc", "host/AAAA-BBBB-CCCC", "k@host/123", "k@host/AAAA-BBBB-CCCC-DDDD", "@host/AAAA-BBBB-CCCC", "k@/AAAA-BBBB-CCCC" }) Assert.Null(Invite.Parse(bad));
    }

    [Fact]
    public void Names_cannot_lead_out_of_the_folder()
    {
        var folder = Downloads("받기");
        Directory.CreateDirectory(folder);
        foreach (var bad in new[] { "..", "../x", "a/../../x", "", "/etc/x", "a//b", " . " })
            using (var into = new Incoming(folder)) Assert.Throws<InvalidDataException>(() => into.Begin(new Word { Kind = "item", Path = bad, Size = 1 }));
        Assert.Empty(Directory.GetFileSystemEntries(home, "x"));
        Assert.Equal(["_CON.txt", "_com1", "a_b_c", "x", "comma"], new[] { "CON.txt", "com1", "a:b\\c", "x. .", "comma" }.Select(Incoming.Clean));
        using var more = new Incoming(folder);
        more.Begin(new Word { Kind = "item", Path = "a.txt", Size = 2 });
        Assert.Throws<InvalidDataException>(() => more.Write(new byte[3]));
    }
}

using System.Diagnostics;
using Parcel.Core;
using Parcel.Core.Rooms;
using Parcel.Hosting;
using Xunit;

namespace Parcel.Tests;

/// <summary>Rooms as they are in the end: over a real sshd, with the program the app puts there.</summary>
public sealed class SshRoomTests : IAsyncDisposable
{
    public static bool Possible => SftpServer.HasOpenSsh;
    readonly SftpServer sshd = new(openSsh: true);
    readonly List<RoomKeeper> keepers = [];
    string Folder => Path.Combine(sshd.Home, "with space", "room");
    /// <summary>All accounts of a computer meet under one name, so each test has its own.</summary>
    readonly string place = "parcel-room-" + Guid.NewGuid().ToString("n")[..8];
    static readonly Version One = new(1, 0, 0, 0), Two = new(1, 1, 0, 0);

    static Stream Program(string kind)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Directory.Build.props"))) root = Path.GetDirectoryName(root)!;
        return File.OpenRead(Path.Combine(root, "vendor", $"parcel-room-{kind}.gz"));
    }

    RoomHost Host(Version? version = null) => new(Program, version ?? One, Folder, place);

    RoomKeeper Keeper(string name, RoomHost? host = null)
    {
        var keeper = new RoomKeeper(new Settings(), () => { }, Path.Combine(sshd.Home, name), host ?? Host());
        keepers.Add(keeper);
        return keeper;
    }

    static async Task Until(Func<bool> done, string what, int seconds = 30)
    {
        for (var watch = Stopwatch.StartNew(); !done(); await Task.Delay(20)) if (watch.Elapsed.TotalSeconds > seconds) Assert.Fail("Not in time: " + what);
    }

    Process[] Running() => [.. Process.GetProcessesByName("parcel-room").Where(p => p.MainModule?.FileName == Path.Combine(Folder, "parcel-room"))];

    Server Known(SftpServer at)
    {
        var server = at.Server();
        server.HostKeys = string.Join(' ', File.ReadAllText(at.HostKeyFile + ".pub").Split(' ')[..2]);
        return server;
    }

    [Fact(Skip = "Needs OpenSSH's server", SkipUnless = nameof(Possible))]
    public async Task Whoever_has_a_key_picks_the_server_and_is_in()
    {
        // What 0.8 left there, between lines of the user's own.
        var before = File.ReadAllText(sshd.Allowed).TrimEnd('\n');
        File.WriteAllText(sshd.Allowed, $"{before}\nrestrict,command=\"'{Folder}/parcel-room' pipe 0123456789abcdef0123456789abcdef\" ecdsa-sha2-nistp256 {new string('A', 120)} parcel-room:0123456789abcdef0123456789abcdef\n# mine");
        Directory.CreateDirectory(Path.Combine(Folder, "files", "0123456789abcdef0123456789abcdef"));
        var server = Known(sshd);
        var (a, b) = (Keeper("가람"), Keeper("나리"));

        // A server that shows another key than the one known gets nothing.
        var right = server.HostKeys;
        server.HostKeys = "ecdsa-sha2-nistp256 AAAA";
        Assert.Contains("서버의 열쇠가 전과 다릅니다", await a.EnterAsync(server, "가람"));
        server.HostKeys = right;
        // Two at once, on a server that has nothing yet.
        Assert.All(await Task.WhenAll(a.EnterAsync(server, "가람"), b.EnterAsync(server, "나리")), Assert.Null);
        await Until(() => a.Room!.Peers is [{ State: PeerState.Direct }] && b.Room!.Peers is [{ State: PeerState.Direct }], "connected");
        Assert.Equal(before + "\n# mine", File.ReadAllText(sshd.Allowed));
        Assert.False(Directory.Exists(Path.Combine(Folder, "files")));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Folder, "key")));

        // A big file to the other, and one for all.
        var file = Path.Combine(sshd.Home, "큰 파일.bin");
        File.WriteAllBytes(file, System.Security.Cryptography.RandomNumberGenerator.GetBytes(60_000_000));
        await a.Room!.OfferAsync(a.Room!.Peers, [file]);
        await Until(() => b.Room!.Transfers.Length == 1, "offer");
        b.Room!.Accept(b.Room!.Transfers[0]);
        await Until(() => b.Room!.Transfers[0].State == TransferState.Done, "sent");
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(sshd.Home, "나리", "큰 파일.bin")));
        await a.Room!.LeaveAsync([file], TimeSpan.FromHours(1));
        await Until(() => a.Room!.Transfers[0].State == TransferState.Done && b.Room!.Shelf.Length == 1, "left in the room");
        b.Room!.Fetch(b.Room!.Shelf[0]);
        await Until(() => b.Room!.Transfers[0].State == TransferState.Done, "fetched");
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(sshd.Home, "나리", "큰 파일 (2).bin")));

        // Somebody without a key stays outside.
        var stranger = Known(sshd);
        stranger.KeyFile = KeyFiles.Create(Path.Combine(sshd.Home, "stranger"));
        var c = Keeper("다온");
        Assert.Contains(SshDoor.NoRoom, await c.EnterAsync(stranger, "다온"));

        // The server starts anew: the program comes back by itself, with the files.
        sshd.Stop();
        foreach (var p in Running()) { p.Kill(); p.WaitForExit(); }
        await Until(() => a.Room!.State == RoomState.Lost && b.Room!.State == RoomState.Lost, "missed");
        sshd.Again();
        a.Room!.TryNow(); b.Room!.TryNow();
        await Until(() => a.Room is { State: RoomState.In, Shelf.Length: 1 } && b.Room!.State == RoomState.In, "back");
        Assert.Null(await c.EnterAsync(server, "다온"));
        await Until(() => c.Room!.Peers.Length == 2 && c.Room.Peers.All(p => p.State == PeerState.Direct), "the third one");

        // An older or equal app leaves the program alone. A newer one replaces it, and all go on with that.
        var started = Running().Min(p => p.StartTime);
        await Host().PrepareAsync(server);
        Assert.Equal(started, Running().Min(p => p.StartTime));
        await Host(Two).PrepareAsync(server);
        await Until(() => !Running().Any(p => p.StartTime == started), "the old one ends");
        a.Room!.TryNow();
        await Until(() => a.Room!.State == RoomState.In && Running().Length > 0, "on the new one");
        started = Running().Min(p => p.StartTime);
        await Host().PrepareAsync(server);
        Assert.Equal(started, Running().Min(p => p.StartTime));
    }

    /// <summary>Two accounts that may not look into each other's folders. Their names, when this computer has them for the test.</summary>
    static readonly string[] Accounts = (Environment.GetEnvironmentVariable("PARCEL_ACCOUNTS") ?? "").Split(',');
    public static bool HasAccounts => Accounts.Length == 2;

    [Fact(Skip = "Needs two accounts and sudo, which the check on GitHub has", SkipUnless = nameof(HasAccounts), Timeout = 180_000)]
    public async Task Different_accounts_of_a_server_meet()
    {
        using var all = new SftpServer(openSsh: true, root: true);
        var (one, two) = (Known(all), Known(all));
        (one.User, two.User) = (Accounts[0], Accounts[1]);
        var host = new RoomHost(Program, One, RoomHost.Folder, place);
        var (a, b) = (Keeper("가람", host), Keeper("나리", host));
        Assert.Null(await a.EnterAsync(one, "가람"));
        Assert.Null(await b.EnterAsync(two, "나리"));
        await Until(() => a.Room!.Peers is [{ State: PeerState.Direct }] && b.Room!.Peers is [{ State: PeerState.Direct }], "connected");
        Assert.Equal([Accounts[0]], await KeepersAsync());
        var file = Path.Combine(sshd.Home, "함께.bin");
        File.WriteAllBytes(file, System.Security.Cryptography.RandomNumberGenerator.GetBytes(20_000_000));
        await a.Room!.LeaveAsync([file], TimeSpan.FromHours(1));
        await Until(() => b.Room!.Shelf is [{ By: "가람" }], "left in the room");

        // The computer starts anew, and the other account is back first. Its server cannot see what lies with the first.
        await a.DisposeAsync();
        await SudoAsync("pkill", "-u", Accounts[0], "parcel-room");
        b.Room!.TryNow();
        await Until(() => b.Room!.State == RoomState.In && b.Room.Shelf.Length == 0, "the other account keeps the room");
        Assert.Equal([Accounts[1]], await KeepersAsync());
        // When the first is back, its files come along.
        var again = Keeper("가람", host);
        Assert.Null(await again.EnterAsync(one, "가람"));
        await Until(() => b.Room!.Shelf is [{ By: "가람" }] && again.Room!.Shelf.Length == 1, "carried over");
        Assert.InRange(b.Room!.Shelf[0].Until - DateTime.UtcNow, TimeSpan.FromMinutes(55), TimeSpan.FromMinutes(61));
        b.Room!.Fetch(b.Room!.Shelf[0]);
        await Until(() => b.Room!.Transfers is [{ State: TransferState.Done }], "fetched");
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(sshd.Home, "나리", "함께.bin")));
        foreach (var name in Accounts) Assert.Equal("700", (await SudoAsync("stat", "-c", "%a", $"/home/{name}/.local/share/parcel-room")).Trim());
        Assert.Equal("", (await SudoAsync("find", $"/home/{Accounts[0]}/.local/share/parcel-room/shelf", "-type", "f")).Trim());

        // A service that nobody logs in to gets nothing from the room.
        var python = $"import socket; s=socket.socket(socket.AF_UNIX); s.connect('\\0{place}'); s.settimeout(5); b=b'{{\"kind\":\"from\"}}'; s.send(len(b).to_bytes(4,'big')+b)\ntry: print('got', len(s.recv(999)))\nexcept ConnectionError: print('got 0')";
        Assert.Equal("got 0", (await SudoAsync("-u", "nobody", "python3", "-c", python)).Trim());
        Assert.StartsWith("got", (await SudoAsync("-u", Accounts[0], "python3", "-c", python)).Trim());
        Assert.NotEqual("got 0", (await SudoAsync("-u", Accounts[0], "python3", "-c", python)).Trim());

        async Task<string[]> KeepersAsync() => [.. (await SudoAsync("ps", "-eo", "user:32,args")).Split('\n').Where(l => l.Contains("parcel-room serve " + place)).Select(l => l.Split(' ')[0]).Distinct()];
    }

    static async Task<string> SudoAsync(params string[] command)
    {
        using var process = Process.Start(new ProcessStartInfo("sudo", ["-n", .. command]) { RedirectStandardOutput = true })!;
        var said = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return said;
    }

    [Fact(Skip = "Needs OpenSSH's server", SkipUnless = nameof(Possible))]
    public async Task Every_kind_of_key_that_drives_take_leads_into_the_room_too()
    {
        string[][] kinds = [["ed25519", "", ""], ["ed25519", "암호 word", ""], ["rsa", "", "PEM"], ["ecdsa", "secret", "PEM"], ["rsa", "secret", "PKCS8"]];
        var server = Known(sshd);
        foreach (var (kind, i) in kinds.Select((k, i) => (k, i)))
        {
            var file = Path.Combine(sshd.Home, "key" + i);
            List<string> arguments = ["-q", "-t", kind[0], "-N", kind[1], "-f", file];
            if (kind[2].Length > 0) arguments.AddRange(["-m", kind[2]]);
            using (var make = Process.Start("ssh-keygen", arguments)) { await make.WaitForExitAsync(); Assert.Equal(0, make.ExitCode); }
            File.AppendAllText(sshd.Allowed, File.ReadAllText(file + ".pub"));
            (server.KeyFile, server.Passphrase) = (file, kind[1].Length > 0 ? Secret.Protect(kind[1]) : null);
            await Host().PrepareAsync(server);
            await using (var stream = await Host().Door(server).OpenAsync(0, default)) Assert.Equal("hello", (await Wire.ReadAsync(stream)).Kind);
            if (kind[1].Length == 0) continue;
            server.Passphrase = Secret.Protect("wrong");
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => Host().PrepareAsync(server));
            await Assert.ThrowsAsync<RefusedException>(() => Host().Door(server).OpenAsync(0, default));
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var keeper in keepers) await keeper.DisposeAsync();
        foreach (var p in Running()) p.Kill();
        sshd.Dispose();
    }
}

/// <summary>The way in, on Windows as well: rclone's SSH server lets keys in, but runs no programs.</summary>
public sealed class SshLinkTests
{
    [Fact]
    public async Task A_key_comes_in_from_a_chosen_port()
    {
        using var sshd = new SftpServer(openSsh: false);
        var (known, other) = (HostKey(sshd.HostKeyFile), KeyFiles.Create(Path.Combine(sshd.Home, "other")));
        static string HostKey(string file) => string.Join(' ', File.ReadAllText(file + ".pub").Split(' ')[..2]);
        Task<SshLink> Open(string key, string? hostKeys, int port) => SshLink.OpenAsync("127.0.0.1", sshd.Port, "kim", RoomHost.Load(key, null), hostKeys, port, CancellationToken.None);
        using var listener = Sock.Listen();
        var port = ((System.Net.IPEndPoint)listener.LocalEndPoint!).Port;
        using (await Open(sshd.Key, known, port))
            Assert.Contains(System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections(), c => c.LocalEndPoint.Port == port && c.RemoteEndPoint.Port == sshd.Port);
        // At once again, while the first two ports may still rest.
        (await Open(sshd.Key, null, port)).Dispose();
        Assert.Equal(SshDoor.NoRoom, (await Assert.ThrowsAsync<RefusedException>(() => Open(other, known, 0))).Message);
        Assert.Contains("전과 다릅니다", (await Assert.ThrowsAsync<RefusedException>(() => Open(sshd.Key, HostKey(other), 0))).Message);
    }
}

public sealed class OldDoorsTests
{
    [Fact]
    public void Only_the_lines_of_old_invites_go()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Directory.CreateTempSubdirectory("parcel-doors-").FullName;
        var (real, file) = (Path.Combine(home, "real"), Path.Combine(home, "authorized_keys"));
        const string mine = "# 내 키\nssh-ed25519 AAAA me@home\n\nfrom=\"10.*\" ssh-rsa BBBB parcel-room:nothing\nssh-ed25519 CCCC parcel-room:0123456789abcdef0123456789abcdef\n";
        const string old = "restrict,command=\"'/home/it'\\\\''s \\\"here\\\"/parcel-room' pipe 0123456789abcdef0123456789abcdef\" ecdsa-sha2-nistp256 AAAA+/= parcel-room:0123456789abcdef0123456789abcdef\n";
        File.WriteAllText(real, old + mine + old);
        File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.CreateSymbolicLink(file, real);
        OldDoors.Close(file);
        Assert.Equal(mine, File.ReadAllText(file));
        Assert.NotNull(new FileInfo(file).LinkTarget);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(real));
        OldDoors.Close(file);
        OldDoors.Close(Path.Combine(home, "none"));
        Assert.Equal(mine, File.ReadAllText(file));
        Directory.Delete(home, true);
    }

    [Fact]
    public void Services_are_no_people()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = Path.GetTempFileName();
        File.WriteAllText(file, "root:x:0:0:root:/root:/bin/bash\nwww-data:x:4000033:33:www:/var/www:/usr/sbin/nologin\nkim:x:4001000:1000::/home/kim:/bin/sh\nbad line\n");
        Assert.Equal([true, false, true, true], new uint[] { 0, 4000033, 4001000, 4002000 }.Select(u => Spot.IsPerson(u, file)));
        File.Delete(file);
    }
}

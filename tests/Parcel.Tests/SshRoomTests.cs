using System.Diagnostics;
using Parcel.Core;
using Parcel.Core.Rooms;
using Parcel.Hosting;
using Tmds.Ssh;
using Xunit;

namespace Parcel.Tests;

/// <summary>Rooms as they are in the end: over a real sshd, with the program the app puts there.</summary>
public sealed class SshRoomTests : IAsyncDisposable
{
    public static bool Possible => SftpServer.HasOpenSsh;
    readonly SftpServer sshd = new(openSsh: true);
    readonly List<RoomKeeper> keepers = [];
    string Folder => Path.Combine(sshd.Home, "with space", "room");

    static Stream Program(string kind)
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Directory.Build.props"))) root = Path.GetDirectoryName(root)!;
        return File.OpenRead(Path.Combine(root, "vendor", $"parcel-room-{kind}.gz"));
    }

    RoomKeeper Keeper(string name)
    {
        var keeper = new RoomKeeper(new Settings(), () => { }, Path.Combine(sshd.Home, name), new RoomHost(Program, Folder));
        keepers.Add(keeper);
        return keeper;
    }

    static async Task Until(Func<bool> done, string what, int seconds = 30)
    {
        for (var watch = Stopwatch.StartNew(); !done(); await Task.Delay(20)) if (watch.Elapsed.TotalSeconds > seconds) Assert.Fail("Not in time: " + what);
    }

    Process[] Running() => [.. Process.GetProcessesByName("parcel-room").Where(p => p.MainModule?.FileName == Path.Combine(Folder, "parcel-room"))];

    [Fact(Skip = "Needs OpenSSH's server", SkipUnless = nameof(Possible))]
    public async Task One_press_makes_a_room_and_an_invite_opens_nothing_else()
    {
        var before = File.ReadAllText(sshd.Allowed).TrimEnd('\n');
        File.WriteAllText(sshd.Allowed, before); // Without an end of line, as people leave it.
        var server = sshd.Server();
        var (a, b) = (Keeper("가람"), Keeper("나리"));

        // A server that shows another key than the one known gets nothing.
        server.HostKeys = "ecdsa-sha2-nistp256 AAAA";
        Assert.Contains("서버의 열쇠가 전과 다릅니다", await a.OpenAsync(server, "가람"));
        server.HostKeys = string.Join(' ', File.ReadAllText(sshd.HostKeyFile + ".pub").Split(' ')[..2]);
        Assert.Null(await a.OpenAsync(server, "가람"));
        var invite = a.Room!.Invite;
        Assert.Equal($"{Environment.UserName}@127.0.0.1:{sshd.Port}", invite.Address);
        Assert.Null(await b.JoinAsync(invite.ToString(), "나리"));
        Assert.NotNull(b.Room);
        await Until(() => a.Room.Peers is [{ State: PeerState.Direct }] && b.Room.Peers is [{ State: PeerState.Direct }], "connected");
        Assert.StartsWith(before + "\n", File.ReadAllText(sshd.Allowed));

        // A big file to the other, and one for all.
        var file = Path.Combine(sshd.Home, "큰 파일.bin");
        File.WriteAllBytes(file, System.Security.Cryptography.RandomNumberGenerator.GetBytes(60_000_000));
        await a.Room.OfferAsync(a.Room.Peers, [file]);
        await Until(() => b.Room.Transfers.Length == 1, "offer");
        b.Room.Accept(b.Room.Transfers[0]);
        await Until(() => b.Room.Transfers[0].State == TransferState.Done, "sent");
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(sshd.Home, "나리", "큰 파일.bin")));
        await a.Room.LeaveAsync([file], TimeSpan.FromHours(1));
        await Until(() => a.Room.Transfers[0].State == TransferState.Done && b.Room.Shelf.Length == 1, "left in the room");
        b.Room.Fetch(b.Room.Shelf[0]);
        await Until(() => b.Room.Transfers[0].State == TransferState.Done, "fetched");
        Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(sshd.Home, "나리", "큰 파일 (2).bin")));

        // What the invite's key cannot do: run something, see files, reach other ports or sockets.
        var parts = invite.Secrets();
        using (var guest = new SshClient(new SshClientSettings { HostName = "127.0.0.1", Port = sshd.Port, UserName = invite.User, Credentials = [new MadeKey(parts.Login, "")], HostAuthentication = (_, _) => ValueTask.FromResult(true), UserKnownHostsFilePaths = [], GlobalKnownHostsFilePaths = [] }))
        {
            await guest.ConnectAsync();
            using (var process = await guest.ExecuteAsync($"touch '{sshd.Home}/broken'"))
                Assert.Contains("PARCEL-ROOM", string.Join("", await Task.WhenAll(ReadSomeAsync(process))));
            await Assert.ThrowsAnyAsync<Exception>(async () => { using var sftp = await guest.OpenSftpClientAsync(); await sftp.GetAttributesAsync("/etc/passwd"); }).WaitAsync(TimeSpan.FromSeconds(20));
            await Assert.ThrowsAnyAsync<SshException>(async () => { using var c = await guest.OpenTcpConnectionAsync("127.0.0.1", sshd.Port); await c.ReadExactlyAsync(new byte[1]); });
            await Assert.ThrowsAnyAsync<SshException>(async () => { using var c = await guest.OpenUnixConnectionAsync(Path.Combine(Folder, "socket")); await c.ReadExactlyAsync(new byte[1]); });
        }
        Assert.False(File.Exists(Path.Combine(sshd.Home, "broken")));

        // Somebody with another code stays outside.
        var c = Keeper("다온");
        Assert.Contains("그런 방이 없습니다", await c.JoinAsync(Invite.New(invite.User, invite.Host, invite.Port).ToString(), "다온"));

        // The server starts anew: the program comes back by itself, with the files.
        sshd.Stop();
        foreach (var p in Running()) { p.Kill(); p.WaitForExit(); }
        await Until(() => a.Room.State == RoomState.Lost && b.Room.State == RoomState.Lost, "missed");
        sshd.Again();
        a.Room.TryNow(); b.Room.TryNow();
        await Until(() => a.Room is { State: RoomState.In, Shelf.Length: 1 } && b.Room.State == RoomState.In, "back");
        Assert.Null(await c.JoinAsync(invite.ToString(), "다온"));
        await Until(() => c.Room!.Peers.Length == 2 && c.Room.Peers.All(p => p.State == PeerState.Direct), "the third one");

        // A second room on the same server needs no new program, and the first goes on. Another program replaces the old one.
        var started = Running().Min(p => p.StartTime);
        var d = Keeper("라라");
        Assert.Null(await d.OpenAsync(server, "라라"));
        Assert.Equal(started, Running().Min(p => p.StartTime));
        Assert.Equal(2, new Doors(sshd.Allowed, "").Rooms().Count);
        var other = new RoomHost(kind => Changed(Program(kind)), Folder);
        await other.OpenAsync(server, Invite.New(server.User, server.Host, server.Port));
        await Until(() => !Running().Any(p => p.StartTime == started), "the old one ends");
        a.Room.TryNow();
        await Until(() => a.Room.State == RoomState.In && Running().Length > 0, "on the new one");
    }

    /// <summary>The same program with a byte more at its end, which does not hurt it.</summary>
    static Stream Changed(Stream packed)
    {
        var all = new MemoryStream();
        using (var plain = new System.IO.Compression.GZipStream(packed, System.IO.Compression.CompressionMode.Decompress))
        using (var again = new System.IO.Compression.GZipStream(all, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true)) { plain.CopyTo(again); again.WriteByte(0); }
        all.Position = 0;
        return all;
    }

    static async Task<string> ReadSomeAsync(RemoteProcess process)
    {
        var buffer = new byte[256];
        var (_, n) = await process.ReadAsync(buffer, null);
        return System.Text.Encoding.UTF8.GetString(buffer, 0, n);
    }

    [Fact(Skip = "Needs OpenSSH's server", SkipUnless = nameof(Possible))]
    public async Task Every_kind_of_key_that_drives_take_opens_rooms_too()
    {
        string[][] kinds = [["ed25519", "", ""], ["ed25519", "암호 word", ""], ["rsa", "", "PEM"], ["ecdsa", "secret", "PEM"], ["rsa", "secret", "PKCS8"]];
        var server = sshd.Server();
        server.HostKeys = string.Join(' ', File.ReadAllText(sshd.HostKeyFile + ".pub").Split(' ')[..2]);
        foreach (var (kind, i) in kinds.Select((k, i) => (k, i)))
        {
            var file = Path.Combine(sshd.Home, "key" + i);
            List<string> arguments = ["-q", "-t", kind[0], "-N", kind[1], "-f", file];
            if (kind[2].Length > 0) arguments.AddRange(["-m", kind[2]]);
            using (var make = Process.Start("ssh-keygen", arguments)) { await make.WaitForExitAsync(); Assert.Equal(0, make.ExitCode); }
            File.AppendAllText(sshd.Allowed, File.ReadAllText(file + ".pub"));
            (server.KeyFile, server.Passphrase) = (file, kind[1].Length > 0 ? Secret.Protect(kind[1]) : null);
            await new RoomHost(Program, Folder).OpenAsync(server, Invite.New(server.User, server.Host, server.Port));
            if (kind[1].Length == 0) continue;
            server.Passphrase = Secret.Protect("wrong");
            await Assert.ThrowsAsync<InvalidOperationException>(() => new RoomHost(Program, Folder).OpenAsync(server, Invite.New(server.User, server.Host, server.Port)));
        }
        Assert.Equal(kinds.Length, new Doors(sshd.Allowed, "").Rooms().Count);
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
    public async Task An_invites_key_comes_in_from_a_chosen_port()
    {
        using var sshd = new SftpServer(openSsh: false);
        var (invite, other) = (Invite.New("kim", "127.0.0.1", sshd.Port), Invite.New("kim", "127.0.0.1", sshd.Port));
        File.AppendAllText(sshd.Allowed, "\n" + invite.Secrets().LoginLine() + "\n");
        sshd.Stop();
        sshd.Again();
        var known = string.Join(' ', File.ReadAllText(sshd.HostKeyFile + ".pub").Split(' ')[..2]);
        Task<SshLink> Open(Invite by, string? hostKeys, int port) => SshLink.OpenAsync(by.Host, by.Port, by.User, new MadeKey(by.Secrets().Login, ""), hostKeys, port, CancellationToken.None);
        using var listener = Sock.Listen();
        var port = ((System.Net.IPEndPoint)listener.LocalEndPoint!).Port;
        using (await Open(invite, known, port))
            Assert.Contains(System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections(), c => c.LocalEndPoint.Port == port && c.RemoteEndPoint.Port == sshd.Port);
        // At once again, while the first two ports may still rest.
        (await Open(invite, null, port)).Dispose();
        Assert.Equal(SshDoor.NoRoom, (await Assert.ThrowsAsync<RefusedException>(() => Open(other, known, 0))).Message);
        Assert.Contains("전과 다릅니다", (await Assert.ThrowsAsync<RefusedException>(() => Open(invite, other.Secrets().LoginLine(), 0))).Message);
    }
}

public sealed class DoorsTests
{
    [Fact]
    public void Only_own_lines_come_and_go()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Directory.CreateTempSubdirectory("parcel-doors-").FullName;
        var (real, file) = (Path.Combine(home, "real"), Path.Combine(home, "authorized_keys"));
        const string mine = "# 내 키\nssh-ed25519 AAAA me@home\n\nfrom=\"10.*\" ssh-rsa BBBB parcel-room:nothing";
        File.WriteAllText(real, mine);
        File.SetUnixFileMode(real, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.CreateSymbolicLink(file, real);
        var doors = new Doors(file, "/home/it's \"here\"/parcel-room");
        var (one, two) = (Invite.New("a", "b", 22).Secrets(), Invite.New("a", "b", 22).Secrets());
        doors.Add(one.Room, one.LoginLine());
        doors.Add(two.Room, two.LoginLine());
        doors.Add(two.Room, two.LoginLine());
        Assert.Equal([one.Room, two.Room], doors.Rooms());
        Assert.Contains($"\nrestrict,command=\"'/home/it'\\\\''s \\\"here\\\"/parcel-room' pipe {one.Room}\" ecdsa-sha2-nistp256 ", File.ReadAllText(file));
        doors.Remove(one.Room);
        Assert.Equal([two.Room], doors.Rooms());
        doors.Remove(two.Room);
        Assert.Equal(mine + "\n", File.ReadAllText(file));
        Assert.NotNull(new FileInfo(file).LinkTarget);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(real));
        foreach (var bad in new[] { "x", "ecdsa-sha2-nistp256 AAAA\nssh-rsa BBBB" }) Assert.Throws<ArgumentException>(() => doors.Add(one.Room, bad));
        Assert.Throws<ArgumentException>(() => doors.Add("../x", one.LoginLine()));
        Directory.Delete(home, true);
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Parcel.Core;
using Xunit;

namespace Parcel.Tests;

/// <summary>Ports of a real OpenSSH server as localhost. On Windows tests/ports.ps1 does the same with the finished app.</summary>
public sealed class ForwardTests : DriveTests
{
    public static bool Possible => SftpServer.HasOpenSsh;

    /// <summary>A program on the server: says back what it hears, and "bye" when the other side is done.</summary>
    sealed class Echo : IDisposable
    {
        readonly TcpListener door;
        public int Port => ((IPEndPoint)door.LocalEndpoint).Port;
        public Echo(IPAddress? at = null) { door = new TcpListener(at ?? IPAddress.Loopback, 0); door.Start(); _ = RunAsync(); }
        async Task RunAsync()
        {
            try { while (true) _ = TalkAsync(await door.AcceptTcpClientAsync()); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }
        static async Task TalkAsync(TcpClient guest)
        {
            using var _ = guest;
            try { await guest.GetStream().CopyToAsync(guest.GetStream()); await guest.GetStream().WriteAsync("bye"u8.ToArray()); } catch (IOException) { }
        }
        public void Dispose() => door.Dispose();
    }

    static int Free() { using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); return ((IPEndPoint)probe.LocalEndpoint).Port; }

    async Task<(Server Server, ForwardMount Mount)> OnAsync(SftpServer sshd, int remote, int? local = null)
    {
        var server = sshd.Server();
        Assert.Null((await drives.Check.ListAsync(server)).Trouble);
        await drives.PutAsync(server);
        var forward = new Forward { Remote = remote, Local = local ?? Free() };
        await drives.PutAsync(server, forward);
        await Is(drives[forward], s => s.State is ForwardState.Ready or ForwardState.Failed);
        return (server, drives[forward]);
    }

    static async Task Is(ForwardMount mount, Func<ForwardStatus, bool> right, int seconds = 15)
    {
        for (var watch = Stopwatch.StartNew(); !right(mount.Status); await Task.Delay(20)) if (watch.Elapsed.TotalSeconds > seconds) Assert.Fail("Still " + mount.Status);
    }

    static async Task<byte[]> SayAsync(int port, byte[] what, IPAddress? at = null)
    {
        using var client = new TcpClient((at ?? IPAddress.Loopback).AddressFamily);
        await client.ConnectAsync(at ?? IPAddress.Loopback, port);
        var all = new MemoryStream();
        // Taken once: a connection that was reset meanwhile gives no second one.
        var stream = client.GetStream();
        var reading = stream.CopyToAsync(all);
        await stream.WriteAsync(what);
        client.Client.Shutdown(SocketShutdown.Send);
        await reading.WaitAsync(TimeSpan.FromSeconds(30));
        return all.ToArray();
    }

    /// <summary>Connections to the SSH server from this process.</summary>
    static int Links(SftpServer sshd) => System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
        .Count(c => c.RemoteEndPoint.Port == sshd.Port && c.State == System.Net.NetworkInformation.TcpState.Established);

    [Fact(Skip = "Needs OpenSSH's server", SkipUnless = nameof(Possible))]
    public async Task A_port_of_the_server_answers_as_localhost_and_the_connection_rests()
    {
        var sshd = Serve(openSsh: true);
        using var echo = new Echo();
        var (server, mount) = await OnAsync(sshd, echo.Port);
        Assert.Equal(0, Links(sshd)); // Nobody asked yet.
        Assert.Equal("hallo" + "bye", System.Text.Encoding.ASCII.GetString(await SayAsync(mount.Forward.Local, "hallo"u8.ToArray())));
        Assert.Equal(1, Links(sshd));
        if (Socket.OSSupportsIPv6) Assert.Equal(3, (await SayAsync(mount.Forward.Local, [], IPAddress.IPv6Loopback)).Length);

        // Much at once, over the one connection, and all of it right.
        var big = Enumerable.Range(0, 6).Select(_ => RandomNumberGenerator.GetBytes(8_000_000)).ToArray();
        var back = await Task.WhenAll(big.Select(b => SayAsync(mount.Forward.Local, b)));
        for (var i = 0; i < big.Length; i++) Assert.True(back[i].AsSpan(0, big[i].Length).SequenceEqual(big[i]) && back[i].Length == big[i].Length + 3);
        Assert.Equal(1, Links(sshd));
        await Is(mount, s => s == new ForwardStatus(ForwardState.Ready));

        if (Socket.OSSupportsIPv6)
        {
            using var newer = new Echo(IPAddress.IPv6Loopback);
            var six = new Forward { Remote = newer.Port, Local = Free() };
            await drives.PutAsync(server, six);
            await Is(drives[six], s => s.State == ForwardState.Ready);
            Assert.Equal(3, (await SayAsync(six.Local, [])).Length);
            await drives.RemoveAsync(server, six);
        }

        // A program that answers and hangs up before it was asked: all it said arrives, also where nobody listens to it any more.
        var hasty = new TcpListener(IPAddress.Loopback, 0);
        hasty.Start();
        _ = Task.Run(async () => { while (true) { using var guest = await hasty.AcceptTcpClientAsync(); await guest.GetStream().WriteAsync(big[0]); } });
        var second = new Forward { Remote = ((IPEndPoint)hasty.LocalEndpoint).Port, Local = Free() };
        await drives.PutAsync(server, second);
        await Is(drives[second], s => s.State == ForwardState.Ready);
        for (var i = 0; i < 5; i++) Assert.Equal(big[0], await SayAsync(second.Local, []));
        await drives.RemoveAsync(server, second);

        // One that is open is in use, however quiet. Afterwards it ends, and the next one brings it back.
        using (var quiet = new TcpClient("127.0.0.1", mount.Forward.Local))
        {
            await quiet.GetStream().WriteAsync("x"u8.ToArray());
            await Is(mount, s => s.State == ForwardState.Active);
            await Task.Delay(TimeSpan.FromSeconds(SftpServer.Idle + 2));
            Assert.Equal(1, Links(sshd));
            Assert.Equal('x', quiet.GetStream().ReadByte());
        }
        for (var watch = Stopwatch.StartNew(); Links(sshd) > 0; await Task.Delay(100)) Assert.True(watch.Elapsed.TotalSeconds < SftpServer.Idle * 3, "The connection stays open.");
        Assert.Equal(3, (await SayAsync(mount.Forward.Local, [])).Length);

        // Unused for longer, it is turned off. A connection that is open is use.
        drives.Settings.IdleSeconds = 4;
        using (var quiet = new TcpClient("127.0.0.1", mount.Forward.Local))
        {
            await Task.Delay(6000);
            Assert.True(mount.Forward.On);
        }
        await Is(mount, s => s.State == ForwardState.Off, 8);
        Assert.False(SettingsFile.Load(places.Settings).Servers.Single().Forwards.Single().On);
        Assert.False(ForwardMount.Taken(mount.Forward.Local));
        drives.Settings.IdleSeconds = 1800;
        await drives.SwitchAsync(mount.Forward, true);
        await Is(mount, s => s.State == ForwardState.Ready);

        // The server starts again: what was open is gone, and the next try works.
        sshd.Stop();
        sshd.Again();
        Assert.Equal(3, (await SayAsync(mount.Forward.Local, [])).Length);

        // Kept over a start, off is off, and gone is gone.
        Assert.Equal(mount.Forward.Local, SettingsFile.Load(places.Settings).Servers.Single().Forwards.Single().Local);
        await drives.SwitchAsync(mount.Forward, false);
        Assert.False(ForwardMount.Taken(mount.Forward.Local));
        await drives.SwitchAsync(mount.Forward, true);
        await Is(mount, s => s.State == ForwardState.Ready);
        Assert.True(await drives.RemoveAsync(server));
        Assert.False(ForwardMount.Taken(mount.Forward.Local));
        Assert.Equal(0, Links(sshd));
    }

    [Fact(Skip = "Needs OpenSSH's server", SkipUnless = nameof(Possible))]
    public async Task What_is_wrong_with_a_port_is_told()
    {
        var sshd = Serve(openSsh: true);
        var nobody = Free();
        var (server, mount) = await OnAsync(sshd, nobody);
        await Fails(mount);
        await Is(mount, s => s.State == ForwardState.Ready && s.Trouble?.Text.StartsWith($"서버의 {nobody}번 포트에서") == true);

        // Another program has the port on this PC, until it ends.
        var other = new TcpListener(IPAddress.Any, 0);
        other.Start();
        using var echo = new Echo();
        var taken = new Forward { Remote = echo.Port, Local = ((IPEndPoint)other.LocalEndpoint).Port };
        await drives.PutAsync(server, taken);
        await Is(drives[taken], s => s is { State: ForwardState.Failed, Trouble.Kind: TroubleKind.Port });
        other.Dispose();
        drives.TryNow();
        await Is(drives[taken], s => s is { State: ForwardState.Ready, Trouble: null });
        Assert.Equal(3, (await SayAsync(taken.Local, [])).Length);

        // A server that is another one than before gets no connection.
        var changed = sshd.Server();
        (changed.Id, changed.HostKeys) = (server.Id, "ecdsa-sha2-nistp256 AAAA");
        await drives.PutAsync(changed);
        await Is(drives[taken], s => s.State == ForwardState.Ready);
        await Fails(drives[taken]);
        await Is(drives[taken], s => s.Trouble?.Text.StartsWith("서버의 열쇠가 전과 다릅니다") == true);

        sshd.Stop();
        await Fails(drives[taken]);
        sshd.Again();

        static async Task Fails(ForwardMount mount)
        {
            try { Assert.Empty(await SayAsync(mount.Forward.Local, "x"u8.ToArray())); } catch (Exception e) when (e is IOException or SocketException) { }
        }
    }

    [Fact(Skip = "Needs OpenSSH's server", SkipUnless = nameof(Possible))]
    public async Task Ports_that_can_be_had_are_found()
    {
        var sshd = Serve(openSsh: true);
        var server = sshd.Server();
        Assert.Null((await drives.Check.ListAsync(server)).Trouble);
        using var echo = new Echo();
        using var closed = new Echo();
        // The key lets through to one only. So nothing else that runs on this PC is touched either.
        var line = File.ReadAllText(sshd.Allowed);
        File.WriteAllText(sshd.Allowed, $"permitopen=\"127.0.0.1:{echo.Port}\" {line}");
        var list = await OpenPorts.FindAsync(server);
        Assert.Null(list.Trouble);
        Assert.Equal(echo.Port, Assert.Single(list.Ports).Port);
        Assert.Contains(closed.Port, list.Forbidden);
        Assert.Contains(sshd.Port, list.Forbidden);
        Assert.Equal(0, Links(sshd));

        File.WriteAllText(sshd.Allowed, "restrict " + line);
        list = await OpenPorts.FindAsync(server);
        Assert.Empty(list.Ports);
        Assert.Contains(echo.Port, list.Forbidden);

        File.WriteAllText(sshd.Allowed, "command=\"echo no\" " + line);
        Assert.Contains("허용하지 않습니다", (await OpenPorts.FindAsync(server)).Trouble?.Text);
    }

    [Fact]
    public void Ports_are_read_as_the_kernel_writes_them()
    {
        var (ports, names) = OpenPorts.Read([
            "  sl  local_address rem_address   st tx_queue rx_queue",
            "   0: 0100007F:1F90 00000000:0000 0A 00000000:00000000", "   1: 00000000:0016 00000000:0000 0A 00000000:00000000",
            "   2: 010011AC:1E5A 00000000:0000 0A 00000000:00000000", // only at another address
            "   3: 0100007F:1F91 0100007F:0016 01 00000000:00000000", // a connection
            "  10: 00000000000000000000000001000000:0277 00000000000000000000000000000000:0000 0A 0", "  11: 00000000000000000000000000000000:0050 00000000000000000000000000000000:0000 0A 0",
            "LISTEN 0      4096       127.0.0.1:8080       0.0.0.0:*    users:((\"node\",pid=12,fd=3),(\"node\",pid=13,fd=3))",
            "LISTEN 0      4096            [::]:80            [::]:*   "]);
        Assert.Equal([22, 80, 631, 8080], ports);
        Assert.Equal([new(8080, "node")], names);
    }

    [Fact(Skip = "Needs OpenSSH's server", SkipUnless = nameof(Possible))]
    public async Task A_server_that_forbids_ports_is_told()
    {
        var sshd = Serve(openSsh: true);
        File.WriteAllText(sshd.Allowed, "restrict " + File.ReadAllText(sshd.Allowed));
        using var echo = new Echo();
        var (_, mount) = await OnAsync(sshd, echo.Port);
        try { await SayAsync(mount.Forward.Local, []); } catch (IOException) { }
        await Is(mount, s => s.Trouble is { Text: var t } && t.Contains("AllowTcpForwarding"));
    }
}

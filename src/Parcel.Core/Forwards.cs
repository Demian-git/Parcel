using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Parcel.Core.Rooms;

namespace Parcel.Core;

/// <summary>A port of the server that answers on this PC as localhost.</summary>
public sealed class Forward
{
    public string Id { get; set; } = Server.NewId();
    public string Name { get; set; } = "";
    /// <summary>The port on the server, as programs there reach it at localhost.</summary>
    public int Remote { get; set; }
    /// <summary>The port on this PC.</summary>
    public int Local { get; set; }
    public bool On { get; set; } = true;
}

public enum ForwardState { Off, Starting, Ready, Active, Failed }

/// <param name="Trouble">With Ready: why the last try did not reach the server's port.</param>
public sealed record ForwardStatus(ForwardState State, Trouble? Trouble = null);

/// <summary>
/// The one SSH connection all ports of a server share. It is made when a program on this PC wants something,
/// and ends when nobody has used it for a while.
/// </summary>
sealed class SharedLink(Server server, Settings settings) : IDisposable
{
    readonly Lock gate = new();
    readonly SemaphoreSlim dialling = new(1);
    SshLink? link;
    int used;
    Timer? rest;
    bool over;

    public bool Connected { get { lock (gate) return link is { Alive: true }; } }

    public async Task<SshLink.Wrapped> OpenAsync(int port, CancellationToken ct)
    {
        for (var again = false; ; again = true)
        {
            var (now, fresh) = await TakeAsync(ct);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                try { return new Used(await now.OpenPortAsync(port, limit.Token), this, now); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The server does not answer."); }
            }
            catch (Exception e)
            {
                Give(now);
                // One that ended unnoticed, as while the PC slept, gets a second try over a new one.
                if (again || fresh || e is not IOException || now.Alive && e is PortException) throw;
                Drop(now);
            }
        }
    }

    async Task<(SshLink Link, bool Fresh)> TakeAsync(CancellationToken ct)
    {
        await dialling.WaitAsync(ct);
        try
        {
            lock (gate)
                if (link is { Alive: true } ready) { Count(1); return (ready, false); }
            if (KeyFiles.Problem(server.KeyFile) is { } problem) throw new RefusedException(problem.Text);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var made = await SshLink.OpenAsync(server.Host, server.Port, server.User, RoomHost.Load(server.KeyFile, Secret.Reveal(server.Passphrase)), server.HostKeys, 0, limit.Token, keep: true);
            lock (gate)
            {
                if (over) { made.Dispose(); throw new OperationCanceledException(); }
                link?.Dispose();
                (link, used) = (made, 0);
                Count(1);
                return (made, true);
            }
        }
        finally { dialling.Release(); }
    }

    void Count(int more)
    {
        used += more;
        rest?.Dispose();
        rest = null;
        if (used == 0 && link is { } idle) rest = new Timer(_ => { lock (gate) { if (used > 0) return; } Drop(idle); }, null, TimeSpan.FromSeconds(settings.Rest), Timeout.InfiniteTimeSpan);
    }

    void Give(SshLink from) { lock (gate) if (from == link) Count(-1); }

    void Drop(SshLink which)
    {
        lock (gate) if (which == link) (link, used) = (null, 0);
        which.Dispose();
    }

    /// <summary>The network changed. A connection nobody uses is not worth finding out whether it still works.</summary>
    public void Refresh()
    {
        SshLink? idle;
        lock (gate) idle = used == 0 ? link : null;
        if (idle is not null) Drop(idle);
    }

    /// <summary>Hangs up, whoever is on it.</summary>
    public void Reset()
    {
        SshLink? now;
        lock (gate) now = link;
        if (now is not null) Drop(now);
    }

    public void Dispose()
    {
        SshLink? last;
        lock (gate) { over = true; rest?.Dispose(); (last, link) = (link, null); }
        last?.Dispose();
    }

    /// <summary>Tells when a program is done with the connection.</summary>
    sealed class Used(SshLink.PortStream inner, SharedLink owner, SshLink from) : SshLink.Wrapped(inner)
    {
        int done;
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Interlocked.Exchange(ref done, 1) == 0) owner.Give(from);
        }
    }
}

/// <summary>One port: listens at localhost while it is on, and carries what comes in to the server.</summary>
public sealed class ForwardMount : IAsyncDisposable
{
    readonly SharedLink link;
    readonly Settings settings;
    readonly Lock gate = new();
    CancellationTokenSource? stop;
    Task loop = Task.CompletedTask;
    TaskCompletionSource again = new();
    int open;
    /// <summary>When the last program was done with it.</summary>
    long used;
    volatile ForwardStatus status = new(ForwardState.Off);

    internal ForwardMount(SharedLink link, Forward forward, Settings settings) => (this.link, Forward, this.settings) = (link, forward, settings);

    public Forward Forward { get; }
    public ForwardStatus Status => status;
    public event Action? Changed;
    /// <summary>Nobody used it for as long as it may stay on then.</summary>
    public event Action? Unused;

    public void Start()
    {
        lock (gate)
        {
            if (stop is not null) return;
            stop = new CancellationTokenSource();
            var (ct, before) = (stop.Token, loop);
            loop = Task.Run(async () => { await before; await KeepAsync(ct); }, CancellationToken.None);
        }
    }

    public void TryNow() => again.TrySetResult();

    public async Task StopAsync()
    {
        CancellationTokenSource? source;
        lock (gate) (source, stop) = (stop, null);
        if (source is null) return;
        await source.CancelAsync();
        await loop;
        source.Dispose();
        Set(new ForwardStatus(ForwardState.Off));
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    async Task KeepAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Set(new ForwardStatus(ForwardState.Starting));
            List<TcpListener> doors = [];
            try
            {
                // The port of a Parcel that ended just now takes a moment to go.
                Trouble? trouble = null;
                for (var i = 0; i < 30 && (trouble = Listen(Forward.Local, doors)) is not null; i++) await Task.Delay(100, ct);
                if (trouble is null)
                {
                    Set(new ForwardStatus(ForwardState.Ready));
                    lock (gate) used = Environment.TickCount64;
                    await Task.WhenAll(doors.Select(d => AcceptAsync(d, ct)).Append(WatchAsync(ct)));
                }
                else
                {
                    Set(new ForwardStatus(ForwardState.Failed, trouble));
                    await again.Task.WaitAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
            finally { foreach (var door in doors) door.Dispose(); }
        }
    }

    /// <summary>Only for programs on this PC: others on the network do not reach it. Both kinds of localhost, as Windows tries IPv6 first.</summary>
    static Trouble? Listen(int port, List<TcpListener> doors)
    {
        if (Taken(port)) return InUse(port);
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            var door = new TcpListener(address, port);
            try
            {
                if (OperatingSystem.IsWindows()) door.ExclusiveAddressUse = true;
                door.Start();
                doors.Add(door);
            }
            catch (SocketException e)
            {
                door.Dispose();
                // A PC without IPv6 has only the first.
                if (address.AddressFamily == AddressFamily.InterNetworkV6 && e.SocketErrorCode is SocketError.AddressNotAvailable or SocketError.AddressFamilyNotSupported) continue;
                foreach (var other in doors) other.Dispose();
                doors.Clear();
                return e.SocketErrorCode == SocketError.AccessDenied
                    ? new Trouble(TroubleKind.Port, $"이 PC의 {port}번 포트는 Windows가 막아 두었습니다. 다른 번호를 고르세요.") : InUse(port);
            }
        }
        return null;
    }

    static Trouble InUse(int port) => new(TroubleKind.Port, $"이 PC의 {port}번 포트는 다른 프로그램이 쓰고 있습니다. 다른 번호를 고르세요.");

    /// <summary>Whether a program on this PC answers there already. Windows would let two share it.</summary>
    public static bool Taken(int port) => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
        .Any(l => l.Port == port && (IPAddress.IsLoopback(l.Address) || l.Address.Equals(IPAddress.Any) || l.Address.Equals(IPAddress.IPv6Any)));

    async Task WatchAsync(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.Rest / 6.0, 0.5, 10)), ct);
            lock (gate) if (open > 0 || settings.IdleSeconds is var limit && (limit == 0 || Environment.TickCount64 - used < limit * 1000L)) continue;
            _ = Task.Run(() => Unused?.Invoke(), CancellationToken.None);
            return;
        }
    }

    async Task AcceptAsync(TcpListener door, CancellationToken ct)
    {
        while (true)
        {
            Socket caller;
            try { caller = await door.AcceptSocketAsync(ct); }
            catch (SocketException) { await Task.Delay(100, ct); continue; }
            _ = Task.Run(() => CarryAsync(caller, ct), CancellationToken.None);
        }
    }

    async Task CarryAsync(Socket caller, CancellationToken ct)
    {
        using var _ = caller;
        Trouble? trouble = null;
        Count(1);
        try
        {
            caller.NoDelay = true;
            await using var far = await link.OpenAsync(Forward.Remote, ct);
            ct.ThrowIfCancellationRequested();
            Set(new ForwardStatus(ForwardState.Active));
            await using var near = new NetworkStream(caller);
            using var broken = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Task.WhenAll(UpAsync(near, far, broken), DownAsync(far, near, caller, broken));
        }
        catch (RefusedException e) { trouble = new Trouble(TroubleKind.KeyRefused, e.Message == SshDoor.NoRoom ? "서버가 이 키를 받아 주지 않았습니다. 서버 설정에서 사용자 이름과 비밀키를 확인하세요." : e.Message); }
        catch (InvalidOperationException e) { trouble = new Trouble(TroubleKind.KeyFile, e.Message); }
        catch (PortException e)
        {
            trouble = new Trouble(TroubleKind.Port, e.Forbidden
                ? "서버가 SSH 포트 전달을 막아 두었습니다. 서버의 sshd_config에서 AllowTcpForwarding을 확인하세요."
                : $"서버의 {Forward.Remote}번 포트에서 대답하는 프로그램이 없습니다.", e.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
        {
            // Not worth telling when it worked until then: programs hang up as they like.
            if (status.State != ForwardState.Active || !link.Connected) trouble = new Trouble(TroubleKind.Unreachable, "서버에 연결하지 못했습니다.", e.Message);
        }
        // Without a goodbye, so that the program sees a failure and not an empty answer.
        if (trouble is not null) caller.LingerState = new LingerOption(true, 0);
        Count(-1, trouble);
    }

    // Either side may say that it is done and still listen.

    static async Task UpAsync(Stream near, SshLink.Wrapped far, CancellationTokenSource broken)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            int n;
            try { n = await near.ReadAsync(buffer, broken.Token); }
            catch (Exception e) when (Broke(e)) { await broken.CancelAsync(); return; }
            // The server may have hung up already. What it said before that still has to come down.
            try { if (n > 0) await far.WriteAsync(buffer.AsMemory(0, n), broken.Token); else { far.WriteEof(); return; } }
            catch (Exception e) when (Broke(e)) { return; }
        }
    }

    static async Task DownAsync(Stream far, Stream near, Socket caller, CancellationTokenSource broken)
    {
        try
        {
            var buffer = new byte[64 * 1024];
            while (await far.ReadAsync(buffer, broken.Token) is > 0 and var n) await near.WriteAsync(buffer.AsMemory(0, n), broken.Token);
            caller.Shutdown(SocketShutdown.Send);
        }
        catch (Exception e) when (Broke(e)) { await broken.CancelAsync(); }
    }

    static bool Broke(Exception e) => e is IOException or SocketException or ObjectDisposedException or OperationCanceledException;

    void Count(int more, Trouble? trouble = null)
    {
        int now;
        lock (gate) (now, used) = (open += more, Environment.TickCount64);
        if (more < 0 && status.State is ForwardState.Ready or ForwardState.Active && (now == 0 || trouble is not null))
            Set(new ForwardStatus(now == 0 ? ForwardState.Ready : ForwardState.Active, trouble ?? status.Trouble));
    }

    void Set(ForwardStatus now)
    {
        if (status == now) return;
        status = now;
        Changed?.Invoke();
    }
}

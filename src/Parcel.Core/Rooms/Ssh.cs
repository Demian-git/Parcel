using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Tmds.Ssh;

namespace Parcel.Core.Rooms;

/// <summary>How a member reaches the room's server. Each call is a connection of its own.</summary>
public interface IDoor
{
    /// <param name="port">Dial from this port of the PC, zero for any.</param>
    Task<Stream> OpenAsync(int port, CancellationToken ct);
}

/// <summary>
/// Through the server's SSH, as the user and with the user's own key, like a drive. It starts parcel-room there, which leads to the room.
/// </summary>
public sealed class SshDoor(Server server, string folder = RoomHost.Folder, string place = RoomHost.Place) : IDoor
{
    /// <summary>The program's first words. What a shell says before them is skipped.</summary>
    public const string Hello = "\nPARCEL-ROOM\n";
    public const string NoRoom = "서버가 이 키를 받아 주지 않았습니다.";

    public async Task<Stream> OpenAsync(int port, CancellationToken ct)
    {
        using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
        quick.CancelAfter(TimeSpan.FromSeconds(15));
        if (KeyFiles.Problem(server.KeyFile) is { } problem) throw new RefusedException(problem.Text);
        Credential key;
        try { key = RoomHost.Load(server.KeyFile, Secret.Reveal(server.Passphrase)); } catch (InvalidOperationException e) { throw new RefusedException(e.Message); }
        // Once more when the program is just being replaced.
        try { return await GoAsync(key, port, quick.Token); }
        catch (InvalidDataException) { await Task.Delay(500, quick.Token); return await GoAsync(key, port, quick.Token); }
    }

    async Task<Stream> GoAsync(Credential key, int port, CancellationToken ct)
    {
        var link = await SshLink.OpenAsync(server.Host, server.Port, server.User, key, server.HostKeys, port, ct);
        try
        {
            var stream = await link.RunAsync(RoomHost.Shell(folder, $"exec \"$D/parcel-room\" pipe {place}"), ct);
            await SkipAsync(stream, ct);
            return stream;
        }
        catch { link.Dispose(); throw; }
    }

    static async Task SkipAsync(Stream stream, CancellationToken ct)
    {
        var (sign, one) = (Encoding.ASCII.GetBytes(Hello), new byte[1]);
        for (int read = 0, match = 0; match < sign.Length; read++)
        {
            if (read > 64 * 1024 || await stream.ReadAsync(one, ct) == 0) throw new InvalidDataException("No room server answered.");
            match = one[0] == sign[match] ? match + 1 : one[0] == sign[0] ? 1 : 0;
        }
    }
}

/// <summary>A key that is not in a file the library can read.</summary>
sealed class MadeKey(Func<AsymmetricAlgorithm> make, string name) : PrivateKeyCredential(_ => ValueTask.FromResult(make() switch { ECDsa ec => new Key(ec), var other => new Key((RSA)other) }), name);

/// <summary>The server answered, and did not open the port asked for.</summary>
sealed class PortException(string message, bool forbidden) : IOException(message) { public bool Forbidden => forbidden; }

/// <summary>An SSH connection over a socket of ours, so that its port on this PC can be chosen.</summary>
sealed class SshLink : IDisposable
{
    readonly Socket socket;
    readonly SshClient client;

    SshLink(Socket socket, SshClient client) => (this.socket, this.client) = (socket, client);

    /// <param name="keep">It may lie unused for long: ask now and then whether the server is still there.</param>
    /// <param name="hostKeys">What the server has to show, as Parcel keeps it. Null: anything.</param>
    public static async Task<SshLink> OpenAsync(string host, int hostPort, string user, Credential key, string? hostKeys, int port, CancellationToken ct, bool keep = false)
    {
        var socket = await DialAsync(host, hostPort, port, ct);
        // The library dials by itself. It is given this PC's own address, and its bytes go on through our socket.
        using var inside = new TcpListener(IPAddress.Loopback, 0);
        inside.Start(1);
        var wrong = false;
        var settings = new SshClientSettings
        {
            HostName = "127.0.0.1", Port = ((IPEndPoint)inside.LocalEndpoint).Port, UserName = user, Credentials = [key], ConnectTimeout = TimeSpan.FromSeconds(15),
            UserKnownHostsFilePaths = [], GlobalKnownHostsFilePaths = [], UpdateKnownHostsFileAfterAuthentication = false, NonInteractive = true, AutoReconnect = false,
            KeepAliveInterval = keep ? TimeSpan.FromSeconds(15) : TimeSpan.Zero, KeepAliveCountMax = 3,
            HostAuthentication = (context, _) =>
            {
                var shown = context.ConnectionInfo.ServerKey.Key.ToString().Split(' ');
                wrong = hostKeys is not null && !hostKeys.Split(',').Any(k => k.Trim().Split(' ') is [_, var known, ..] && shown is [_, var key, ..] && known == key);
                return ValueTask.FromResult(!wrong);
            },
        };
        if (hostKeys is not null)
        {
            // A server has keys of several kinds. It shall show one of those that are known.
            var kinds = hostKeys.Split(',').Select(k => k.Trim().Split(' ')[0]).SelectMany(k => k == "ssh-rsa" ? new[] { "rsa-sha2-512", "rsa-sha2-256" } : [k]).ToHashSet();
            foreach (var kind in settings.ServerHostKeyAlgorithms.Where(k => !kinds.Contains(k)).ToList()) settings.ServerHostKeyAlgorithms.Remove(kind);
        }
        var client = new SshClient(settings);
        try
        {
            var connecting = client.ConnectAsync(ct);
            var local = await inside.AcceptSocketAsync(ct);
            local.NoDelay = true;
            _ = CarryAsync(local, socket);
            _ = CarryAsync(socket, local);
            await connecting;
            return new SshLink(socket, client);
        }
        catch (Exception e)
        {
            client.Dispose();
            socket.Dispose();
            if (wrong) throw new RefusedException("서버의 열쇠가 전과 다릅니다. 서버를 다시 설치한 것이 아니라면 연결하지 마세요.");
            if (e is SshConnectFailedException { Reason: ConnectFailedReason.AuthenticationFailed }) throw new RefusedException(SshDoor.NoRoom);
            if (e is SshException) throw new IOException(e.Message, e);
            throw;
        }
    }

    static async Task CarryAsync(Socket from, Socket to)
    {
        var buffer = new byte[128 * 1024];
        try { while (await from.ReceiveAsync(buffer) is > 0 and var n) for (var sent = 0; sent < n;) sent += await to.SendAsync(buffer.AsMemory(sent, n - sent)); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        from.Dispose();
        to.Dispose();
    }

    static async Task<Socket> DialAsync(string host, int hostPort, int port, CancellationToken ct)
    {
        // IPv4 first: its routers are the ones that need the door this opens for others.
        Exception last = new SocketException((int)SocketError.HostNotFound);
        foreach (var address in (await Dns.GetHostAddressesAsync(host, ct)).OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            foreach (var from in port > 0 ? new[] { port, -1 } : [-1])
            {
                Socket? socket = null;
                try
                {
                    socket = Sock.New(from);
                    socket.NoDelay = true;
                    await socket.ConnectAsync(Sock.Fit(new IPEndPoint(address, hostPort), socket), ct);
                    return socket;
                }
                catch (SocketException e)
                {
                    socket?.Dispose();
                    last = e;
                    // The same two ports met a moment ago and still rest. Any other reason is the same from every port.
                    if (e.SocketErrorCode is not (SocketError.AddressAlreadyInUse or SocketError.AddressNotAvailable or SocketError.AccessDenied)) break;
                }
                catch { socket?.Dispose(); throw; }
            }
        throw last;
    }

    /// <summary>A program on the server, as a stream to it and from it. The connection ends with it.</summary>
    public async Task<Stream> RunAsync(string command, CancellationToken ct)
    {
        try { return new Pipe(this, await client.ExecuteAsync(command, ct)); }
        catch (SshException e) { throw new IOException(e.Message, e); }
    }

    public bool Alive => !client.Disconnected.IsCancellationRequested;

    /// <summary>What listens on the server at localhost.</summary>
    public async Task<PortStream> OpenPortAsync(int port, CancellationToken ct)
    {
        // By number, as names mislead: for localhost the SSH server of Windows tries only IPv6, and many a Linux knows only IPv4.
        // A server may allow certain ports only, and then it goes by the name.
        try { return await At("127.0.0.1"); } catch (PortException e) { return await At(e.Forbidden ? "localhost" : "::1"); }

        async Task<PortStream> At(string host)
        {
            try { return new PortStream(await client.OpenTcpConnectionAsync(host, port, ct)); }
            catch (SshChannelException e) when (Alive) { throw new PortException(e.Message, e.Message.Contains("prohibited", StringComparison.OrdinalIgnoreCase)); }
            catch (Exception e) when (e is SshException or InvalidOperationException) { throw new IOException(e.Message, e); }
        }
    }

    public async Task<(int Code, string Out, string Errors)> AskAsync(string command, byte[]? input, CancellationToken ct)
    {
        try
        {
            using var process = await client.ExecuteAsync(command, ct);
            var reading = process.ReadToEndAsStringAsync(ct).AsTask();
            try { if (input is not null) await process.WriteAsync(input, ct); process.WriteEof(); }
            // It ended early, and says why.
            catch (Exception e) when (e is SshException or IOException or InvalidOperationException) { }
            var (said, errors) = await reading;
            return (await process.GetExitCodeAsync(ct), said, errors);
        }
        catch (SshException e) { throw new IOException(e.Message, e); }
    }

    public void Dispose() { client.Dispose(); socket.Dispose(); }

    /// <summary>Another stream whose failures are all IOExceptions.</summary>
    public class Wrapped(Stream inner) : Stream
    {
        /// <summary>Nothing more comes from here. What the other side still says can be read.</summary>
        public virtual void WriteEof() { if (inner is Wrapped more) more.WriteEof(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try { return await inner.ReadAsync(buffer, ct); }
            catch (Exception e) when (e is SshException or InvalidOperationException) { throw new IOException(e.Message, e); }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            try { await inner.WriteAsync(buffer, ct); }
            catch (Exception e) when (e is SshException or InvalidOperationException) { throw new IOException(e.Message, e); }
        }

        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    public sealed class PortStream(SshDataStream inner) : Wrapped(inner)
    {
        readonly SshDataStream far = inner;
        public override void WriteEof()
        {
            try { far.WriteEof(); }
            catch (Exception e) when (e is SshException or InvalidOperationException) { throw new IOException(e.Message, e); }
        }
    }

    sealed class Pipe(SshLink link, RemoteProcess process) : Wrapped(process.ReadAsStream(StderrHandler.Ignore))
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            try { await process.WriteAsync(buffer, ct); }
            catch (Exception e) when (e is SshException or InvalidOperationException) { throw new IOException(e.Message, e); }
        }

        protected override void Dispose(bool disposing) { if (disposing) link.Dispose(); }
    }
}

/// <summary>
/// Makes a server ready for its room. All over SSH: the room program is put into the user's own folder there if it is missing or
/// an older one. Nothing is installed for the system, no rights are asked for, and no port is opened.
/// </summary>
/// <param name="program">The gzipped room program for "x64" or "arm64".</param>
/// <param name="version">Of that program.</param>
public sealed class RoomHost(Func<string, Stream?> program, Version version, string folder = RoomHost.Folder, string place = RoomHost.Place)
{
    public const string Folder = "$HOME/.local/share/parcel-room";
    /// <summary>The name all accounts of a server meet under.</summary>
    public const string Place = "parcel-room";

    public IDoor Door(Server server) => new SshDoor(server, folder, place);

    /// <summary>Throws an InvalidOperationException that says what is wrong.</summary>
    public async Task PrepareAsync(Server server, CancellationToken ct = default)
    {
        if (KeyFiles.Problem(server.KeyFile) is { } problem) throw new InvalidOperationException(problem.Text);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var key = Load(server.KeyFile, Secret.Reveal(server.Passphrase));
            using var link = await SshLink.OpenAsync(server.Host, server.Port, server.User, key, server.HostKeys, 0, limit.Token);
            var (_, said, errors) = await link.AskAsync(Shell(folder, "echo; echo PARCEL $(uname -sm) $([ -x \"$D/parcel-room\" ] && cat \"$D/version\" 2>/dev/null)"), null, limit.Token);
            if (said.Split('\n', StringSplitOptions.TrimEntries).FirstOrDefault(l => l.StartsWith("PARCEL "))?.Split(' ') is not [_, var system, var machine, .. var there])
                throw new InvalidOperationException("이 서버에서는 SSH로 프로그램을 실행할 수 없어 방을 쓸 수 없습니다. " + Last(said + "\n" + errors));
            var kind = (system, machine) switch { ("Linux", "x86_64") => "x64", ("Linux", "aarch64") => "arm64", _ => throw new InvalidOperationException($"방은 64비트 리눅스 서버에서만 쓸 수 있습니다. 이 서버는 {system} {machine}입니다.") };
            // Others may share the account, with an older or a newer app. The newest program stays.
            if (there is [var number] && Version.TryParse(number, out var old) && old >= version) return;
            using var packed = new MemoryStream();
            using (var source = program(kind) ?? throw new InvalidOperationException("이 앱에 방 서버가 들어 있지 않습니다.")) await source.CopyToAsync(packed, limit.Token);
            // Replaced, not written over: an older one may be running. And a program whose file is replaced while it starts breaks off,
            // which could happen when two come at once, so what runs here is a file of its own.
            var (code, answer, wrong) = await link.AskAsync(Shell(folder, $"umask 077; N=\"$D/new.$$\"; mkdir -p \"$D\" && chmod 700 \"$D\" && gzip -dc > \"$N\" && chmod 700 \"$N\" && {{ ln \"$N\" \"$N.a\" 2>/dev/null || cp -p \"$N\" \"$N.a\"; }} && mv -f \"$N.a\" \"$D/parcel-room\" && echo {version} > \"$D/version\" && \"$N\" renew {place}; E=$?; rm -f \"$N\" \"$N.a\"; exit $E"), packed.ToArray(), limit.Token);
            if (code != 0) throw new InvalidOperationException("서버에서 방을 준비하지 못했습니다. " + Last(wrong.Trim().Length > 0 ? wrong : answer));
        }
        catch (RefusedException e) { throw new RefusedException(e.Message + (e.Message == SshDoor.NoRoom ? " 서버 설정에서 사용자 이름과 비밀키를 확인하세요." : "")); }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or InvalidDataException) { ct.ThrowIfCancellationRequested(); throw new InvalidOperationException("서버에 연결하지 못했습니다.", e); }
    }

    /// <summary>Whatever shell the account has.</summary>
    internal static string Shell(string folder, string script) => $"sh -c 'D=\"{folder}\"; {script}'";

    static string Last(string text) => text.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";

    /// <summary>The library reads OpenSSH's own format. The older ones are read here.</summary>
    internal static PrivateKeyCredential Load(string file, string? passphrase)
    {
        string text;
        try { text = File.ReadAllText(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidOperationException("비밀키 파일을 읽지 못했습니다."); }
        if (text.Contains("BEGIN OPENSSH PRIVATE KEY")) return new PrivateKeyCredential(text.ToCharArray(), passphrase);
        try
        {
            using var reader = new PemReader(new StringReader(text), new Word(passphrase));
            var key = reader.ReadObject() switch { AsymmetricCipherKeyPair pair => pair.Private, AsymmetricKeyParameter one => one, _ => throw new InvalidOperationException("쓸 수 없는 형식의 비밀키입니다.") };
            var der = PrivateKeyInfoFactory.CreatePrivateKeyInfo(key).GetDerEncoded();
            return new MadeKey(() =>
            {
                AsymmetricAlgorithm made = key is Org.BouncyCastle.Crypto.Parameters.ECPrivateKeyParameters ? ECDsa.Create() : RSA.Create();
                made.ImportPkcs8PrivateKey(der, out _);
                return made;
            }, file);
        }
        catch (Exception e) when (e is IOException or InvalidCipherTextException or CryptoException) { throw new InvalidOperationException("비밀키를 읽지 못했습니다. 키 암호를 확인하세요."); }
    }

    sealed class Word(string? word) : IPasswordFinder { public char[] GetPassword() => (word ?? "").ToCharArray(); }
}

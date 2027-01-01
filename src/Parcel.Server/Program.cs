using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Parcel.Core.Rooms;
using Parcel.Hosting;

const string Help = """
    parcel-room: Parcel의 방 서버

    Parcel 앱에서 방을 만들면 앱이 SSH로 여기에 두고 스스로 씁니다. 직접 실행할 것은 없습니다.
    방에 초대된 사람은 이 계정의 SSH로 들어와 이 프로그램만 쓸 수 있습니다. 방이 모두 사라지면 스스로 꺼집니다.

    지우려면: 이 폴더를 지우고, ~/.ssh/authorized_keys에서 parcel-room: 으로 끝나는 줄을 지우세요.
    """;

// Everything is in the folder this program lies in, which is the user's own.
var program = Environment.ProcessPath!;
var home = Path.GetDirectoryName(program)!;
var at = new UnixDomainSocketEndPoint(Path.Combine(home, "socket"));
var keys = Environment.GetEnvironmentVariable("PARCEL_ROOM_KEYS") ?? Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? "/", ".ssh", "authorized_keys");
var doors = new Doors(keys, program);

switch (args)
{
    case ["open", var room, var kind, var key]:
        try { doors.Add(room, $"{kind} {key}"); return 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { Console.Error.WriteLine(e.Message); return 1; }
    case ["pipe", var room] when Doors.IsRoom(room): return Pipe(room);
    case ["serve"]: return await ServeAsync();
    case ["renew"]: return Renew();
    default: Console.WriteLine(Help); return 2;
}

// Started by sshd for somebody with an invite: carries bytes between them and the one server.
int Pipe(string room)
{
    Socket? server = null;
    for (var i = 0; server is null; i++)
    {
        server = Dial();
        if (server is not null) break;
        if (i == 0) Start();
        if (i > 100) { Console.Error.WriteLine("The room server does not start. See the file log beside it."); return 1; }
        Thread.Sleep(100);
    }
    var output = Console.OpenStandardOutput();
    output.Write(System.Text.Encoding.ASCII.GetBytes(SshDoor.Hello));
    // The room is the one the key is for, and the address is what sshd saw. Nobody can say otherwise.
    var from = (Environment.GetEnvironmentVariable("SSH_CONNECTION") ?? "").Split(' ');
    var seen = from.Length >= 2 ? from[0].Contains(':') ? $"[{from[0]}]:{from[1]}" : $"{from[0]}:{from[1]}" : null;
    server.Send(Wire.Pack(new Note { Kind = "from", Room = room, Seen = seen }));
    var input = Console.OpenStandardInput();
    new Thread(() =>
    {
        var buffer = new byte[64 * 1024];
        try { while (input.Read(buffer) is > 0 and var n) server.Send(buffer.AsSpan(0, n)); } catch (Exception e) when (e is IOException or SocketException) { }
        Environment.Exit(0);
    }, 256 * 1024) { IsBackground = true }.Start();
    var back = new byte[64 * 1024];
    try { while (server.Receive(back) is > 0 and var n) output.Write(back.AsSpan(0, n)); } catch (Exception e) when (e is IOException or SocketException) { }
    return 0;
}

Socket? Dial()
{
    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    try { socket.Connect(at); return socket; } catch (SocketException) { socket.Dispose(); return null; }
}

// On its own, so that it stays when the SSH connection that needed it first ends.
void Start()
{
    const string script = "{ if command -v setsid >/dev/null 2>&1; then exec setsid \"$0\" serve; else trap '' HUP; exec \"$0\" serve; fi; } </dev/null >\"$1\" 2>&1 &";
    using var shell = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", script, program, Path.Combine(home, "log")]) { WorkingDirectory = home })!;
    shell.WaitForExit();
}

async Task<int> ServeAsync()
{
    // One server for all rooms of this account.
    FileStream only;
    try { only = new FileStream(Path.Combine(home, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); } catch (IOException) { return 0; }
    using (only)
    {
        File.Delete(at.ToString());
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(at);
        listener.Listen(128);
        await using var server = new RoomServer(listener, Path.Combine(home, "files"), doors);
        var stop = new TaskCompletionSource();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
        await Task.WhenAny(stop.Task, server.Over);
        File.Delete(at.ToString());
    }
    return 0;
}

// A new version lies here now. The running one ends, and the next connection starts the new one.
int Renew()
{
    if (Dial() is not { } server) return 0;
    using (server)
    {
        server.ReceiveTimeout = 10_000;
        try { server.Send(Wire.Pack(new Note { Kind = "stop" })); while (server.Receive(new byte[256]) > 0) { } } catch (SocketException) { }
    }
    return 0;
}

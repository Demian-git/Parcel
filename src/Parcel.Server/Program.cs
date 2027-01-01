using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Parcel.Core.Rooms;
using Parcel.Hosting;

const string Help = """
    parcel-room: Parcel의 방 서버

    Parcel 앱에서 방에 들어가면 앱이 SSH로 여기에 두고 스스로 씁니다. 직접 실행할 것은 없습니다.
    이 서버에 계정이 있는 사람은 계정이 서로 달라도 한 방에서 만납니다. 방이 비면 스스로 꺼집니다.

    지우려면 이 폴더를 지우세요.
    """;

// Everything is in the folder this program lies in, which is the user's own. Folders of others are never touched.
var program = Environment.ProcessPath!;
var home = Path.GetDirectoryName(program)!;
var files = Path.Combine(home, "shelf");

if (args is not [var task, var name] || !Spot.IsName(name)) { Console.WriteLine(Help); return 2; }
var spot = new Spot(name);
return task switch
{
    "pipe" => await PipeAsync(),
    "serve" => await ServeAsync(),
    "carry" => await CarryAsync(),
    "renew" => Renew(),
    _ => 2,
};

// Started over SSH for a member: carries bytes between them and the one server.
async Task<int> PipeAsync()
{
    var output = Console.OpenStandardOutput();
    output.Write(System.Text.Encoding.ASCII.GetBytes(SshDoor.Hello));
    if (await MeetAsync() is not var (server, hello)) return 1;
    output.Write(Wire.Pack(hello));
    if (Spot.Who(server) != Spot.Me && hello.Speaks == Note.Version && Lying().Any()) Start("carry");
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

// Whoever keeps the room, or this account from now on.
async Task<(Socket Server, Note Hello)?> MeetAsync()
{
    // The address is what sshd saw.
    var from = (Environment.GetEnvironmentVariable("SSH_CONNECTION") ?? "").Split(' ');
    var seen = from.Length >= 2 ? from[0].Contains(':') ? $"[{from[0]}]:{from[1]}" : $"{from[0]}:{from[1]}" : null;
    for (var i = 0; i < 120; i++, await Task.Delay(100))
    {
        if (spot.Dial() is not { } server) { if (i % 20 == 0) Start("serve"); continue; }
        if (Spot.Who(server) is { } keeper && !Spot.IsPerson(keeper)) { server.Dispose(); Console.Error.WriteLine("A service holds the place of the room."); return null; }
        try
        {
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var stream = new NetworkStream(server, false);
            await Wire.SendAsync(stream, new Note { Kind = "from", Seen = seen }, soon.Token);
            var hello = await Wire.ReadAsync(stream, soon.Token);
            if (hello.Speaks >= Note.Version) return (server, hello);
            // An older program of another account keeps the room. This one takes over.
            server.Dispose();
            Stop(spot.Dial());
        }
        // It was just about to end.
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException) { server.Dispose(); }
        catch (OperationCanceledException) { server.Dispose(); break; }
    }
    Console.Error.WriteLine("The room server does not start. See the file log beside it.");
    return null;
}

// On its own, so that it stays when the SSH connection that needed it first ends.
void Start(string task)
{
    const string script = "{ if command -v setsid >/dev/null 2>&1; then exec setsid \"$0\" \"$2\" \"$3\"; else trap '' HUP; exec \"$0\" \"$2\" \"$3\"; fi; } </dev/null >>\"$1\" 2>&1 &";
    var log = new FileInfo(Path.Combine(home, "log"));
    if (log is { Exists: true, Length: > 100_000 }) log.Delete();
    using var shell = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", script, program, log.FullName, task, name]) { WorkingDirectory = home })!;
    shell.WaitForExit();
}

// Who has this may touch the files this account keeps.
FileStream? Lock() { try { return new FileStream(Path.Combine(home, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); } catch (IOException) { return null; } }

IEnumerable<string> Lying() => Directory.Exists(files) ? Directory.EnumerateFiles(files, "*.json") : [];

// Members get it over SSH, and with it prove to each other that they came the same way. It stays, as what lies here is sealed with it.
byte[] Key()
{
    var path = Path.Combine(home, "key");
    if (File.Exists(path) && File.ReadAllBytes(path) is { Length: 32 } old) return old;
    var key = RandomNumberGenerator.GetBytes(32);
    File.Delete(path);
    using var file = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
    file.Write(key);
    return key;
}

async Task<int> ServeAsync()
{
    using var only = Lock();
    if (only is null || spot.Take() is not { } listener) return 0;
    await using var server = new RoomServer(listener, files, Key());
    var stop = new TaskCompletionSource();
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
    await Task.WhenAny(stop.Task, server.Over);
    return 0;
}

// Another account keeps the room now, after a restart of the computer for example. What lies here goes to where the members are.
async Task<int> CarryAsync()
{
    using var only = Lock();
    if (only is null) return 0;
    var mine = Key();
    foreach (var slip in Shelf.Read(files))
    {
        if (slip.Until is { } until && until > DateTime.UtcNow && Seal.Open(mine, slip.Blob, "shelf " + slip.Id) is { } label)
        {
            if (spot.Dial() is not { } server || Spot.Who(server) is { } keeper && !Spot.IsPerson(keeper)) return 1;
            using (server)
            {
                await using var stream = new NetworkStream(server, false);
                await Wire.SendAsync(stream, new Note { Kind = "from" });
                if (await Wire.ReadAsync(stream) is not { Speaks: Note.Version, Key: { Length: 32 } key }) return 1;
                await Wire.SendAsync(stream, new Note { Kind = "put", Id = slip.Id, Owner = slip.Owner, Blob = Seal.Close(key, label, "shelf " + slip.Id), Size = slip.Size, Seconds = Math.Max(1, (long)(until - DateTime.UtcNow).TotalSeconds) });
                var answer = await Wire.ReadAsync(stream);
                if (answer.Kind == "ready")
                {
                    await using (var file = File.OpenRead(Path.Combine(files, slip.Id + ".bin")))
                    {
                        file.Position = answer.At;
                        await Wire.SendAsync(stream, new Note { Kind = "from", At = answer.At });
                        await file.CopyToAsync(stream);
                    }
                    answer = await Wire.ReadAsync(stream);
                }
                // No space there, for one. It stays here for the next time.
                if (answer.Kind != "stored") { Console.Error.WriteLine($"Not carried over: {answer.Why}"); continue; }
            }
        }
        Shelf.Delete(files, slip.Id);
    }
    return 0;
}

// A new version lies here now. The running one of this account ends, and the next connection starts the new one.
int Renew()
{
    if (spot.Dial() is { } running) { if (Spot.Who(running) == Spot.Me) Stop(running); else running.Dispose(); }

    // What 0.8 and older left: rooms with invites, which nobody can enter any more.
    var old = Path.Combine(home, "socket");
    if (File.Exists(old))
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { socket.Connect(new UnixDomainSocketEndPoint(old)); Stop(socket); } catch (SocketException) { socket.Dispose(); }
        File.Delete(old);
    }
    // Two members of one account may come at once.
    try { Directory.Delete(Path.Combine(home, "files"), true); } catch (DirectoryNotFoundException) { } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Old files stay: {e.Message}"); }
    try { OldDoors.Close(Environment.GetEnvironmentVariable("PARCEL_ROOM_KEYS") ?? Path.Combine(Environment.GetEnvironmentVariable("HOME") ?? "/", ".ssh", "authorized_keys")); }
    // They open nothing any more: this program does not know what they ask for.
    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Old lines stay in authorized_keys: {e.Message}"); }
    return 0;
}

static void Stop(Socket? server)
{
    if (server is null) return;
    using (server)
    {
        server.ReceiveTimeout = 10_000;
        try { server.Send(Wire.Pack(new Note { Kind = "stop", Speaks = Note.Version })); while (server.Receive(new byte[256]) > 0) { } } catch (SocketException) { }
    }
}

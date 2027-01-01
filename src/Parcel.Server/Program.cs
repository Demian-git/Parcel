using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Parcel.Core.Rooms;
using Parcel.Hosting;

const string Help = """
    parcel-room: Parcel의 방 서버

      parcel-room install     이 PC에 설치하고 켭니다. 켜질 때마다 저절로 시작합니다.
                              sudo로 하면 시스템에, 아니면 이 계정에 설치합니다.
      parcel-room key         방 만들기 열쇠를 보여 줍니다.
      parcel-room uninstall   지웁니다. 올려 둔 파일도 지웁니다.
      parcel-room             설치하지 않고 지금만 켭니다. Ctrl+C로 끕니다.

    설치하거나 켤 때 붙일 수 있는 것:
      --port 8722             쓸 포트 (TCP)
      --space 20G             방에 올려 둔 파일이 차지할 수 있는 크기. 0이면 올려 두기를 끕니다.
      --days 7                올려 둔 파일이 가장 오래 남는 날수
      --data 폴더             열쇠와 올려 둔 파일을 둘 곳
    """;

var (port, space, days, data) = (Note.DefaultPort, 20_000_000_000L, 7, "");
var what = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : "run";
for (var i = what == "run" && (args.Length == 0 || args[0] != "run") ? 0 : 1; i < args.Length; i += 2)
{
    var value = i + 1 < args.Length ? args[i + 1] : "";
    var good = args[i] switch
    {
        "--port" => int.TryParse(value, out port) && port is > 0 and < 65536,
        "--space" => Size(value, out space),
        "--days" => int.TryParse(value, out days) && days is > 0 and <= 365,
        "--data" => (data = value).Length > 0,
        _ => false,
    };
    if (!good) { Console.Error.WriteLine(Help); return 2; }
}
var root = Environment.UserName == "root";
var inService = Environment.GetEnvironmentVariable("STATE_DIRECTORY");
var home = Environment.GetEnvironmentVariable("HOME") ?? ".";
if (data.Length == 0) data = inService ?? (root ? "/var/lib/parcel-room" : Path.Combine(home, ".local/share/parcel-room"));
data = Path.GetFullPath(data);
var keyFile = Path.Combine(data, "key");
var unit = root ? "/etc/systemd/system/parcel-room.service" : Path.Combine(home, ".config/systemd/user/parcel-room.service");
var program = root ? "/usr/local/bin/parcel-room" : Path.Combine(home, ".local/bin/parcel-room");

switch (what)
{
    case "run": return await RunAsync();
    case "install": return Install();
    case "uninstall": return Uninstall();
    case "key":
        if (!File.Exists(keyFile)) { Console.Error.WriteLine("아직 켠 적이 없습니다."); return 1; }
        Console.WriteLine(File.ReadAllText(keyFile).Trim());
        return 0;
    default: Console.WriteLine(Help); return what == "help" ? 0 : 2;
}

async Task<int> RunAsync()
{
    var key = Key();
    RoomServer server;
    try { server = new RoomServer(port, key, Path.Combine(data, "files"), space, TimeSpan.FromDays(days)); }
    catch (SocketException e) { Console.Error.WriteLine($"포트 {port}를 열지 못했습니다: {e.Message}"); return 1; }
    Console.WriteLine($"parcel-room이 포트 {port}에서 기다립니다.");
    if (inService is null) Tell(key);
    var stop = new TaskCompletionSource();
    using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.TrySetResult(); });
    using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.TrySetResult(); });
    await stop.Task;
    await server.DisposeAsync();
    return 0;
}

string Key()
{
    if (File.Exists(keyFile)) return File.ReadAllText(keyFile).Trim();
    Directory.CreateDirectory(data, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var key = string.Join('-', Enumerable.Range(0, 4).Select(_ => RandomNumberGenerator.GetString("23456789ABCDEFGHJKMNPQRSTVWXYZ", 5)));
    using var file = new FileStream(keyFile, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
    file.Write(System.Text.Encoding.ASCII.GetBytes(key + "\n"));
    return key;
}

void Tell(string key)
{
    var own = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.GetIPProperties().GatewayAddresses.Count > 0)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork).FirstOrDefault() ?? IPAddress.Loopback;
    var end = port == Note.DefaultPort ? "" : ":" + port;
    Console.WriteLine($"""

        Parcel의 "방"에서 방 만들기를 고르고 이 둘을 넣으세요.

          서버 주소       {own}{end}
          방 만들기 열쇠  {key}

        이 주소는 같은 공유기 안에서만 통합니다. 밖에서도 쓰려면 공유기에서 TCP {port} 포트를 이 PC로 넘기고,
        서버 주소에는 밖에서 보이는 주소(도메인이나 공인 IP){(end.Length > 0 ? $" 뒤에 {end}를 붙여" : "를")} 넣으세요.
        """);
}

int Install()
{
    if (!Directory.Exists("/run/systemd/system")) { Console.Error.WriteLine("systemd가 없는 리눅스입니다. parcel-room을 그대로 실행해 두세요."); return 1; }
    var key = Key();
    // Replaced, not written over: an older one may be running from it.
    Directory.CreateDirectory(Path.GetDirectoryName(program)!);
    if (Path.GetFullPath(Environment.ProcessPath!) != program)
    {
        File.Copy(Environment.ProcessPath!, program + ".new", true);
        File.SetUnixFileMode(program + ".new", (UnixFileMode)0b111_101_101);
        File.Move(program + ".new", program, true);
    }
    Directory.CreateDirectory(Path.GetDirectoryName(unit)!);
    File.WriteAllText(unit, $"""
        [Unit]
        Description=Parcel room server
        After=network-online.target
        Wants=network-online.target

        [Service]
        ExecStart="{program}" run --port {port} --space {space} --days {days} --data "{data}"
        Restart=always
        RestartSec=3
        # The program unpacks nothing and needs nothing but its folder and the network.
        NoNewPrivileges=yes
        {(root ? $"""
        ProtectSystem=strict
        ProtectHome=read-only
        PrivateTmp=yes
        ReadWritePaths="{data}"
        """ : "")}
        LimitNOFILE=65536

        [Install]
        WantedBy={(root ? "multi-user" : "default")}.target

        """);
    string[] user = root ? [] : ["--user"];
    if (!Do("systemctl", [.. user, "daemon-reload"]) || !Do("systemctl", [.. user, "enable", "parcel-room"]) || !Do("systemctl", [.. user, "restart", "parcel-room"])) return 1;
    if (!root && !Do("loginctl", ["enable-linger"])) Console.Error.WriteLine("로그아웃하면 꺼집니다. 계속 켜 두려면 sudo로 설치하세요.");
    for (var i = 0; i < 50; i++)
        try { using var probe = new TcpClient("127.0.0.1", port); Console.WriteLine("설치했고, 지금 켜져 있습니다."); Tell(key); return 0; }
        catch (SocketException) { Thread.Sleep(100); }
    Console.Error.WriteLine($"설치했지만 켜지지 않습니다. 이유: journalctl {(root ? "" : "--user ")}-u parcel-room");
    return 1;
}

int Uninstall()
{
    if (!File.Exists(unit)) { Console.Error.WriteLine(root ? "설치돼 있지 않습니다." : "이 계정에는 설치돼 있지 않습니다. 시스템에 설치했다면 sudo로 지우세요."); return 1; }
    string[] user = root ? [] : ["--user"];
    Do("systemctl", [.. user, "disable", "--now", "parcel-room"]);
    File.Delete(unit);
    Do("systemctl", [.. user, "daemon-reload"]);
    File.Delete(keyFile);
    if (Directory.Exists(Path.Combine(data, "files"))) Directory.Delete(Path.Combine(data, "files"), true);
    if (Directory.Exists(data) && !Directory.EnumerateFileSystemEntries(data).Any()) Directory.Delete(data);
    File.Delete(program);
    Console.WriteLine("지웠습니다.");
    return 0;
}

static bool Do(string program, string[] arguments)
{
    using var process = Process.Start(program, arguments);
    process.WaitForExit();
    return process.ExitCode == 0;
}

static bool Size(string text, out long size)
{
    size = 0;
    var unit = text.Length > 0 ? char.ToUpperInvariant(text[^1]) switch { 'M' => 1_000_000L, 'G' => 1_000_000_000L, 'T' => 1_000_000_000_000L, _ => 1L } : 1L;
    if (!double.TryParse(unit > 1 ? text[..^1] : text, out var number) || number < 0) return false;
    size = (long)(number * unit);
    return true;
}

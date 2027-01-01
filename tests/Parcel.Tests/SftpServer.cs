using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Parcel.Core;

namespace Parcel.Tests;

static class Threads
{
    /// <summary>Tests run side by side, and looking into a drive blocks a thread. Short of threads, what has a time limit is late.</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Enough() => ThreadPool.SetMinThreads(100, 100);
}

/// <summary>
/// A real SFTP server on this PC with a folder of its own: OpenSSH where it is installed, or the one inside rclone,
/// which knows no free space and has the folder as its root.
/// </summary>
public sealed class SftpServer : IDisposable
{
    public static readonly bool HasOpenSsh = File.Exists("/usr/sbin/sshd");
    public static readonly Rclone Rclone = Tool();
    /// <summary>How long a connection lies unused in the tests.</summary>
    public const int Idle = 5;

    readonly string allowed;
    /// <summary>The list of keys that may come in.</summary>
    public string Allowed => allowed;
    Process process;
    readonly bool open;
    /// <summary>Lets every account of this computer in, with the one key.</summary>
    readonly bool root;
    public string Home { get; } = Directory.CreateTempSubdirectory("parcel-test-").FullName;
    /// <summary>The folder the drives show, on this PC's own disk.</summary>
    public string Files { get; }
    /// <summary>The same folder as the server calls it.</summary>
    public string Remote => open ? Files : "";
    public string Key { get; }
    public string HostKeyFile { get; }
    public int Port { get; }

    public SftpServer(bool openSsh, string? hostKey = null, int port = 0, bool root = false)
    {
        (open, this.root) = (openSsh, root);
        Files = Directory.CreateDirectory(Path.Combine(Home, "files")).FullName;
        Key = KeyFiles.Create(Path.Combine(Home, "keys"));
        HostKeyFile = hostKey ?? KeyFiles.Create(Path.Combine(Home, "host"));
        Port = port > 0 ? port : FreePort();
        allowed = Path.Combine(Home, "authorized_keys");
        File.Copy(Key + ".pub", allowed);
        process = Run();
    }

    /// <summary>The server goes away, its files stay.</summary>
    public void Stop()
    {
        if (root) Process.Start("sudo", ["-n", "pkill", "-f", Path.Combine(Home, "sshd.conf")])!.WaitForExit();
        else process.Kill(entireProcessTree: true);
        // Who is still connected keeps its output open, so only the server itself is waited for.
        process.WaitForExit(10_000);
        process.Dispose();
    }

    public void Again() => process = Run();

    Process Run()
    {
        Process process;
        if (open)
        {
            var config = Path.Combine(Home, "sshd.conf");
            File.WriteAllText(config, $"""
                Port {Port}
                ListenAddress 127.0.0.1
                HostKey {HostKeyFile}
                AuthorizedKeysFile {allowed}
                StrictModes no
                UsePAM no
                PidFile none
                PasswordAuthentication no
                Subsystem sftp internal-sftp
                SetEnv PARCEL_ROOM_KEYS={allowed}
                """);
            if (root && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(Home, (UnixFileMode)0b111_101_101);
                File.SetUnixFileMode(allowed, (UnixFileMode)0b110_100_100);
            }
            string[] command = [.. root ? ["sudo", "-n"] : Array.Empty<string>(), "/usr/sbin/sshd", "-D", "-e", "-f", config];
            process = Process.Start(new ProcessStartInfo(command[0], command[1..]) { RedirectStandardError = true })!;
        }
        else
            // Without a memory of its own: a real server shows at once what was put into its folder.
            process = Process.Start(Rclone.Start(["serve", "sftp", Files, "--addr", $"127.0.0.1:{Port}", "--key", HostKeyFile, "--authorized-keys", allowed, "--config", "", "--dir-cache-time", "0s", "-v"]))!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        for (var i = 0; i < 100; i++)
            try { using var probe = new TcpClient("127.0.0.1", Port); return process; }
            catch (SocketException) { Thread.Sleep(50); }
        throw new InvalidOperationException("The test server did not start.");
    }

    public Server Server(string name = "시험 서버") => new() { Name = name, Host = "127.0.0.1", Port = Port, User = Environment.UserName, KeyFile = Key };

    public void Dispose()
    {
        Stop();
        try { Directory.Delete(Home, true); } catch (IOException) { }
    }

    static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    static Rclone Tool()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Directory.Build.props"))) root = Path.GetDirectoryName(root)!;
        using var zip = File.OpenRead(Path.Combine(root, "vendor", OperatingSystem.IsWindows() ? "rclone-windows.zip" : "rclone-linux.zip"));
        return Rclone.Unpack(zip, Path.Combine(root, "vendor", "unpacked"));
    }
}

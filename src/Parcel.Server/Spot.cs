using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Parcel.Hosting;

/// <summary>
/// Where all accounts of this computer meet: a socket that has a name but no file, so nobody needs a right to anybody's folder.
/// The first who comes keeps the room, and the system sees to it that there is only one.
/// </summary>
public sealed class Spot(string name)
{
    readonly UnixDomainSocketEndPoint at = new("\0" + name);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint Own();
    public static readonly uint Me = Own();

    public static bool IsName(string name) => name.StartsWith("parcel-room") && name.Length < 60 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    static Socket New() => new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

    /// <summary>Null when nobody keeps the room.</summary>
    public Socket? Dial()
    {
        var socket = New();
        try { socket.Connect(at); return socket; } catch (SocketException) { socket.Dispose(); return null; }
    }

    /// <summary>Null when somebody keeps it already.</summary>
    public Socket? Take()
    {
        var socket = New();
        try { socket.Bind(at); socket.Listen(128); return socket; } catch (SocketException) { socket.Dispose(); return null; }
    }

    /// <summary>The account on the other side. The system says so, not the other side. Null where it cannot be told.</summary>
    public static uint? Who(Socket other)
    {
        if (other.AddressFamily != AddressFamily.Unix) return null;
        var said = new byte[12];
        // SOL_SOCKET, SO_PEERCRED: process, user, group.
        return other.GetRawSocketOption(1, 17, said) == 12 ? BitConverter.ToUInt32(said, 4) : null;
    }

    /// <summary>Services have accounts as well, a web server for one. Those that nobody can log in to have no business in the room.</summary>
    public static bool IsPerson(uint user, string accounts = "/etc/passwd")
    {
        if (user == Me) return true;
        try { return File.ReadLines(accounts).Select(l => l.Split(':')).FirstOrDefault(l => l.Length == 7 && l[2] == user.ToString()) is not { } found || Path.GetFileName(found[6].Trim()) is not ("nologin" or "false"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
}

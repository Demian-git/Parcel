using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Parcel.Core;

/// <summary>Whether a program is connected to a server right now. Asks this PC only, so looking never wakes the server.</summary>
static partial class Sockets
{
    public static bool Connected(int process, int port) => OperatingSystem.IsWindows() ? OnWindows(process, port) : OnLinux(process, port);

    [SupportedOSPlatform("windows")]
    static bool OnWindows(int process, int port) => Any(2, 24, 0, 16, 20, process, port) || Any(23, 56, 48, 44, 52, process, port);

    /// <param name="family">2: IPv4, 23: IPv6. The rest are the size of a row and where its fields are.</param>
    static bool Any(int family, int row, int state, int remotePort, int owner, int process, int port)
    {
        var size = 32 * 1024;
        for (var i = 0; i < 5; i++)
        {
            var table = new byte[size];
            var error = GetExtendedTcpTable(table, ref size, false, family, 4 /* TCP_TABLE_OWNER_PID_CONNECTIONS */, 0);
            if (error == 122 /* too small: size is now what it takes */) { size += 4096; continue; }
            if (error != 0) return false;
            var count = BitConverter.ToInt32(table, 0);
            for (var n = 0; n < count; n++)
            {
                var at = table.AsSpan(4 + n * row, row);
                if (BitConverter.ToInt32(at[state..]) == 5 /* established */ && BitConverter.ToInt32(at[owner..]) == process
                    && BinaryPrimitives.ReadUInt16BigEndian(at[remotePort..]) == port) return true;
            }
            return false;
        }
        return false;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int GetExtendedTcpTable([Out] byte[] table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int family, int kind, uint reserved);

    static bool OnLinux(int process, int port)
    {
        try
        {
            var mine = new DirectoryInfo($"/proc/{process}/fd").EnumerateFileSystemInfos().Select(f => f.LinkTarget)
                .Where(t => t?.StartsWith("socket:[") == true).Select(t => t![8..^1]).ToHashSet();
            return new[] { "tcp", "tcp6" }.SelectMany(f => File.ReadLines("/proc/net/" + f).Skip(1))
                .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Any(c => c[3] == "01" && mine.Contains(c[9]) && int.Parse(c[2].Split(':')[1], NumberStyles.HexNumber) == port);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

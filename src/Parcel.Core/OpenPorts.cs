using System.Globalization;
using System.Text.RegularExpressions;
using Parcel.Core.Rooms;

namespace Parcel.Core;

/// <param name="Name">What is known to be there, or empty.</param>
public sealed record OpenPort(int Port, string Name);

/// <param name="Ports">A program answers there, and the server lets this user through.</param>
/// <param name="Forbidden">A program is there, but the server does not pass it on.</param>
public sealed record PortList(List<OpenPort> Ports, List<int> Forbidden, Trouble? Trouble = null);

/// <summary>Finds the ports of a server that can be had as localhost. The list is in the server's memory, no disk is read for it.</summary>
public static partial class OpenPorts
{
    /// <summary>Names of others' programs are not shown to the user by the server. These ports speak for themselves.</summary>
    static readonly Dictionary<int, string> Known = new()
    {
        [21] = "FTP", [22] = "SSH", [25] = "메일", [53] = "DNS", [80] = "웹", [139] = "Windows 공유", [443] = "웹 (HTTPS)", [445] = "Windows 공유", [631] = "프린터", [1883] = "MQTT", [2049] = "NFS",
        [3306] = "MySQL", [3389] = "원격 데스크톱", [5432] = "PostgreSQL", [5900] = "VNC", [6379] = "Redis", [8096] = "Jellyfin", [8123] = "Home Assistant", [9090] = "Cockpit", [11434] = "Ollama", [27017] = "MongoDB", [32400] = "Plex",
    };

    public static Task<PortList> FindAsync(Server server, CancellationToken ct = default) => ServerShell.AskAsync(server, 40, async (link, ct) =>
    {
        if (await link.LinesAsync("cat /proc/net/tcp /proc/net/tcp6 2>/dev/null; ss -tlnpH 2>/dev/null", ct) is not { } lines)
            return Failed(new Trouble(TroubleKind.Other, "이 서버는 포트를 찾는 데 필요한 명령을 허용하지 않습니다. 번호를 알면 직접 넣어 보세요."));
        var (found, names) = Read(lines);
        if (found.Count == 0) return Failed(new Trouble(TroubleKind.Other, "이 서버에서는 열린 포트를 찾지 못했습니다. 번호를 알면 직접 넣어 보세요."));

        // Whether it may be passed on is up to the server's settings, for each port. Only trying tells.
        var (open, forbidden) = (new List<OpenPort>(), new List<int>());
        await Parallel.ForEachAsync(found, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (port, ct) =>
        {
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await using (await link.OpenPortAsync(port, quick.Token)) { }
                lock (open) open.Add(new OpenPort(port, names.GetValueOrDefault(port) ?? Known.GetValueOrDefault(port, "")));
            }
            catch (PortException e) { if (e.Forbidden) lock (open) forbidden.Add(port); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        });
        return new PortList([.. open.OrderBy(p => p.Port)], [.. forbidden.Order()]);
    }, Failed, ct);

    /// <summary>The ports that listen at the server's localhost, and the names of the user's own programs there.</summary>
    internal static (SortedSet<int> Ports, Dictionary<int, string> Names) Read(IEnumerable<string> lines)
    {
        var (ports, names) = (new SortedSet<int>(), new Dictionary<int, string>());
        foreach (var line in lines)
            if (Listening().Match(line) is { Success: true } row) ports.Add(int.Parse(row.Groups[1].Value, NumberStyles.HexNumber));
            else if (Program().Match(line) is { Success: true } own) names[int.Parse(own.Groups[1].Value)] = own.Groups[2].Value;
        return (ports, names);
    }

    static PortList Failed(Trouble trouble) => new([], [], trouble);

    /// <summary>At 127.0.0.1, ::1 or every address, in the way the kernel writes them. 0A: it listens.</summary>
    [GeneratedRegex(@"^\s*\d+: (?:0100007F|0{8}|0{32}|0{24}01000000|0{16}FFFF00000100007F):([0-9A-F]{4}) \S+ 0A ")]
    private static partial Regex Listening();

    [GeneratedRegex(@":(\d+)\s+\S+\s+users:\(\(""([^""]+)""")]
    private static partial Regex Program();
}

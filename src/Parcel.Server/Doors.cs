using System.Text.RegularExpressions;

namespace Parcel.Hosting;

/// <summary>
/// The lines in the account's authorized_keys that let invited people into one room each. They are the list of rooms that
/// exist. All other lines are the user's and stay as they are.
/// </summary>
public sealed partial class Doors(string file, string program)
{
    [GeneratedRegex(@" parcel-room:([0-9a-f]{32})\s*$")]
    private static partial Regex Mark();

    [GeneratedRegex("^ecdsa-sha2-nistp256 [A-Za-z0-9+/=]{100,200}$")]
    private static partial Regex Key();

    public static bool IsRoom(string? name) => name is { Length: 32 } && name.All(char.IsAsciiHexDigitLower);

    public List<string> Rooms() => File.Exists(file) ? [.. File.ReadLines(file).Select(l => Mark().Match(l)).Where(m => m.Success).Select(m => m.Groups[1].Value)] : [];

    public void Add(string room, string key)
    {
        if (!IsRoom(room) || !Key().IsMatch(key)) throw new ArgumentException("Not a room and its key.");
        if (Rooms().Contains(room)) return;
        var folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        if (!Directory.Exists(folder)) Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // The key starts this program for this room, whatever is asked for. No terminal, no forwarding, nothing else.
        var command = $"'{program.Replace("'", "'\\''")}' pipe {room}".Replace("\\", "\\\\").Replace("\"", "\\\"");
        using var all = new FileStream(file, new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        var start = "";
        if (all.Length > 0) { all.Position = all.Length - 1; if (all.ReadByte() != '\n') start = "\n"; }
        all.Position = all.Length;
        all.Write(System.Text.Encoding.UTF8.GetBytes($"{start}restrict,command=\"{command}\" {key} parcel-room:{room}\n"));
    }

    public void Remove(string room)
    {
        if (!Rooms().Contains(room)) return;
        // Beside the real file, when it is a link to one, and put in its place in one step.
        var real = File.ResolveLinkTarget(file, true)?.FullName ?? file;
        var rest = File.ReadAllText(real).Split('\n').Where(l => Mark().Match(l) is not { Success: true } m || m.Groups[1].Value != room);
        var fresh = real + ".parcel-room";
        File.WriteAllText(fresh, string.Join('\n', rest));
        File.SetUnixFileMode(fresh, File.GetUnixFileMode(real));
        File.Move(fresh, real, true);
    }
}

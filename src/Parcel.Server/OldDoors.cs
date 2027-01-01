using System.Text.RegularExpressions;

namespace Parcel.Hosting;

/// <summary>
/// Up to 0.8 people came in with an invite, whose key had a line in the account's authorized_keys. Now they come with their own
/// keys, and those lines go. All other lines are the user's and stay as they are.
/// </summary>
public static partial class OldDoors
{
    [GeneratedRegex("^restrict,command=\".*\" ecdsa-sha2-nistp256 [A-Za-z0-9+/=]+ parcel-room:[0-9a-f]{32}\\s*$")]
    private static partial Regex Mark();

    public static void Close(string file)
    {
        if (!File.Exists(file)) return;
        // Beside the real file, when it is a link to one, and put in its place in one step.
        var real = File.ResolveLinkTarget(file, true)?.FullName ?? file;
        var all = File.ReadAllText(real).Split('\n');
        var rest = all.Where(l => !Mark().IsMatch(l)).ToArray();
        if (rest.Length == all.Length) return;
        var fresh = $"{real}.parcel-{Environment.ProcessId}";
        File.WriteAllText(fresh, string.Join('\n', rest));
        File.SetUnixFileMode(fresh, File.GetUnixFileMode(real));
        File.Move(fresh, real, true);
    }
}

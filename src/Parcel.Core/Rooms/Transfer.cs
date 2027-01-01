using System.Diagnostics;

namespace Parcel.Core.Rooms;

public sealed class Card { public required string Name { get; set; } }

/// <summary>What members say to each other about files.</summary>
public sealed class Word
{
    public required string Kind { get; set; }
    /// <summary>The transfer it is about.</summary>
    public string? T { get; set; }
    public string? Name { get; set; }
    public int Files { get; set; }
    public long Total { get; set; }
    /// <summary>Take: from which file, and from where in it. Item: which file comes now.</summary>
    public int Item { get; set; }
    public long At { get; set; }
    public string? Path { get; set; }
    public long Size { get; set; }
    public DateTime Time { get; set; }
    public bool Dir { get; set; }
    public string? Why { get; set; }
}

public enum TransferState { Offered, Waiting, Running, Done, Declined, Stopped, Failed }

/// <summary>Files on their way to or from one member.</summary>
public sealed class Transfer
{
    internal sealed record Item(string Path, string Full, long Size, DateTime Time, bool Dir);

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    /// <summary>Null: to or from the room's shelf on the server.</summary>
    public Peer? Peer { get; init; }
    public bool Outgoing { get; init; }
    public required string Name { get; init; }
    public int Files { get; init; }
    public long Total { get; init; }
    public TransferState State { get; internal set; } = TransferState.Offered;
    public string? Trouble { get; internal set; }
    /// <summary>Where the first file or folder came to lie.</summary>
    public string? Saved { get; internal set; }
    public bool Over => State is TransferState.Done or TransferState.Declined or TransferState.Stopped or TransferState.Failed;

    internal long done;
    public long Done => Interlocked.Read(ref done);
    internal List<Item> Items = [];
    internal Incoming? Incoming;
    internal CancellationTokenSource? Cut;

    long before;
    readonly Stopwatch since = Stopwatch.StartNew();
    /// <summary>Bytes in a second, smoothed.</summary>
    public double Speed { get; private set; }

    /// <summary>Called by whoever shows it, about once a second.</summary>
    public void Measure()
    {
        var seconds = since.Elapsed.TotalSeconds;
        if (seconds < 0.5) return;
        since.Restart();
        var now = Done;
        var speed = Math.Max(0, now - before) / seconds;
        before = now;
        Speed = State != TransferState.Running ? 0 : Speed == 0 ? speed : Speed * 0.6 + speed * 0.4;
    }

    /// <summary>Files and everything in folders. Links are left out: they can lead in circles.</summary>
    internal static List<Item> List(IEnumerable<string> paths)
    {
        List<Item> all = [];
        foreach (var path in paths.Select(p => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(p))))
            // What vanishes while it is listed is left out.
            try { Add(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return all;

        void Add(string path)
        {
            if (File.Exists(path)) all.Add(Of(new FileInfo(path), System.IO.Path.GetFileName(path)));
            else if (Directory.Exists(path))
            {
                var top = new DirectoryInfo(path);
                var name = top.Parent is null ? top.Name.TrimEnd('\\', '/', ':') : top.Name;
                all.Add(new Item(name, path, 0, default, true));
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
                foreach (var entry in top.EnumerateFileSystemInfos("*", options))
                {
                    var inside = name + "/" + System.IO.Path.GetRelativePath(path, entry.FullName).Replace(System.IO.Path.DirectorySeparatorChar, '/');
                    all.Add(entry is FileInfo file ? Of(file, inside) : new Item(inside, entry.FullName, 0, default, true));
                }
            }
        }

        static Item Of(FileInfo file, string name) => new(name, file.FullName, file.Length, file.LastWriteTimeUtc, false);
    }
}

/// <summary>Writes what comes in below one folder and nowhere else, whatever the names say.</summary>
sealed class Incoming(string root) : IDisposable
{
    readonly Dictionary<string, string> tops = new(StringComparer.OrdinalIgnoreCase);
    FileStream? file;
    string part = "", final = "";
    Word? current;

    /// <summary>The next file to come, and how much of it is here.</summary>
    public int Next { get; private set; }
    public long At { get; private set; }
    public string? First { get; private set; }

    public void Begin(Word item)
    {
        if (item.Item != Next || item.At != At || item.Size < 0) throw new InvalidDataException("보낸 순서가 맞지 않습니다.");
        if (At == 0)
        {
            var path = Place(item.Path ?? "");
            if (item.Dir) { Directory.CreateDirectory(path); Next++; return; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            final = path;
            part = Free(path + ".parcel");
            file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
        }
        else file ??= new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.Read, 1 << 16) { Position = At };
        current = item;
        if (item.Size == 0) Finish();
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (file is null || current is null || At + bytes.Length > current.Size) throw new InvalidDataException("알린 것보다 많이 왔습니다.");
        file.Write(bytes);
        At += bytes.Length;
        if (At == current.Size) Finish();
    }

    void Finish()
    {
        file!.Dispose();
        file = null;
        var path = Free(final);
        File.Move(part, path);
        // As browsers mark what they download: Windows asks before it starts such a program.
        if (OperatingSystem.IsWindows()) try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
        try { if (current!.Time > DateTime.UnixEpoch) File.SetLastWriteTimeUtc(path, current.Time); } catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
        if (First == final) First = path;
        (current, At) = (null, 0);
        Next++;
    }

    /// <summary>The connection broke: what is here stays, and goes on later.</summary>
    public void Pause() { file?.Dispose(); file = null; }

    public void Dispose()
    {
        Pause();
        if (part.Length > 0) try { File.Delete(part); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    string Place(string path)
    {
        var parts = path.Split('/').Select(Clean).ToArray();
        // A folder or file that is here already is left alone: the new one gets a number, once for all that is in it.
        if (!tops.TryGetValue(parts[0], out var top)) tops[parts[0]] = top = Free(Path.Combine(root, parts[0]));
        var full = Path.GetFullPath(Path.Combine([top, .. parts[1..]]));
        if (!full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar)) throw new InvalidDataException("받을 수 없는 이름입니다.");
        First ??= full;
        return full;
    }

    internal static string Clean(string name)
    {
        var clean = new string([.. name.Select(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ? '_' : c)]).TrimEnd(' ', '.');
        if (clean.Length == 0) throw new InvalidDataException("받을 수 없는 이름입니다.");
        var stem = clean.Split('.')[0].TrimEnd().ToUpperInvariant();
        var taken = stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && !char.IsAsciiLetter(stem[3]);
        return taken ? "_" + clean : clean;
    }

    static string Free(string path)
    {
        if (!Path.Exists(path)) return path;
        var (folder, stem, end) = (Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path), Path.GetExtension(path));
        for (var i = 2; ; i++) if (Path.Combine(folder, $"{stem} ({i}){end}") is var other && !Path.Exists(other)) return other;
    }
}

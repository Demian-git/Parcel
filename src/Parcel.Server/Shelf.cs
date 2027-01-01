using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Parcel.Core.Rooms;

namespace Parcel.Hosting;

public sealed class Slip
{
    public required string Id { get; set; }
    public required string Owner { get; set; }
    public required byte[] Blob { get; set; }
    public long Size { get; set; }
    public long Seconds { get; set; }
    /// <summary>Not before it is complete.</summary>
    public DateTime? Until { get; set; }
}

[JsonSerializable(typeof(Slip))]
partial class SlipJson : JsonSerializerContext;

/// <summary>Encrypted files in a folder, with a slip beside each. They survive a restart and go when their time is over.</summary>
sealed class Shelf
{
    const int Most = 200;
    static readonly TimeSpan Abandoned = TimeSpan.FromHours(1);

    sealed class Entry(Slip slip) { public readonly Slip Slip = slip; public Socket? Busy; public DateTime Seen = DateTime.UtcNow; }

    readonly Lock gate = new();
    readonly Dictionary<string, Entry> entries = [];
    readonly string folder;
    readonly long? limit;

    public Shelf(string folder, long? limit)
    {
        (this.folder, this.limit) = (folder, limit);
        Directory.CreateDirectory(folder);
        foreach (var slip in Read(folder)) entries[slip.Id] = new Entry(slip);
    }

    public static IEnumerable<Slip> Read(string folder)
    {
        foreach (var path in Directory.GetFiles(folder, "*.json"))
        {
            Slip? slip = null;
            try { slip = JsonSerializer.Deserialize(File.ReadAllBytes(path), SlipJson.Default.Slip); } catch (Exception e) when (e is JsonException or IOException) { }
            if (slip is not null && IsName(slip.Id)) yield return slip;
            else Console.Error.WriteLine($"Unreadable: {path}");
        }
    }

    public static void Delete(string folder, string id)
    {
        File.Delete(Path.Combine(folder, id + ".bin"));
        File.Delete(Path.Combine(folder, id + ".json"));
    }

    string PathOf(Entry e) => Path.Combine(folder, e.Slip.Id + ".bin");
    static bool IsName([NotNullWhen(true)] string? s) => s is { Length: 32 } && s.All(char.IsAsciiHexDigitLower);
    static Note.Lying Of(Slip s) => new(s.Id, s.Owner, s.Blob, s.Size, Math.Max(0, (long)(s.Until!.Value - DateTime.UtcNow).TotalSeconds));

    public bool Empty { get { lock (gate) return entries.Count == 0; } }
    public List<Note.Lying> All { get { lock (gate) return [.. entries.Values.Where(e => e.Slip.Until > DateTime.UtcNow).Select(e => Of(e.Slip))]; } }

    void Save(Entry e)
    {
        var path = Path.ChangeExtension(PathOf(e), ".json");
        File.WriteAllBytes(path + ".new", JsonSerializer.SerializeToUtf8Bytes(e.Slip, SlipJson.Default.Slip));
        File.Move(path + ".new", path, true);
    }

    /// <summary>A tenth of the disk, and two gigabytes at least, stay free for the server itself. What is on its way counts as here.</summary>
    long Free()
    {
        if (limit is { } given) return given - entries.Values.Sum(e => e.Slip.Size);
        var disk = new DriveInfo(Path.GetFullPath(folder));
        var coming = entries.Values.Where(e => e.Slip.Until is null).Sum(e => e.Slip.Size - (File.Exists(PathOf(e)) ? new FileInfo(PathOf(e)).Length : 0));
        return disk.AvailableFreeSpace - Math.Max(2_000_000_000, disk.TotalSize / 10) - coming;
    }

    /// <summary>Null when it is on the shelf now, else why not.</summary>
    public async Task<(string? Why, Note.Lying? New)> PutAsync(Socket socket, Stream stream, Note put, CancellationToken stop)
    {
        if (!IsName(put.Id) || put.Size <= 0 || put.Blob is not { Length: < 4096 } blob) return ("wrong", null);
        if ((put.Secret is { Length: 16 } secret ? Room.IdOf(secret) : put.Owner) is not { Length: 16 } owner) return ("wrong", null);
        Entry? entry;
        lock (gate)
        {
            if (entries.TryGetValue(put.Id, out entry))
            {
                if (entry.Slip.Owner != owner || entry.Slip.Size != put.Size) return ("wrong", null);
                if (entry.Slip.Until is not null) return (null, null);
                // It comes again because its last connection is dead, even if that is not known here yet.
                entry.Busy?.Dispose();
            }
            else
            {
                if (entries.Count >= Most) return ("many", null);
                if (put.Size > Free()) return ("space", null);
                entries[put.Id] = entry = new Entry(new Slip { Id = put.Id, Owner = owner, Blob = blob, Size = put.Size, Seconds = Math.Clamp(put.Seconds, 1, (long)Note.Longest.TotalSeconds) });
                Save(entry);
            }
            entry.Busy = socket;
        }
        try
        {
            FileStream? file = null;
            // The dead connection may still hold it for a moment.
            for (var i = 0; file is null; i++)
                try { file = new FileStream(PathOf(entry), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1); } catch (IOException) when (i < 50) { await Task.Delay(100, stop); }
            await using (file)
            {
                await Wire.SendAsync(stream, new Note { Kind = "ready", At = file.Length }, stop);
                var from = await Wire.ReadAsync(stream, stop);
                if (from.Kind != "from" || from.At < 0 || from.At > file.Length) return ("wrong", null);
                file.SetLength(from.At);
                file.Position = from.At;
                var buffer = new byte[256 * 1024];
                while (file.Position < put.Size)
                {
                    using var quiet = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    quiet.CancelAfter(TimeSpan.FromSeconds(60));
                    var n = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, put.Size - file.Position)), quiet.Token);
                    if (n == 0) throw new EndOfStreamException();
                    await file.WriteAsync(buffer.AsMemory(0, n), stop);
                }
                file.Flush(true);
            }
            lock (gate)
            {
                // Taken away in the meantime.
                if (!entries.ContainsKey(put.Id)) return ("gone", null);
                entry.Slip.Until = DateTime.UtcNow.AddSeconds(entry.Slip.Seconds);
                Save(entry);
                return (null, Of(entry.Slip));
            }
        }
        finally { lock (gate) { if (entry.Busy == socket) entry.Busy = null; entry.Seen = DateTime.UtcNow; } }
    }

    public async Task GetAsync(Stream stream, Note get, CancellationToken stop)
    {
        FileStream? file = null;
        lock (gate)
            if (get.Id is not null && entries.TryGetValue(get.Id, out var e) && e.Slip.Until > DateTime.UtcNow && get.At >= 0 && get.At <= e.Slip.Size)
                file = new FileStream(PathOf(e), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan) { Position = get.At };
        if (file is null) { await Wire.SendAsync(stream, new Note { Kind = "no", Why = "gone" }, stop); return; }
        await using (file)
        {
            await Wire.SendAsync(stream, new Note { Kind = "here", Size = file.Length }, stop);
            await file.CopyToAsync(stream, 256 * 1024, stop);
            // The reader hangs up when it has everything.
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(stop);
            quiet.CancelAfter(TimeSpan.FromMinutes(5));
            while (await stream.ReadAsync(new byte[16], quiet.Token) > 0) { }
        }
    }

    public bool Drop(Note drop)
    {
        lock (gate)
        {
            if (drop.Id is null || drop.Secret is not { Length: 16 } || !entries.TryGetValue(drop.Id, out var e) || e.Slip.Owner != Room.IdOf(drop.Secret)) return false;
            Remove(e);
            return true;
        }
    }

    /// <summary>The ids of what went.</summary>
    public List<string> Sweep()
    {
        lock (gate)
        {
            var old = entries.Values.Where(e => e.Slip.Until is { } until ? until <= DateTime.UtcNow : e.Busy is null && DateTime.UtcNow - e.Seen > Abandoned).ToList();
            foreach (var e in old) Remove(e);
            return [.. old.Select(e => e.Slip.Id)];
        }
    }

    void Remove(Entry e)
    {
        entries.Remove(e.Slip.Id);
        e.Busy?.Dispose();
        try { Delete(folder, e.Slip.Id); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Not removed: {x.Message}"); }
    }
}

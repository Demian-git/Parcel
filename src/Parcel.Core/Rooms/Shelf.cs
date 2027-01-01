using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Parcel.Core.Rooms;

/// <summary>What a file on the server is. Sealed: the server sees none of it, and the key least of all.</summary>
public sealed class Label
{
    public required string Name { get; set; }
    public required string By { get; set; }
    public int Files { get; set; }
    public long Total { get; set; }
    public required byte[] Key { get; set; }
}

/// <summary>Something somebody left in the room for everybody.</summary>
public sealed record Left(string Id, string Name, string By, bool Mine, int Files, long Total, DateTime Until, long Size)
{
    internal byte[] Key { get; init; } = [];
}

/// <summary>
/// The room's shelf: files lie encrypted on the server until their time is over, also when whoever put them there is away.
/// They are written as the same messages that go between two members, so both directions go on where they broke off.
/// </summary>
public sealed partial class Room
{
    readonly Dictionary<string, Left> shelf = [];
    readonly SemaphoreSlim uploading = new(1);

    /// <summary>What lies in the room, the newest first.</summary>
    public Left[] Shelf { get { lock (gate) return [.. shelf.Values.Where(l => l.Until > DateTime.UtcNow).OrderByDescending(l => l.Until)]; } }
    /// <summary>The longest the server keeps something. Zero: it keeps nothing.</summary>
    public TimeSpan Longest { get; private set; }

    void Stock(Note joined)
    {
        lock (gate) shelf.Clear();
        Longest = TimeSpan.FromSeconds(joined.Seconds);
    }

    void Lay(Note.Lying lying)
    {
        if (Seal.Open(key, lying.Blob, "shelf " + lying.Id) is not { } text || JsonSerializer.Deserialize(text, RoomJson.Default.Label) is not { Key.Length: 32 } label) return;
        static string Plain(string s) => new([.. s.Where(c => !char.IsControl(c)).Take(200)]);
        lock (gate) shelf[lying.Id] = new Left(lying.Id, Plain(label.Name), Plain(label.By), lying.Owner == Me, label.Files, label.Total, DateTime.UtcNow.AddSeconds(lying.Seconds), lying.Size) { Key = label.Key };
    }

    /// <summary>Leaves files and folders in the room for a while.</summary>
    public async Task LeaveAsync(IReadOnlyCollection<string> paths, TimeSpan time)
    {
        var items = await Task.Run(() => Transfer.List(paths));
        if (items.Count == 0) return;
        var (title, files) = Sum(items);
        var t = new Transfer { Outgoing = true, Name = title, Files = files, Total = items.Sum(i => i.Size), Items = items, Cut = CancellationTokenSource.CreateLinkedTokenSource(stop.Token), State = TransferState.Waiting };
        lock (gate) transfers.Insert(0, t);
        Tell();
        _ = Task.Run(() => PutAsync(t, items, time, t.Cut.Token));
    }

    /// <summary>Gets something from the shelf.</summary>
    public void Fetch(Left left)
    {
        var fits = Fits(left.Total);
        var t = new Transfer { Name = left.Name, Files = left.Files, Total = left.Total, Cut = CancellationTokenSource.CreateLinkedTokenSource(stop.Token), State = TransferState.Waiting };
        lock (gate)
        {
            transfers.Insert(0, t);
            if (fits) t.Incoming = new Incoming(downloads); else End(t, TransferState.Failed, "이 PC에 남은 공간이 모자랍니다.");
        }
        Tell();
        if (fits) _ = Task.Run(() => GetAsync(t, left, t.Cut.Token));
    }

    /// <summary>Takes away what this PC put there.</summary>
    public async Task RemoveAsync(Left left)
    {
        try
        {
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var stream = await AskAsync(new Note { Kind = "drop", Room = room, Id = left.Id, Secret = secret }, soon.Token);
            await Wire.ReadAsync(stream, soon.Token);
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or OperationCanceledException) { }
    }

    async Task<NetworkStream> AskAsync(Note note, CancellationToken ct)
    {
        var stream = new NetworkStream(await DialServerAsync(false, ct), true);
        try { await Wire.ReadAsync(stream, ct); await Wire.SendAsync(stream, note, ct); return stream; }
        catch { await stream.DisposeAsync(); throw; }
    }

    /// <summary>The messages a list of files becomes: the same each time, so that an upload can go on in the middle.</summary>
    static IEnumerable<(Transfer.Item? Item, byte[]? Head, long At, int Size)> Plan(List<Transfer.Item> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var head = JsonSerializer.SerializeToUtf8Bytes(new Word { Kind = "item", Item = i, Path = item.Path, Size = item.Size, Time = item.Time, Dir = item.Dir }, RoomJson.Default.Word);
            yield return (item, head, 0, head.Length);
            for (long at = 0; at < item.Size;)
            {
                var size = (int)Math.Min(item.Size - at, Tunnel.Most - 1);
                yield return (item, null, at, size);
                at += size;
            }
        }
        yield return (null, null, 0, 0);
    }

    async Task PutAsync(Transfer t, List<Transfer.Item> items, TimeSpan time, CancellationToken ct)
    {
        var secretKey = RandomNumberGenerator.GetBytes(32);
        var label = new Label { Name = t.Name, By = name, Files = t.Files, Total = t.Total, Key = secretKey };
        var blob = Seal.Close(key, JsonSerializer.SerializeToUtf8Bytes(label, RoomJson.Default.Label), "shelf " + t.Id);
        var size = Plan(items).Sum(p => Tunnel.SizeOf(p.Size));
        try
        {
            await uploading.WaitAsync(ct);
            try { await AgainAsync(t, OnceAsync, ct); } finally { uploading.Release(); }
        }
        catch (OperationCanceledException) { }
        // Stopped half way: what is on the server already is of no use.
        if (t.State != TransferState.Done && !stop.IsCancellationRequested) await RemoveAsync(new Left(t.Id, "", "", true, 0, 0, default, 0));

        async Task<string?> OnceAsync()
        {
            await using var stream = await AskAsync(new Note { Kind = "put", Room = room, Id = t.Id, Secret = secret, Blob = blob, Size = size, Seconds = (long)time.TotalSeconds }, ct);
            var ready = await Wire.ReadAsync(stream, ct);
            if (ready.Kind == "stored") return null;
            if (ready.Kind != "ready") return ready.Why switch
            {
                "space" => "서버에 남은 공간이 모자랍니다.",
                "room" => "서버에 이 방이 없습니다.",
                "off" => "이 서버는 파일을 올려 둘 수 없게 설정돼 있습니다.",
                _ => "서버가 거절했습니다.",
            };
            // Up to the last whole message that is there.
            var (skip, at, done) = (0, 0L, 0L);
            foreach (var p in Plan(items))
            {
                if (at + Tunnel.SizeOf(p.Size) > ready.At) break;
                at += Tunnel.SizeOf(p.Size);
                if (p.Head is null) done += p.Size;
                skip++;
            }
            await Wire.SendAsync(stream, new Note { Kind = "from", At = at }, ct);
            Interlocked.Exchange(ref t.done, done);
            lock (gate) if (!t.Over) t.State = TransferState.Running;
            Tell();

            using var tunnel = Tunnel.Onto(stream, secretKey, (ulong)skip);
            var buffer = new byte[Tunnel.Most];
            FileStream? file = null;
            try
            {
                foreach (var (item, head, from, count) in Plan(items).Skip(skip))
                {
                    ct.ThrowIfCancellationRequested();
                    if (item is null) { await tunnel.SendAsync(3, default, ct); break; }
                    if (head is not null) { file?.Dispose(); file = null; await tunnel.SendAsync(1, head, ct); continue; }
                    try
                    {
                        if (file is null)
                        {
                            file = new FileStream(item.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                            if (file.Length != item.Size || File.GetLastWriteTimeUtc(item.Full) != item.Time) return $"올리기 전에 파일이 바뀌었습니다: {item.Path}";
                            file.Position = from;
                        }
                        if (await file.ReadAtLeastAsync(buffer.AsMemory(0, count), count, false, ct) < count) return $"올리는 중에 파일이 바뀌었습니다: {item.Path}";
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"파일을 읽지 못했습니다: {item.Path}"; }
                    await tunnel.SendAsync(2, buffer.AsMemory(0, count), ct);
                    Interlocked.Add(ref t.done, count);
                }
                return (await Wire.ReadAsync(stream, ct)).Kind == "stored" ? null : "서버가 저장하지 못했습니다.";
            }
            finally { file?.Dispose(); }
        }
    }

    async Task GetAsync(Transfer t, Left left, CancellationToken ct)
    {
        var (at, count, into) = (0L, 0UL, t.Incoming!);
        try { await AgainAsync(t, OnceAsync, ct); } catch (OperationCanceledException) { }

        async Task<string?> OnceAsync()
        {
            await using var stream = await AskAsync(new Note { Kind = "get", Room = room, Id = left.Id, At = at }, ct);
            if ((await Wire.ReadAsync(stream, ct)).Kind != "here") return "시간이 지났거나 올린 사람이 지웠습니다.";
            lock (gate) if (!t.Over) t.State = TransferState.Running;
            Tell();
            using var tunnel = Tunnel.Onto(stream, left.Key, count);
            try
            {
                while (at < left.Size)
                {
                    var (kind, body) = await tunnel.ReadAsync(ct);
                    lock (gate)
                    {
                        if (t.Over) return null;
                        if (kind == 3) return null;
                        try
                        {
                            if (kind == 2) { into.Write(body.Span); Interlocked.Add(ref t.done, body.Length); }
                            else if (JsonSerializer.Deserialize(body.Span, RoomJson.Default.Word) is { } item) into.Begin(item);
                        }
                        // A full disk or a forbidden folder does not pass by waiting.
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return "파일을 저장하지 못했습니다. " + e.Message; }
                    }
                    at += Tunnel.SizeOf(body.Length);
                    count = tunnel.Count;
                }
                return "올려 둔 파일이 온전하지 않습니다.";
            }
            catch (InvalidDataException) { return "올려 둔 파일이 온전하지 않습니다."; }
        }
    }

    /// <summary>Until it is through, or cannot be. Null from <paramref name="once"/>: done.</summary>
    async Task AgainAsync(Transfer t, Func<Task<string?>> once, CancellationToken ct)
    {
        for (var tries = 0; ; tries++)
        {
            var before = t.Done;
            try
            {
                var trouble = await once();
                lock (gate) End(t, trouble is null ? TransferState.Done : TransferState.Failed, trouble);
                Tell();
                return;
            }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                ct.ThrowIfCancellationRequested();
                if (t.Done > before) tries = 0;
                lock (gate) if (!t.Over) t.State = TransferState.Waiting;
                Tell();
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(20, 1 + 2 * tries)), ct);
            }
        }
    }
}

using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Parcel.Core.Rooms;

/// <summary>What a room server and an app say to each other. Blobs are sealed with the room's key, which the server does not have.</summary>
public sealed class Note
{
    public const int Version = 1;
    public const int DefaultPort = 8722;

    public required string Kind { get; set; }
    /// <summary>Hello: the server's version of this protocol.</summary>
    public int Speaks { get; set; }
    /// <summary>Hello: what a proof has to be made for.</summary>
    public byte[]? Nonce { get; set; }
    public string? Room { get; set; }
    /// <summary>Join: known to this member alone. The member's id is its hash, so nobody can take the place of another.</summary>
    public byte[]? Secret { get; set; }
    /// <summary>Join: that this member may open rooms on the server.</summary>
    public byte[]? Proof { get; set; }
    public string? Id { get; set; }
    public byte[]? Blob { get; set; }
    /// <summary>Joined: where the server sees this app, which is where others may reach it through its router.</summary>
    public string? Seen { get; set; }
    public List<Member>? Members { get; set; }
    /// <summary>Relay: two connections with the same token are joined.</summary>
    public string? Token { get; set; }
    public string? Why { get; set; }

    // Files that lie on the server for a while.
    public Lying? File { get; set; }
    public long Size { get; set; }
    public long At { get; set; }
    /// <summary>Put: how long it stays. Joined: the longest the server allows.</summary>
    public long Seconds { get; set; }

    /// <summary>A file on the server: only its size and its end are known there.</summary>
    public sealed record Lying(string Id, string Owner, byte[] Blob, long Size, long Seconds);

    public sealed record Member(string Id, byte[] Blob);
}

[JsonSerializable(typeof(Note))]
[JsonSerializable(typeof(Card))]
[JsonSerializable(typeof(Call))]
[JsonSerializable(typeof(Word))]
[JsonSerializable(typeof(Label))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
public partial class RoomJson : JsonSerializerContext;

/// <summary>Notes on a stream: a length of four bytes, then JSON.</summary>
public static class Wire
{
    const int Most = 64 * 1024;

    public static byte[] Pack(Note note)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(note, RoomJson.Default.Note);
        var all = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(all, body.Length);
        body.CopyTo(all, 4);
        return all;
    }

    public static ValueTask SendAsync(Stream stream, Note note, CancellationToken ct = default) => stream.WriteAsync(Pack(note), ct);

    public static async Task<Note> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        var head = new byte[4];
        await stream.ReadExactlyAsync(head, ct);
        var size = BinaryPrimitives.ReadInt32BigEndian(head);
        if (size is < 2 or > Most) throw new InvalidDataException("Not a room server.");
        var body = new byte[size];
        await stream.ReadExactlyAsync(body, ct);
        try { return JsonSerializer.Deserialize(body, RoomJson.Default.Note) ?? throw new InvalidDataException("Empty note."); }
        catch (JsonException e) { throw new InvalidDataException("Not a note.", e); }
    }
}

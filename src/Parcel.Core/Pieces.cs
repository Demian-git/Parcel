using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Parcel.Core;

/// <summary>A part of a file: where it starts, how long it is, and the first 16 bytes of its SHA-256.</summary>
public readonly record struct Piece(long At, int Size, UInt128 Hash);

/// <summary>
/// Cuts a file where its content says so, not at fixed places: what stayed the same gives the same pieces even when
/// something before it grew. A release carries the list of its pieces, and the app gets only those it does not have.
/// Another way of cutting would find nothing in common with the lists of older releases: then Head has to change too.
/// </summary>
public static class Pieces
{
    const int Least = 2 * 1024, Most = 64 * 1024, Entry = 20;
    const ulong Mask = 0xFFF8_0000_0000_0000; // 13 bits: about 8 KB after the least
    static ReadOnlySpan<byte> Head => "PCL1"u8;
    static readonly ulong[] Mix = MakeMix();

    static ulong[] MakeMix()
    {
        // SplitMix64: the same numbers on every device.
        var mix = new ulong[256];
        ulong seed = 0;
        for (var i = 0; i < mix.Length; i++)
        {
            var z = seed += 0x9E3779B97F4A7C15;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            mix[i] = z ^ (z >> 31);
        }
        return mix;
    }

    public static List<Piece> Cut(Stream file)
    {
        var pieces = new List<Piece>();
        var buffer = new byte[1024 * 1024];
        int from = 0, have = 0;
        long at = 0;
        while (true)
        {
            if (have - from < Most)
            {
                buffer.AsSpan(from, have - from).CopyTo(buffer);
                (have, from) = (have - from, 0);
                have += file.ReadAtLeast(buffer.AsSpan(have), buffer.Length - have, throwOnEndOfStream: false);
                if (have == 0) return pieces;
            }
            var rest = buffer.AsSpan(from, Math.Min(Most, have - from));
            var size = End(rest);
            pieces.Add(new Piece(at, size, Hash(rest[..size])));
            from += size;
            at += size;
        }
    }

    static int End(ReadOnlySpan<byte> rest)
    {
        ulong sum = 0;
        for (var i = Math.Max(0, Least - 64); i < rest.Length; i++)
        {
            sum = (sum << 1) + Mix[rest[i]];
            if (i >= Least && (sum & Mask) == 0) return i + 1;
        }
        return rest.Length;
    }

    public static UInt128 Hash(ReadOnlySpan<byte> piece)
    {
        Span<byte> sha = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(piece, sha);
        return BinaryPrimitives.ReadUInt128BigEndian(sha);
    }

    public static byte[] Write(List<Piece> pieces)
    {
        var list = new byte[Head.Length + pieces.Count * Entry];
        Head.CopyTo(list);
        var to = list.AsSpan(Head.Length);
        foreach (var piece in pieces)
        {
            BinaryPrimitives.WriteInt32BigEndian(to, piece.Size);
            BinaryPrimitives.WriteUInt128BigEndian(to[4..], piece.Hash);
            to = to[Entry..];
        }
        return list;
    }

    public static List<Piece> Read(ReadOnlySpan<byte> list)
    {
        if (!list.StartsWith(Head) || (list.Length - Head.Length) % Entry != 0) throw new InvalidDataException("업데이트의 조각 목록을 읽지 못했습니다.");
        var pieces = new List<Piece>();
        long at = 0;
        for (var from = list[Head.Length..]; from.Length > 0; from = from[Entry..])
        {
            var size = BinaryPrimitives.ReadInt32BigEndian(from);
            if (size is <= 0 or > Most) throw new InvalidDataException("업데이트의 조각 목록을 읽지 못했습니다.");
            pieces.Add(new Piece(at, size, BinaryPrimitives.ReadUInt128BigEndian(from[4..])));
            at += size;
        }
        return pieces;
    }
}

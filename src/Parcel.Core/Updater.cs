using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Parcel.Core;

public sealed record Update(Version Version, string File, string Sha256);

/// <summary>
/// New versions from the project's public GitHub releases; no account is needed. Each release carries
/// update.txt (version and SHA-256 of every file) with a signature. Only what is signed with the key
/// kept outside GitHub is accepted, so a stolen GitHub account is not enough to reach the devices.
/// Beside the file lies the list of its pieces, and only those that this version does not have are fetched.
/// </summary>
public sealed class Updater
{
    public const string Repository = "Demian-git/Parcel";
    public const string ReleasePage = "https://github.com/" + Repository + "/releases/latest";
    const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEupBXsJCBMNunSgebkwPcDchRL+4/RNQQHD5ugujp4knjYyqwD2wxmqQFaDIkuQue96oEdH0bxxsIy1/NH0VfeQ==";
    const int MaxFile = 200 * 1024 * 1024, MaxList = 2 * 1024 * 1024, Near = 32 * 1024;
    /// <summary>Of the list of pieces, which lies beside the file.</summary>
    public const string ListEnding = ".pieces";

    readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(10) };
    readonly string from, file;
    readonly byte[] key;

    public static Version Current
    {
        get { var v = typeof(Updater).Assembly.GetName().Version!; return new Version(v.Major, v.Minor, v.Build); }
    }

    public Updater(string file) : this(file, $"https://github.com/{Repository}/releases/", Convert.FromBase64String(PublicKey)) { }

    internal Updater(string file, string from, byte[] key)
    {
        (this.file, this.from, this.key) = (file, from, key);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Parcel");
    }

    /// <summary>The newer version, or null when this is the newest. Throws when that cannot be found out.</summary>
    public async Task<Update?> CheckAsync(CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var list = await Small("update.txt", limit.Token);
        var signature = await Small("update.txt.sig", limit.Token);
        if (!Signed(list, signature))
            throw new InvalidDataException("업데이트의 서명이 올바르지 않습니다.");

        // First line: version. Then "<sha256>  <file>", as sha256sum writes it.
        var lines = Encoding.UTF8.GetString(list).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var version = Version.Parse(lines[0]);
        if (version <= Current) return null;
        var hash = lines.Skip(1).Select(l => l.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .FirstOrDefault(p => p.Length == 2 && p[1] == file)?[0];
        return hash is null ? null : new Update(version, file, hash);
    }

    bool Signed(byte[] list, byte[] signature)
    {
        using var known = ECDsa.Create();
        known.ImportSubjectPublicKeyInfo(key, out _);
        return known.VerifyData(list, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
    }

    async Task<byte[]> Small(string name, CancellationToken ct)
    {
        using var answer = await http.GetAsync(from + "latest/download/" + name, HttpCompletionOption.ResponseHeadersRead, ct);
        answer.EnsureSuccessStatusCode();
        var buffer = new byte[16 * 1024];
        await using var stream = await answer.Content.ReadAsStreamAsync(ct);
        var size = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        return buffer[..size];
    }

    /// <summary>
    /// Saves the file at <paramref name="path"/>, only if it is exactly the signed one. What <paramref name="have"/>,
    /// the version in use, has already is taken from there; when that does not work out, everything is fetched.
    /// </summary>
    public async Task DownloadAsync(Update update, string path, string? have = null, Action<int>? percent = null, CancellationToken ct = default)
    {
        var part = path + ".part";
        try
        {
            if (have is null || !await Task.Run(() => Changes(update, have, part, percent, ct), ct))
                await Whole(update, part, percent, ct);
            File.Move(part, path, overwrite: true);
        }
        finally { File.Delete(part); }
    }

    string Address(Update update) => $"{from}download/v{update.Version}/{update.File}";

    async Task Whole(Update update, string part, Action<int>? percent, CancellationToken ct)
    {
        using var answer = await http.GetAsync(Address(update), HttpCompletionOption.ResponseHeadersRead, ct);
        answer.EnsureSuccessStatusCode();
        await using var stream = await answer.Content.ReadAsStreamAsync(ct);
        await using var output = new Growing(part, update, answer.Content.Headers.ContentLength ?? 0, percent);
        var buffer = new byte[81920];
        while (await stream.ReadAsync(buffer, ct) is var n and > 0) await output.Add(buffer.AsMemory(0, n), true, ct);
        output.Check();
    }

    /// <summary>False when the file could not be put together this way. The list needs no signature: the whole file is checked.</summary>
    async Task<bool> Changes(Update update, string have, string part, Action<int>? percent, CancellationToken ct)
    {
        try
        {
            List<Piece> pieces;
            using (var answer = await http.GetAsync(Address(update) + ListEnding, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!answer.IsSuccessStatusCode) return false;
                var list = new byte[MaxList + 1];
                await using var stream = await answer.Content.ReadAsStreamAsync(ct);
                var size = await stream.ReadAtLeastAsync(list, list.Length, throwOnEndOfStream: false, ct);
                if (size > MaxList) return false;
                pieces = Pieces.Read(list.AsSpan(0, size));
            }

            await using var old = new FileStream(have, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var known = new Dictionary<UInt128, Piece>();
            foreach (var piece in Pieces.Cut(old)) known.TryAdd(piece.Hash, piece);
            var runs = Runs(pieces, known);

            await using var output = new Growing(part, update, runs.Where(r => r.Fetch).Sum(r => r.Size), percent);
            var buffer = new byte[81920];
            var address = new Uri(Address(update));
            foreach (var run in runs)
            {
                if (!run.Fetch)
                {
                    foreach (var piece in pieces[run.First..run.End])
                    {
                        old.Position = known[piece.Hash].At;
                        await old.ReadExactlyAsync(buffer.AsMemory(0, piece.Size), ct);
                        await output.Add(buffer.AsMemory(0, piece.Size), false, ct);
                    }
                    continue;
                }
                using var ask = new HttpRequestMessage(HttpMethod.Get, address) { Headers = { Range = new(run.At, run.At + run.Size - 1) } };
                using var answer = await http.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, ct);
                if (answer.StatusCode != HttpStatusCode.PartialContent || answer.Content.Headers.ContentRange?.From != run.At) return false;
                // GitHub sends on to where the file lies; the next ones go there at once.
                address = answer.RequestMessage?.RequestUri ?? address;
                await using var stream = await answer.Content.ReadAsStreamAsync(ct);
                for (var left = run.Size; left > 0;)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct);
                    if (n == 0) return false;
                    await output.Add(buffer.AsMemory(0, n), true, ct);
                    left -= n;
                }
            }
            output.Check();
            return true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        { return false; }
    }

    readonly record struct Run(bool Fetch, int First, int End, long At, long Size);

    /// <summary>Neighbours together. A little that is there already is fetched too when that saves asking once more.</summary>
    static List<Run> Runs(List<Piece> pieces, Dictionary<UInt128, Piece> known)
    {
        var runs = new List<Run>();
        for (var i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            var run = new Run(!(known.TryGetValue(piece.Hash, out var k) && k.Size == piece.Size), i, i + 1, piece.At, piece.Size);
            if (run.Fetch && runs is [.., { Fetch: true } before, { Fetch: false, Size: < Near } between])
            {
                runs.RemoveRange(runs.Count - 2, 2);
                run = new Run(true, before.First, i + 1, before.At, before.Size + between.Size + run.Size);
            }
            else if (runs is [.., var last] && last.Fetch == run.Fetch)
            {
                runs.RemoveAt(runs.Count - 1);
                run = new Run(run.Fetch, last.First, i + 1, last.At, last.Size + run.Size);
            }
            runs.Add(run);
        }
        return runs;
    }

    /// <summary>The new file as it grows: how much of what is fetched is there, and whether it became the signed one.</summary>
    sealed class Growing(string path, Update update, long fetch, Action<int>? percent) : IAsyncDisposable
    {
        readonly FileStream output = File.Create(path);
        readonly IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size, fetched;
        int shown = -1;

        public async Task Add(ReadOnlyMemory<byte> bytes, bool isFetched, CancellationToken ct)
        {
            if ((size += bytes.Length) > MaxFile) throw new InvalidDataException("업데이트 파일이 너무 큽니다.");
            sha.AppendData(bytes.Span);
            await output.WriteAsync(bytes, ct);
            if (!isFetched) return;
            fetched += bytes.Length;
            var now = fetch > 0 ? (int)(fetched * 100 / fetch) : 0;
            if (now != shown) percent?.Invoke(shown = now);
        }

        public void Check()
        {
            if (!Convert.ToHexString(sha.GetHashAndReset()).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("받은 파일이 서명된 것과 다릅니다.");
        }

        public async ValueTask DisposeAsync() { await output.DisposeAsync(); sha.Dispose(); }
    }
}

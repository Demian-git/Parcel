using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Parcel.Core;
using Xunit;

namespace Parcel.Tests;

public sealed class UpdaterTests : IDisposable
{
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly HttpListener server = new();
    readonly Dictionary<string, byte[]> files = [];
    readonly string url, folder = Directory.CreateTempSubdirectory().FullName;

    bool ranges = true;
    long sent;

    public UpdaterTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        server.Prefixes.Add(url);
        server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                var c = await server.GetContextAsync();
                try
                {
                    if (files.TryGetValue(c.Request.Url!.AbsolutePath[1..], out var body))
                    {
                        if (ranges && c.Request.Headers["Range"] is { } range)
                        {
                            var ends = range["bytes=".Length..].Split('-').Select(int.Parse).ToArray();
                            c.Response.StatusCode = 206;
                            c.Response.Headers["Content-Range"] = $"bytes {ends[0]}-{ends[1]}/{body.Length}";
                            body = body[ends[0]..(ends[1] + 1)];
                        }
                        if (c.Request.Url.AbsolutePath.EndsWith(".exe")) sent += body.Length;
                        c.Response.OutputStream.Write(body);
                    }
                    else c.Response.StatusCode = 404;
                    c.Response.Close();
                }
                // The app hung up on an answer it has no use for: Windows tells so here, Linux does not.
                catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException) { c.Response.Abort(); }
            }
        });
    }

    Updater Release(string version, byte[] exe, ECDsa? signer = null)
    {
        files[$"download/v{version}/Parcel.exe"] = exe;
        files["latest/download/update.txt"] = Encoding.UTF8.GetBytes($"{version}\n{Convert.ToHexString(SHA256.HashData(exe)).ToLower()}  Parcel.exe\n");
        files["latest/download/update.txt.sig"] = (signer ?? key).SignData(files["latest/download/update.txt"], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new Updater("Parcel.exe", url, key.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public async Task A_signed_newer_version_is_downloaded()
    {
        var exe = RandomNumberGenerator.GetBytes(300_000);
        var updater = Release("99.1.0", exe);
        var update = await updater.CheckAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new Version(99, 1, 0), update!.Version);
        var path = Path.Combine(folder, "new.exe");
        await updater.DownloadAsync(update, path, ct: TestContext.Current.CancellationToken);
        Assert.Equal(exe, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task The_same_or_an_older_version_is_no_update()
    {
        Assert.Null(await Release(Updater.Current.ToString(), [1]).CheckAsync(TestContext.Current.CancellationToken));
        Assert.Null(await Release("0.0.1", [1]).CheckAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Forged_releases_are_refused()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Assert.ThrowsAsync<InvalidDataException>(() => Release("99.0.0", [1], other).CheckAsync(TestContext.Current.CancellationToken));

        var updater = Release("99.0.0", [1, 2, 3]);
        var update = await updater.CheckAsync(TestContext.Current.CancellationToken);
        files["download/v99.0.0/Parcel.exe"] = [6, 6, 6];
        var path = Path.Combine(folder, "bad.exe");
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(update!, path, ct: TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(folder));
    }

    (Updater, string Have, byte[] Exe) Next()
    {
        var old = RandomNumberGenerator.GetBytes(3_000_000);
        var have = Path.Combine(folder, "old.exe");
        File.WriteAllBytes(have, old);
        // Something at the start grew, something in the middle went, something near the end is different.
        var exe = old[..100_000].Concat(RandomNumberGenerator.GetBytes(5_001)).Concat(old[100_000..1_500_000]).Concat(old[1_540_000..]).ToArray();
        RandomNumberGenerator.Fill(exe.AsSpan(2_900_000, 300));
        var updater = Release("99.2.0", exe);
        files["download/v99.2.0/Parcel.exe.pieces"] = Pieces.Write(Pieces.Cut(new MemoryStream(exe)));
        return (updater, have, exe);
    }

    async Task<byte[]> Get(Updater updater, string have, List<int>? shown = null)
    {
        var path = Path.Combine(folder, "new.exe");
        await updater.DownloadAsync((await updater.CheckAsync(TestContext.Current.CancellationToken))!, path, have, p => shown?.Add(p), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(path + ".part"));
        return File.ReadAllBytes(path);
    }

    [Fact]
    public async Task Only_what_changed_is_fetched()
    {
        var (updater, have, exe) = Next();
        var shown = new List<int>();
        Assert.Equal(exe, await Get(updater, have, shown));
        Assert.InRange(sent, 5_301, 200_000);
        Assert.Equal(100, shown[^1]);
    }

    [Fact]
    public async Task Everything_is_fetched_when_the_pieces_do_not_work_out()
    {
        var (updater, have, exe) = Next();
        var list = files["download/v99.2.0/Parcel.exe.pieces"];
        async Task Whole() { sent = 0; Assert.Equal(exe, await Get(updater, have)); Assert.True(sent >= exe.Length); }

        files.Remove("download/v99.2.0/Parcel.exe.pieces");
        await Whole();
        files["download/v99.2.0/Parcel.exe.pieces"] = [1, 2, 3];
        await Whole();
        // A list of another file: what comes out is not the signed one.
        files["download/v99.2.0/Parcel.exe.pieces"] = Pieces.Write(Pieces.Cut(new MemoryStream(exe[..2_000_000])));
        await Whole();
        files["download/v99.2.0/Parcel.exe.pieces"] = list;
        ranges = false;
        await Whole();
        ranges = true;
        File.Delete(have);
        await Whole();
    }

    [Fact]
    public async Task Forged_pieces_are_refused()
    {
        var (updater, have, _) = Next();
        var update = await updater.CheckAsync(TestContext.Current.CancellationToken);
        files["download/v99.2.0/Parcel.exe"] = RandomNumberGenerator.GetBytes(3_000_000);
        await Assert.ThrowsAsync<InvalidDataException>(() => updater.DownloadAsync(update!, Path.Combine(folder, "bad.exe"), have, ct: TestContext.Current.CancellationToken));
        Assert.Equal([have], Directory.GetFiles(folder));
    }

    [Fact]
    public void A_file_is_always_cut_the_same_way()
    {
        // Installed apps cut their own file and compare it with the list of a later release: this may never change.
        var file = new byte[300_000];
        for (var (i, x) = (0, 1u); i < file.Length; i++) { x = x * 1664525 + 1013904223; file[i] = (byte)(x >> 24); }
        var pieces = Pieces.Cut(new MemoryStream(file));
        Assert.Equal(pieces, Pieces.Read(Pieces.Write(pieces)));
        Assert.Equal(file.Length, pieces.Sum(p => p.Size));
        Assert.Equal("4F25296A9B0185CB3A006738989AD1A274A88EF322858DC32F2EA0741B62F67A", Convert.ToHexString(SHA256.HashData(Pieces.Write(pieces))));
    }

    public void Dispose()
    {
        server.Close();
        key.Dispose();
        Directory.Delete(folder, true);
    }
}

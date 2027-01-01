using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Parcel.Core;

public enum DriveState { Off, Starting, Resting, Active, Waiting, Failed }

/// <param name="Uploads">Files that are not on the server yet.</param>
public sealed record DriveStatus(DriveState State, int Uploads = 0, Trouble? Trouble = null);

/// <summary>
/// One drive letter. It keeps an rclone running while the drive is on, and tries again when that ends or the server is away.
/// rclone answers listings and free space from memory, and closes the connection by itself when nobody reads or writes:
/// then the server has nothing to do for this drive, and its disks can stop.
/// </summary>
public sealed class DriveMount(Rclone rclone, Places places, Settings settings, Server server, Drive drive) : IAsyncDisposable
{
    static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];
    static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };

    readonly Lock gate = new();
    CancellationTokenSource? stop;
    TaskCompletionSource again = new();
    Task loop = Task.CompletedTask;
    Process? process;
    Uri? control;
    AuthenticationHeaderValue? pass;
    volatile DriveStatus status = new(DriveState.Off);
    (DateTime When, Trouble What)? last;

    public Server Server => server;
    public Drive Drive => drive;
    public DriveStatus Status => status;
    public event Action? Changed;
    /// <summary>Nobody used it for as long as it may stay on then.</summary>
    public event Action? Unused;
    /// <summary>Called with each rclone that starts, to tie it to this program.</summary>
    public Action<Process>? Started { get; init; }

    string Remote => "parcel-" + drive.Id;
    /// <summary>X:, or on Linux a folder in place of a letter.</summary>
    public string Target => OperatingSystem.IsWindows() ? drive.Letter + ":" : Path.Combine(places.Work, "drives", drive.Letter);

    public void Start()
    {
        lock (gate)
        {
            if (stop is not null) return;
            stop = new CancellationTokenSource();
            var ct = stop.Token;
            var before = loop;
            loop = Task.Run(async () => { await before; await KeepAsync(ct); }, CancellationToken.None);
        }
    }

    /// <summary>For a drive that stays off: removes what older versions kept of files that were read.</summary>
    public void Tidy()
    {
        lock (gate) if (stop is null && loop.IsCompleted) loop = Task.Run(() => { ClearCache(places, drive); });
    }

    /// <summary>Do not wait any longer before the next try, as when the network came back.</summary>
    public void TryNow() => again.TrySetResult();

    /// <summary>Takes the drive away. Files that are still to be uploaded stay in the cache, and go on next time.</summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? source;
        lock (gate) (source, stop) = (stop, null);
        if (source is null) return;
        await source.CancelAsync();
        await loop;
        source.Dispose();
        ClearCache(places, drive);
        Set(new DriveStatus(DriveState.Off, Pending(places, drive)));
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    async Task KeepAsync(CancellationToken ct)
    {
        ClearCache(places, drive);
        for (var tries = 0; !ct.IsCancellationRequested; tries++)
        {
            again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var began = DateTime.UtcNow;
            Trouble trouble;
            try { trouble = await RunAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { trouble = new Trouble(TroubleKind.Other, "드라이브를 시작하지 못했습니다.", e.Message); }
            if (ct.IsCancellationRequested) break;
            if (DateTime.UtcNow - began > TimeSpan.FromMinutes(2)) tries = 0;
            Set(new DriveStatus(trouble.Passing ? DriveState.Waiting : DriveState.Failed, Pending(places, drive), Trouble: trouble));
            // What only the user can mend is tried again when they say so.
            var pause = trouble.Passing ? Pauses[Math.Min(tries, Pauses.Length - 1)] : Timeout.InfiniteTimeSpan;
            try { await again.Task.WaitAsync(pause, ct); } catch (TimeoutException) { } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Runs one rclone until it ends or the drive is turned off; tells why it ended.</summary>
    async Task<Trouble> RunAsync(CancellationToken ct)
    {
        last = null;
        Set(new DriveStatus(DriveState.Starting, Pending(places, drive)));
        if (KeyFiles.Problem(server.KeyFile) is { } problem) return problem;
        // The drive of a Parcel that ended just now takes a moment to go.
        for (var i = 0; i < 50 && Exists(); i++) await Task.Delay(100, ct);
        if (Exists()) return new Trouble(TroubleKind.Letter, $"{drive.Letter}: 는 다른 곳에서 쓰고 있습니다. 다른 문자를 고르세요.");
        if (!OperatingSystem.IsWindows()) Directory.CreateDirectory(Target);

        var config = Path.Combine(places.Configs, drive.Id + ".conf");
        var environment = await rclone.WriteConfigAsync(config, Remote, server, settings.Rest, ct);
        // Only this program can talk to its rclone: on this PC alone, with a password made for this run.
        var port = FreePort();
        var word = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        (environment["RCLONE_RC_USER"], environment["RCLONE_RC_PASS"]) = ("parcel", word);
        (control, pass) = (new Uri($"http://127.0.0.1:{port}/"), new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("parcel:" + word))));

        var tail = new Queue<string>();
        using var running = new Process { StartInfo = rclone.Start(Arguments(config, port), environment), EnableRaisingEvents = true };
        void Heard(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (tail) { tail.Enqueue(line); if (tail.Count > 30) tail.Dequeue(); }
            if (Trouble.Find(line) is { } heard) last = (DateTime.UtcNow, heard);
        }
        running.ErrorDataReceived += (_, e) => Heard(e.Data);
        running.OutputDataReceived += (_, e) => Heard(e.Data);
        running.Start();
        Started?.Invoke(running);
        running.BeginErrorReadLine();
        running.BeginOutputReadLine();
        try
        {
            var limit = DateTime.UtcNow.AddSeconds(60);
            while (!running.HasExited && !Exists())
            {
                if (DateTime.UtcNow > limit) return new Trouble(TroubleKind.Other, "드라이브가 준비되지 않습니다.", Said());
                await Task.Delay(100, ct);
            }
            if (!running.HasExited)
            {
                process = running;
                last = null;
                await RefreshAsync();
            }
            await WatchAsync(running, ct);
            await running.WaitForExitAsync(ct);
            return Trouble.Explain(Said());
        }
        finally
        {
            process = null;
            await EndAsync(running);
            try { File.Delete(config); } catch (IOException) { }
        }

        string Said() { lock (tail) return string.Join('\n', tail); }
    }

    IEnumerable<string> Arguments(string config, int port)
    {
        List<string> arguments =
        [
            "mount", $"{Remote}:{drive.Folder}", Target, "--config", config,
            // Nothing that is read is kept on this PC. What is saved waits here until it is on the server, and goes then.
            "--vfs-cache-mode", "writes", "--cache-dir", places.Cache, "--vfs-cache-max-age", "1s", "--vfs-cache-poll-interval", "5s",
            // Compare size and time only: the other way is a checksum of the whole file.
            "--vfs-fast-fingerprint",
            // Opening a folder asks for it many times within a moment. Later than that, as with F5 in Explorer, the server is asked again.
            "--dir-cache-time", "5s", "--poll-interval", "0",
            // rclone also hangs up on a connection that is only quiet for this long, so it is more than the rest.
            // One that died while the PC slept is given up by Windows before that, when it gets no answer.
            "--timeout", $"{settings.Rest + 30}s", "--contimeout", "15s",
            "--rc", "--rc-addr", $"127.0.0.1:{port}",
        ];
        if (OperatingSystem.IsWindows())
        {
            // As a network drive Windows neither indexes it nor puts a recycle bin and system folders on it.
            arguments.AddRange(["--network-mode", "--volname", Share(settings, server, drive)]);
            // All rights for this account, no others. The default would let programs on the drive not start.
            arguments.AddRange(["-o", "FileSecurity=D:P(A;;FA;;;OW)(A;;FA;;;SY)"]);
        }
        return arguments;
    }

    /// <summary>\\server\drive, which Explorer shows as "drive (\\server) (X:)". Two drives may not have the same.</summary>
    internal static string Share(Settings settings, Server server, Drive drive)
    {
        static string Clean(string s) => new string([.. s.Select(c => char.IsControl(c) || "\\/:*?\"<>|,;=+[]".Contains(c) ? '-' : c)]).Trim(' ', '.', '-') is { Length: > 0 } t ? t : "Parcel";
        static string Of(Server s, Drive d) => $@"\\{Clean(s.Title)}\{Clean(TitleOf(s, d))}";
        var share = Of(server, drive);
        return settings.Drives.Any(o => o.Drive != drive && Of(o.Server, o.Drive).Equals(share, StringComparison.OrdinalIgnoreCase)) ? $"{share} {drive.Letter}" : share;
    }

    /// <summary>The drive's own name, or else the last part of its folder.</summary>
    public static string TitleOf(Server server, Drive drive) =>
        drive.Name.Length > 0 ? drive.Name : drive.Folder.TrimEnd('/').Split('/')[^1] is { Length: > 0 } folder ? folder : drive.Folder.Length > 0 ? "/" : "홈";

    /// <summary>Asks Windows only for the list of letters: looking into the drive would wake the server.</summary>
    bool Exists() => OperatingSystem.IsWindows()
        ? Environment.GetLogicalDrives().Any(d => d.StartsWith(drive.Letter + ":", StringComparison.OrdinalIgnoreCase))
        : File.ReadLines("/proc/self/mounts").Any(l => l.Split(' ')[1] == Target);

    /// <summary>Looks at the running rclone again. Nothing of this goes to the server.</summary>
    public async Task RefreshAsync()
    {
        if (process is not { } running) return;
        try
        {
            var connected = Sockets.Connected(running.Id, server.Port);
            using var stats = await CallAsync("vfs/stats");
            var cache = stats.RootElement.GetProperty("diskCache");
            var uploads = cache.GetProperty("uploadsInProgress").GetInt32() + cache.GetProperty("uploadsQueued").GetInt32();
            // A failed try to reach the server is worth telling until it works again.
            var trouble = !connected && last is { } l && DateTime.UtcNow - l.When < TimeSpan.FromMinutes(2) ? l.What : null;
            if (connected) last = null;
            if (process == running) Set(new DriveStatus(connected ? DriveState.Active : DriveState.Resting, uploads, trouble));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { /* ending: the loop tells */ }
    }

    /// <summary>Until the drive ends, or nobody used it for so long that it is to be turned off.</summary>
    async Task WatchAsync(Process running, CancellationToken ct)
    {
        // When somebody used it last, as far as it shows: the connection is there from the first use until a rest after the last.
        var (used, began, was) = (Environment.TickCount64, Environment.TickCount64, false);
        while (!running.HasExited)
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(settings.Rest / 6.0, 0.5, 10)), ct);
            try
            {
                using var stats = await CallAsync("vfs/stats");
                // A file that is open for changes, or not on the server yet, is in use, also while nothing moves.
                var (now, rest) = (Environment.TickCount64, settings.Rest * 1000L);
                var connected = Sockets.Connected(running.Id, server.Port);
                if (connected && !was) began = now;
                if (connected || stats.RootElement.GetProperty("diskCache").GetProperty("files").GetInt32() > 0) used = now;
                // One that was there for much less was cut off by something else, and tells nothing about a rest. Seen only
                // now and then, a whole rest looks up to a third shorter.
                else if (was && used - began >= rest * 6 / 10) used -= rest;
                was = connected;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { continue; }
            if (settings.LimitOf(drive) is var limit and > 0 && Environment.TickCount64 - used >= limit * 1000L)
            {
                _ = Task.Run(() => Unused?.Invoke(), CancellationToken.None);
                return;
            }
        }
    }

    async Task<JsonDocument> CallAsync(string what)
    {
        using var ask = new HttpRequestMessage(HttpMethod.Post, new Uri(control!, what)) { Headers = { Authorization = pass } };
        using var answer = await Http.SendAsync(ask);
        answer.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await answer.Content.ReadAsStreamAsync());
    }

    async Task EndAsync(Process running)
    {
        if (running.HasExited) return;
        try
        {
            (await CallAsync("core/quit")).Dispose();
            await running.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or TimeoutException or JsonException)
        {
            try { running.Kill(); await running.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception x) when (x is InvalidOperationException or TimeoutException) { }
            if (!OperatingSystem.IsWindows()) try { Process.Start("fusermount3", ["-uz", Target]).WaitForExit(); } catch (System.ComponentModel.Win32Exception) { }
        }
    }

    void Set(DriveStatus now)
    {
        if (status == now) return;
        status = now;
        Changed?.Invoke();
    }

    static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>Files in the cache that never reached the server, also when the drive is off.</summary>
    public static int Pending(Places places, Drive drive)
    {
        var folder = Path.Combine(places.Cache, "vfsMeta", "parcel-" + drive.Id);
        if (!Directory.Exists(folder)) return 0;
        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                try
                {
                    using var meta = JsonDocument.Parse(File.ReadAllBytes(file));
                    if (meta.RootElement.TryGetProperty("Dirty", out var dirty) && dirty.ValueKind == JsonValueKind.True) count++;
                }
                catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return count;
    }

    /// <summary>For a drive that is off: gives back the space on this PC. Files not uploaded yet would be lost, so it refuses then.</summary>
    public static bool ClearCache(Places places, Drive drive)
    {
        if (Pending(places, drive) > 0) return false;
        foreach (var kind in new[] { "vfs", "vfsMeta" })
            try { Directory.Delete(Path.Combine(places.Cache, kind, "parcel-" + drive.Id), true); }
            catch (DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        return true;
    }
}

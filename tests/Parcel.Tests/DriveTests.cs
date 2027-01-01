using System.Diagnostics;
using System.Security.Cryptography;
using Parcel.Core;
using Xunit;

namespace Parcel.Tests;

/// <summary>
/// Real drives on a real SFTP server: on Windows letters through WinFsp, on Linux folders through FUSE.
/// One class for each test, as only classes run at the same time.
/// </summary>
public abstract class DriveTests : IAsyncDisposable
{
    protected readonly string home = Directory.CreateTempSubdirectory("parcel-home-").FullName;
    protected readonly Places places;
    protected readonly List<SftpServer> servers = [];
    protected Drives drives;

    protected DriveTests()
    {
        places = new Places(home);
        drives = new Drives(SftpServer.Rclone, places) { Settings = { RestSeconds = SftpServer.Idle } };
    }

    public static TheoryData<bool> Kinds => SftpServer.HasOpenSsh ? [true, false] : [false];

    protected SftpServer Serve(bool openSsh)
    {
        var server = new SftpServer(openSsh);
        servers.Add(server);
        return server;
    }

    static readonly Queue<string> Letters = new(["W", "V", "U", "T", "S", "R", "Q", "P", "O", "N", "M", "L"]);
    protected static string Letter()
    {
        // On Windows letters are shared by all tests, so each takes another. X is for the window's test.
        lock (Letters) { var letter = Letters.Dequeue(); Letters.Enqueue(letter); return letter; }
    }

    protected async Task<(DriveMount Mount, string Path)> MountAsync(SftpServer sftp, Server? server = null, string? folder = null)
    {
        if (server is null)
        {
            server = sftp.Server();
            Assert.Null((await drives.Check.ListAsync(server)).Trouble);
            await drives.PutAsync(server);
        }
        var drive = new Drive { Letter = Letter(), Name = "사진 " + Server.NewId(), Folder = folder ?? sftp.Remote };
        Assert.True(await drives.PutAsync(server, drive));
        var mount = drives[drive];
        await Until(() => mount.Status.State is DriveState.Active or DriveState.Resting or DriveState.Failed, mount);
        Assert.Null(mount.Status.Trouble);
        return (mount, mount.Target + Path.DirectorySeparatorChar);
    }

    protected static async Task Until(Func<bool> done, DriveMount mount, int seconds = 30)
    {
        var limit = Stopwatch.StartNew();
        while (!done())
        {
            if (limit.Elapsed.TotalSeconds > seconds) Assert.Fail("Still " + mount.Status);
            await Task.Delay(100);
            await mount.RefreshAsync();
        }
    }

    protected static void Lock(string key, string passphrase)
    {
        var start = new ProcessStartInfo("ssh-keygen", ["-q", "-p", "-P", "", "-N", passphrase, "-f", key]);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    public async ValueTask DisposeAsync()
    {
        await drives.DisposeAsync();
        foreach (var server in servers) server.Dispose();
        try { Directory.Delete(home, true); } catch (IOException) { }
    }
}

public sealed class RoundTripTests : DriveTests
{
    [Theory, MemberData(nameof(Kinds))]
    public async Task Files_go_both_ways_and_stay_the_same(bool openSsh)
    {
        var sftp = Serve(openSsh);
        var big = RandomNumberGenerator.GetBytes(30_000_000);
        File.WriteAllBytes(Path.Combine(sftp.Files, "big.bin"), big);
        var (mount, path) = await MountAsync(sftp);

        Assert.Equal(SHA256.HashData(big), SHA256.HashData(File.ReadAllBytes(path + "big.bin")));
        Directory.CreateDirectory(path + "새 폴더");
        File.WriteAllBytes(path + "새 폴더/복사본.bin", big);
        // The way editors save: a new file takes the place of the old one.
        File.WriteAllText(path + "글.txt", "처음");
        File.WriteAllText(path + "글.tmp", "나중");
        File.Move(path + "글.tmp", path + "글.txt", overwrite: true);
        File.Delete(path + "big.bin");
        await Until(() => mount.Status.Uploads == 0 && File.Exists(Path.Combine(sftp.Files, "글.txt")) && File.Exists(Path.Combine(sftp.Files, "새 폴더", "복사본.bin")), mount);

        Assert.Equal("나중", File.ReadAllText(Path.Combine(sftp.Files, "글.txt")));
        // A program that reads here and there, and one that changes the middle of a file.
        using (var some = File.OpenRead(path + "새 폴더/복사본.bin"))
            foreach (var at in new[] { 20_000_000, 5, 29_999_000 })
            {
                var part = new byte[1000];
                some.Position = at;
                some.ReadExactly(part);
                Assert.Equal(big[at..(at + 1000)], part);
            }
        using (var change = new FileStream(path + "새 폴더/복사본.bin", FileMode.Open, FileAccess.ReadWrite)) { change.Position = 10_000_000; change.Write("가운데"u8); }
        "가운데"u8.CopyTo(big.AsSpan(10_000_000));
        await Until(() => mount.Status.Uploads == 0 && File.ReadAllBytes(Path.Combine(sftp.Files, "새 폴더", "복사본.bin")).AsSpan().SequenceEqual(big), mount);
        // Once everything is on the server, this PC keeps nothing of it.
        await Until(() => Kept().Length == 0, mount);
        Assert.Equal(big, File.ReadAllBytes(path + "새 폴더/복사본.bin"));
        Assert.Empty(Kept());

        string[] Kept() => Directory.GetFiles(Path.Combine(places.Cache, "vfs"), "*", SearchOption.AllDirectories);
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(sftp.Files, "새 폴더", "복사본.bin")));
        Assert.False(File.Exists(Path.Combine(sftp.Files, "big.bin")));
        Assert.False(File.Exists(Path.Combine(sftp.Files, "글.tmp")));
    }
}

public sealed class TrayTests : DriveTests
{
    [Fact]
    public async Task A_drive_is_turned_off_when_nobody_uses_it()
    {
        var sftp = Serve(SftpServer.HasOpenSsh);
        File.WriteAllText(Path.Combine(sftp.Files, "a.txt"), "a");
        (drives.Settings.RestSeconds, drives.Settings.TraySeconds) = (3, 10);
        var (mount, path) = await MountAsync(sftp);
        await drives.SwitchAsync(mount.Drive, false);
        await drives.SwitchAsync(mount.Drive, true, fromTray: true);
        await Up();
        // Used now and then, it stays for longer than that.
        for (var i = 0; i < 4; i++) { await Task.Delay(4000); Assert.Equal("a", File.ReadAllText(path + "a.txt")); }
        // Somebody works on a file, and has not saved for a while.
        using (var open = new FileStream(path + "b.txt", FileMode.Create))
        {
            open.Write("half"u8);
            await Task.Delay(13000);
            Assert.True(mount.Drive.On);
            open.Write(" and half"u8);
        }
        var watch = Stopwatch.StartNew();
        for (; mount.Drive.On || mount.Status.State != DriveState.Off; await Task.Delay(100)) Assert.True(watch.Elapsed.TotalSeconds < 30, "It stays on.");
        Assert.InRange(watch.Elapsed.TotalSeconds, 8, 25);
        Assert.Equal("half and half", File.ReadAllText(Path.Combine(sftp.Files, "b.txt")));
        Assert.False(File.Exists(path + "a.txt"));
        Assert.False(SettingsFile.Load(places.Settings).Drives.Single().Drive.On);

        async Task Up() { for (var i = 0; mount.Status.State is not (DriveState.Active or DriveState.Resting); i++) { Assert.True(i < 300, mount.Status.ToString()); await Task.Delay(100); } }
    }
}

public sealed class QuietTests : DriveTests
{
    [Fact]
    public async Task A_quiet_connection_stays_for_the_whole_rest()
    {
        drives.Settings.RestSeconds = 42;
        var (mount, path) = await MountAsync(Serve(SftpServer.HasOpenSsh));
        Assert.Empty(Directory.GetFiles(path));
        for (var watch = Stopwatch.StartNew(); watch.Elapsed.TotalSeconds < 38; await Task.Delay(500))
        {
            await mount.RefreshAsync();
            Assert.True(mount.Status.State == DriveState.Active, $"{mount.Status} after {watch.Elapsed.TotalSeconds:0} s");
        }
        await Until(() => mount.Status.State == DriveState.Resting, mount, 15);
    }
}

public sealed class CutTests : DriveTests
{
    [Fact]
    public async Task A_connection_that_is_cut_off_turns_nothing_off_early()
    {
        (drives.Settings.RestSeconds, drives.Settings.IdleSeconds) = (15, 20);
        var sftp = Serve(SftpServer.HasOpenSsh);
        var (mount, _) = await MountAsync(sftp);
        var watch = Stopwatch.StartNew();
        sftp.Stop();
        sftp.Again();
        for (; mount.Drive.On; await Task.Delay(100)) Assert.True(watch.Elapsed.TotalSeconds < 35, "It stays on.");
        Assert.True(watch.Elapsed.TotalSeconds > 17, $"Off after {watch.Elapsed.TotalSeconds:0} s");

        // Used once, and the connection rests by itself: the time counts from the use and not from the rest.
        await drives.SwitchAsync(mount.Drive, true);
        await Until(() => mount.Status.State is DriveState.Active or DriveState.Resting, mount);
        for (watch.Restart(); mount.Drive.On; await Task.Delay(100)) Assert.True(watch.Elapsed.TotalSeconds < 30, "It stays on.");
        Assert.InRange(watch.Elapsed.TotalSeconds, 17, 27);
    }
}

public sealed class LimitTests : DriveTests
{
    [Fact]
    public async Task The_setting_says_when_a_drive_is_turned_off_and_may_say_never()
    {
        (drives.Settings.RestSeconds, drives.Settings.TraySeconds) = (3, 10);
        drives.OffAfter(0);
        var (mount, _) = await MountAsync(Serve(SftpServer.HasOpenSsh));
        await Task.Delay(13000);
        await mount.RefreshAsync();
        Assert.Equal((true, DriveState.Resting), (mount.Drive.On, mount.Status.State));
        // Another choice counts at once.
        drives.Settings.IdleSeconds = 10;
        for (var watch = Stopwatch.StartNew(); mount.Drive.On; await Task.Delay(100)) Assert.True(watch.Elapsed.TotalSeconds < 5, "It stays on.");
        await Until(() => mount.Status.State == DriveState.Off, mount);
    }
}

public sealed class RestTests : DriveTests
{
    [Theory, MemberData(nameof(Kinds))]
    public async Task An_unused_drive_lets_the_server_rest_and_wakes_by_itself(bool openSsh)
    {
        var sftp = Serve(openSsh);
        File.WriteAllText(Path.Combine(sftp.Files, "a.txt"), "a");
        File.WriteAllText(Path.Combine(sftp.Files, "b.txt"), "b");
        var (mount, path) = await MountAsync(sftp);
        Assert.Equal("a", File.ReadAllText(path + "a.txt"));
        await mount.RefreshAsync();
        Assert.Equal(DriveState.Active, mount.Status.State);

        var watch = Stopwatch.StartNew();
        while (mount.Status.State != DriveState.Resting)
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(SftpServer.Idle * 3), "The connection stays open.");
            await Task.Delay(500);
            await mount.RefreshAsync();
        }
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(100);
            await mount.RefreshAsync();
            Assert.Equal(DriveState.Resting, mount.Status.State);
        }
        Assert.Equal("b", File.ReadAllText(path + "b.txt"));
        await mount.RefreshAsync();
        Assert.Equal(DriveState.Active, mount.Status.State);

        // What others change shows when the folder is looked at again, with its new content.
        File.WriteAllText(Path.Combine(sftp.Files, "c.txt"), "c");
        File.WriteAllText(Path.Combine(sftp.Files, "a.txt"), "changed elsewhere");
        await Task.Delay(TimeSpan.FromSeconds(7));
        Assert.Equal(["a.txt", "b.txt", "c.txt"], Directory.GetFiles(path).Select(Path.GetFileName).Order());
        Assert.Equal("changed elsewhere", File.ReadAllText(path + "a.txt"));
    }
}

public sealed class PendingTests : DriveTests
{
    [Fact]
    public async Task What_was_not_uploaded_goes_on_after_the_drive_was_off_also_with_a_passphrase()
    {
        var sftp = Serve(SftpServer.HasOpenSsh);
        var server = sftp.Server();
        Lock(sftp.Key, "비밀 pass'word");
        server.Passphrase = Secret.Protect("비밀 pass'word");
        Assert.Null((await drives.Check.ListAsync(server)).Trouble);
        await drives.PutAsync(server);
        var (mount, path) = await MountAsync(sftp, server);

        File.WriteAllText(path + "늦은 파일.txt", "아직 안 올라감");
        // Gone before the upload, which starts 5 seconds after saving.
        sftp.Stop();
        await mount.StopAsync();
        Assert.False(File.Exists(Path.Combine(sftp.Files, "늦은 파일.txt")), "Uploaded too soon for this test.");
        Assert.Equal(1, mount.Status.Uploads);
        // Neither moving nor removing the drive may lose it.
        var drive = mount.Drive;
        Assert.False(await drives.RemoveAsync(server, drive));
        await mount.StopAsync();

        sftp.Again();
        // A new start of the program, which knows only what is on the disk.
        drives = new Drives(SftpServer.Rclone, places);
        drives.StartAll();
        await Until(() => File.Exists(Path.Combine(sftp.Files, "늦은 파일.txt")), drives.All.Single());
        await Until(() => drives.All.Single().Status is { State: DriveState.Active or DriveState.Resting, Uploads: 0 }, drives.All.Single());
        Assert.Equal("아직 안 올라감", File.ReadAllText(Path.Combine(sftp.Files, "늦은 파일.txt")));
        Assert.True(await drives.RemoveAsync(drives.Settings.Servers[0]));
        Assert.Empty(Directory.GetDirectories(Path.Combine(places.Cache, "vfs")));
    }
}

public sealed class SeveralTests : DriveTests
{
    [Fact]
    public async Task Several_servers_have_several_drives_at_once()
    {
        var (one, two) = (Serve(SftpServer.HasOpenSsh), Serve(false));
        Directory.CreateDirectory(Path.Combine(one.Files, "안쪽"));
        File.WriteAllText(Path.Combine(one.Files, "안쪽", "1.txt"), "하나");
        File.WriteAllText(Path.Combine(two.Files, "2.txt"), "둘");
        var a = await MountAsync(one);
        var b = await MountAsync(one, a.Mount.Server, (one.Remote + "/안쪽").TrimStart(one.Remote.Length == 0 ? '/' : '\0'));
        var c = await MountAsync(two);
        Assert.Equal("하나", File.ReadAllText(b.Path + "1.txt"));
        Assert.Equal("둘", File.ReadAllText(c.Path + "2.txt"));

        await drives.SwitchAsync(b.Mount.Drive, false);
        Assert.False(File.Exists(b.Path + "1.txt"));
        Assert.True(File.Exists(Path.Combine(a.Path, "안쪽", "1.txt")));
        await drives.SwitchAsync(b.Mount.Drive, true);
        await Until(() => File.Exists(b.Path + "1.txt"), b.Mount);
    }
}

public sealed class AwayTests : DriveTests
{
    [Fact]
    public async Task A_server_that_was_away_is_found_again()
    {
        var sftp = Serve(SftpServer.HasOpenSsh);
        var server = sftp.Server();
        Assert.Null((await drives.Check.ListAsync(server)).Trouble);
        var hostKey = Path.Combine(home, "host");
        File.Copy(sftp.HostKeyFile, hostKey);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hostKey, UnixFileMode.UserRead);
        var key = Path.Combine(home, "key");
        File.Copy(sftp.Key, key);
        server.KeyFile = key;
        sftp.Dispose();
        servers.Remove(sftp);

        await drives.PutAsync(server);
        var drive = new Drive { Letter = Letter() };
        await drives.PutAsync(server, drive);
        await Until(() => drives[drive].Status.State == DriveState.Waiting, drives[drive]);
        Assert.Equal(TroubleKind.Unreachable, drives[drive].Status.Trouble!.Kind);

        using var back = new SftpServer(SftpServer.HasOpenSsh, hostKey, sftp.Port);
        File.Copy(back.Key, key, overwrite: true);
        drives.TryNow();
        await Until(() => drives[drive].Status.State is DriveState.Active or DriveState.Resting, drives[drive]);
        await drives.StopAllAsync();
    }
}

public sealed class GivenTests : DriveTests
{
    [Theory, MemberData(nameof(Kinds))]
    public async Task Folders_that_were_given_are_found(bool openSsh)
    {
        var sftp = Serve(openSsh);
        var server = sftp.Server();
        Assert.Null((await drives.Check.ListAsync(server)).Trouble);
        var given = await GivenFolders.FindAsync(server);
        // One that only speaks SFTP says so.
        if (!openSsh) { Assert.Contains("허용하지 않습니다", given.Trouble?.Text); Assert.Empty(given.Folders); return; }
        Assert.Null(given.Trouble);
        Assert.True(given.Whole);
        Assert.Contains(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), given.Folders);
        Assert.Equal(given.Folders.Distinct(), given.Folders);
        Assert.DoesNotContain(given.Folders, f => f == "/" || new[] { "/etc", "/usr", "/proc", "/sys", "/dev", "/run", "/tmp", "/var/log" }.Any(s => f == s || f.StartsWith(s + "/")));
        // One disk alone, also with a name a shell would stumble over. Only the topmost, and only two levels.
        var disk = Path.Combine(sftp.Files, "디스크 a'b $(x)");
        Directory.CreateDirectory(Path.Combine(disk, "가족 사진", "2026"));
        Directory.CreateDirectory(Path.Combine(disk, "b"));
        File.WriteAllText(Path.Combine(disk, "글.txt"), "x");
        given = await GivenFolders.FindAsync(server, disk);
        Assert.Equal([Path.Combine(disk, "b"), Path.Combine(disk, "가족 사진")], given.Folders.Order(StringComparer.Ordinal));

        server.KeyFile = KeyFiles.Create(Path.Combine(home, "strange"));
        Assert.Equal(TroubleKind.KeyRefused, (await GivenFolders.FindAsync(server)).Trouble?.Kind);
    }
}

public sealed class CheckTests : DriveTests
{
    [Theory, MemberData(nameof(Kinds))]
    public async Task The_check_says_what_is_wrong(bool openSsh)
    {
        var sftp = Serve(openSsh);
        Directory.CreateDirectory(Path.Combine(sftp.Files, "영화"));
        Directory.CreateDirectory(Path.Combine(sftp.Files, ".숨김"));
        var server = sftp.Server();
        File.WriteAllText(Path.Combine(sftp.Files, "메모.txt"), "x");
        var (folders, files, trouble) = await drives.Check.ListAsync(server, sftp.Remote);
        Assert.Null(trouble);
        Assert.Equal(["영화", ".숨김"], folders);
        Assert.Equal(["메모.txt"], files);
        Assert.StartsWith("ECDSA 256 SHA256:", ServerCheck.Fingerprint(server.HostKeys));

        async Task Is(TroubleKind kind, Action<Server> change, string path = "")
        {
            var other = sftp.Server();
            other.HostKeys = server.HostKeys;
            change(other);
            Assert.Equal(kind, (await drives.Check.ListAsync(other, path)).Trouble?.Kind);
        }
        var strange = KeyFiles.Create(Path.Combine(home, "strange"));
        var locked = KeyFiles.Create(Path.Combine(home, "locked"));
        Lock(locked, "x");
        await Task.WhenAll(
            Is(TroubleKind.KeyRefused, s => s.KeyFile = strange),
            Is(TroubleKind.HostKeyChanged, s => s.HostKeys = string.Join(' ', File.ReadAllText(strange + ".pub").Split(' ')[..2])),
            Is(TroubleKind.Passphrase, s => s.KeyFile = locked),
            Is(TroubleKind.Passphrase, s => (s.KeyFile, s.Passphrase) = (locked, Secret.Protect("y"))),
            Is(TroubleKind.KeyFile, s => s.KeyFile = strange + ".pub"),
            Is(TroubleKind.KeyFile, s => s.KeyFile = Path.Combine(home, "none")),
            Is(TroubleKind.Unreachable, s => s.Port = 1),
            Is(TroubleKind.Unreachable, s => s.Host = "parcel.invalid"),
            Is(TroubleKind.Folder, _ => { }, sftp.Remote + "/없는 폴더"));
        Assert.Empty(Directory.GetFiles(places.Configs));
    }
}

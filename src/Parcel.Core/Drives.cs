using System.Diagnostics;

namespace Parcel.Core;

/// <summary>All servers and drives, and what happens when they change.</summary>
public sealed class Drives : IAsyncDisposable
{
    readonly Rclone rclone;
    readonly Places places;
    readonly Action<Process>? started;
    readonly Dictionary<string, DriveMount> mounts = [];

    public Settings Settings { get; }
    public ServerCheck Check { get; }
    public event Action? Changed;

    public Drives(Rclone rclone, Places places, Action<Process>? started = null)
    {
        (this.rclone, this.places, this.started) = (rclone, places, started);
        Settings = SettingsFile.Load(places.Settings);
        Check = new ServerCheck(rclone, places.Configs);
        foreach (var (server, drive) in Settings.Drives) Add(server, drive);
    }

    public DriveMount this[Drive drive] => mounts[drive.Id];
    public IEnumerable<DriveMount> All => mounts.Values;

    void Add(Server server, Drive drive)
    {
        var mount = new DriveMount(rclone, places, Settings, server, drive) { Started = started };
        mount.Changed += () => Changed?.Invoke();
        mounts[drive.Id] = mount;
    }

    public void Save() => SettingsFile.Save(places.Settings, Settings);

    public void StartAll()
    {
        foreach (var mount in mounts.Values.Where(m => m.Drive.On)) mount.Start();
    }

    public Task StopAllAsync() => Task.WhenAll(mounts.Values.Select(m => m.StopAsync()));

    public void TryNow() { foreach (var mount in mounts.Values) mount.TryNow(); }

    public Task RefreshAsync() => Task.WhenAll(mounts.Values.Select(m => m.RefreshAsync()));

    public async Task SwitchAsync(Drive drive, bool on)
    {
        drive.On = on;
        Save();
        if (on) this[drive].Start(); else await this[drive].StopAsync();
        Changed?.Invoke();
    }

    /// <summary>
    /// A server that is new, or whose fields were edited in a copy with the same id. Its drives start over when what they connect with changed.
    /// </summary>
    public async Task PutAsync(Server edited)
    {
        if (Settings.Servers.FirstOrDefault(s => s.Id == edited.Id) is not { } server) Settings.Servers.Add(edited);
        else
        {
            foreach (var drive in server.Drives) await this[drive].StopAsync();
            (server.Name, server.Host, server.Port, server.User) = (edited.Name, edited.Host, edited.Port, edited.User);
            (server.KeyFile, server.Passphrase, server.HostKeys) = (edited.KeyFile, edited.Passphrase, edited.HostKeys);
            foreach (var drive in server.Drives.Where(d => d.On)) this[drive].Start();
        }
        Save();
        Changed?.Invoke();
    }

    /// <summary>A drive that is new, or edited in a copy with the same id. False: files are still to be uploaded to the old folder.</summary>
    public async Task<bool> PutAsync(Server server, Drive edited)
    {
        if (server.Drives.FirstOrDefault(d => d.Id == edited.Id) is not { } drive)
        {
            server.Drives.Add(edited);
            Add(server, edited);
            drive = edited;
        }
        else
        {
            await this[drive].StopAsync();
            var moved = drive.Folder != edited.Folder;
            if (moved && !DriveMount.ClearCache(places, drive))
            {
                if (drive.On) this[drive].Start();
                return false;
            }
            (drive.Letter, drive.Name, drive.Folder) = (edited.Letter, edited.Name, edited.Folder);
        }
        Save();
        if (drive.On) this[drive].Start();
        Changed?.Invoke();
        return true;
    }

    /// <summary>False: files are still to be uploaded, and would be lost.</summary>
    public async Task<bool> RemoveAsync(Server server, Drive drive)
    {
        await this[drive].StopAsync();
        if (!DriveMount.ClearCache(places, drive))
        {
            if (drive.On) this[drive].Start();
            return false;
        }
        server.Drives.Remove(drive);
        mounts.Remove(drive.Id);
        Save();
        Changed?.Invoke();
        return true;
    }

    public async Task<bool> RemoveAsync(Server server)
    {
        foreach (var drive in server.Drives.ToList())
            if (!await RemoveAsync(server, drive)) return false;
        Settings.Servers.Remove(server);
        Save();
        Changed?.Invoke();
        return true;
    }

    /// <summary>After the cache size or listing time changed: running drives take it up.</summary>
    public async Task RestartAsync()
    {
        Save();
        await StopAllAsync();
        StartAll();
    }

    /// <summary>X, Y, Z, W first, then the rest from the end. A to C stay for Windows.</summary>
    public IEnumerable<string> FreeLetters(Drive? own = null)
    {
        var taken = Settings.Drives.Where(d => d.Drive.Id != own?.Id).Select(d => d.Drive.Letter).ToHashSet();
        if (OperatingSystem.IsWindows())
            foreach (var used in Environment.GetLogicalDrives().Select(d => d[..1].ToUpperInvariant()).Where(l => l != own?.Letter)) taken.Add(used);
        return "XYZWVUTSRQPONMLKJIHGFED".Select(c => c.ToString()).Where(l => !taken.Contains(l));
    }

    public async ValueTask DisposeAsync() => await StopAllAsync();
}

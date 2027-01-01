using System.Diagnostics;

namespace Parcel.Core;

/// <summary>All servers with their drives and ports, and what happens when they change.</summary>
public sealed class Drives : IAsyncDisposable
{
    readonly Rclone rclone;
    readonly Places places;
    readonly Action<Process>? started;
    readonly Dictionary<string, DriveMount> mounts = [];
    readonly Dictionary<string, ForwardMount> forwards = [];
    /// <summary>For each server with ports.</summary>
    readonly Dictionary<string, SharedLink> links = [];

    public Settings Settings { get; }
    public ServerCheck Check { get; }
    public event Action? Changed;

    public Drives(Rclone rclone, Places places, Action<Process>? started = null)
    {
        (this.rclone, this.places, this.started) = (rclone, places, started);
        Settings = SettingsFile.Load(places.Settings);
        Check = new ServerCheck(rclone, places.Configs);
        foreach (var (server, drive) in Settings.Drives) Add(server, drive);
        foreach (var server in Settings.Servers) foreach (var forward in server.Forwards) Add(server, forward);
    }

    public DriveMount this[Drive drive] => mounts[drive.Id];
    public ForwardMount this[Forward forward] => forwards[forward.Id];
    public IEnumerable<DriveMount> All => mounts.Values;

    void Add(Server server, Drive drive)
    {
        var mount = new DriveMount(rclone, places, Settings, server, drive) { Started = started };
        mount.Changed += () => Changed?.Invoke();
        mounts[drive.Id] = mount;
    }

    void Add(Server server, Forward forward)
    {
        if (!links.TryGetValue(server.Id, out var link)) links[server.Id] = link = new SharedLink(server, Settings);
        var mount = new ForwardMount(link, forward);
        mount.Changed += () => Changed?.Invoke();
        forwards[forward.Id] = mount;
    }

    public void Save() => SettingsFile.Save(places.Settings, Settings);

    public void StartAll()
    {
        foreach (var mount in mounts.Values)
            if (mount.Drive.On) mount.Start(); else mount.Tidy();
        foreach (var forward in forwards.Values.Where(f => f.Forward.On)) forward.Start();
    }

    public async Task StopAllAsync()
    {
        await Task.WhenAll([.. mounts.Values.Select(m => m.StopAsync()), .. forwards.Values.Select(f => f.StopAsync())]);
        foreach (var link in links.Values) link.Reset();
    }

    public void TryNow()
    {
        foreach (var mount in mounts.Values) mount.TryNow();
        foreach (var link in links.Values) link.Refresh();
        foreach (var forward in forwards.Values) forward.TryNow();
    }

    /// <summary>How long a connection may lie unused. Drives that are on start over with it, but for those from the tray, which have their own.</summary>
    public async Task IdleAsync(int seconds)
    {
        if (Settings.IdleSeconds == seconds) return;
        Settings.IdleSeconds = seconds;
        Save();
        foreach (var link in links.Values) link.Recount();
        var on = mounts.Values.Where(m => m.Drive is { On: true, FromTray: false }).ToList();
        await Task.WhenAll(on.Select(m => m.StopAsync()));
        foreach (var mount in on.Where(m => m.Drive.On && mounts.ContainsValue(m))) mount.Start();
        Changed?.Invoke();
    }

    public Task RefreshAsync() => Task.WhenAll(mounts.Values.Select(m => m.RefreshAsync()));

    public async Task SwitchAsync(Drive drive, bool on, bool fromTray = false)
    {
        (drive.On, drive.FromTray) = (on, on && fromTray);
        Save();
        if (on) this[drive].Start(); else await this[drive].StopAsync();
        Changed?.Invoke();
    }

    public async Task SwitchAsync(Forward forward, bool on)
    {
        forward.On = on;
        Save();
        if (on) this[forward].Start(); else await this[forward].StopAsync();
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
            foreach (var forward in server.Forwards) await this[forward].StopAsync();
            if (links.TryGetValue(server.Id, out var link)) link.Reset();
            (server.Name, server.Host, server.Port, server.User) = (edited.Name, edited.Host, edited.Port, edited.User);
            (server.KeyFile, server.Passphrase, server.HostKeys) = (edited.KeyFile, edited.Passphrase, edited.HostKeys);
            foreach (var drive in server.Drives.Where(d => d.On)) this[drive].Start();
            foreach (var forward in server.Forwards.Where(f => f.On)) this[forward].Start();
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

    /// <summary>A port that is new, or edited in a copy with the same id.</summary>
    public async Task PutAsync(Server server, Forward edited)
    {
        if (server.Forwards.FirstOrDefault(f => f.Id == edited.Id) is not { } forward)
        {
            server.Forwards.Add(edited);
            Add(server, edited);
            forward = edited;
        }
        else
        {
            await this[forward].StopAsync();
            (forward.Name, forward.Remote, forward.Local) = (edited.Name, edited.Remote, edited.Local);
        }
        Save();
        if (forward.On) this[forward].Start();
        Changed?.Invoke();
    }

    public async Task RemoveAsync(Server server, Forward forward)
    {
        await this[forward].StopAsync();
        server.Forwards.Remove(forward);
        forwards.Remove(forward.Id);
        Save();
        Changed?.Invoke();
    }

    public async Task<bool> RemoveAsync(Server server)
    {
        foreach (var drive in server.Drives.ToList())
            if (!await RemoveAsync(server, drive)) return false;
        foreach (var forward in server.Forwards.ToList()) await RemoveAsync(server, forward);
        if (links.Remove(server.Id, out var link)) link.Dispose();
        Settings.Servers.Remove(server);
        Save();
        Changed?.Invoke();
        return true;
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

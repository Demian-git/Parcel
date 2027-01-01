using System.Security.Cryptography;

namespace Parcel.Core.Rooms;

/// <summary>What is remembered about rooms. All of it was typed or chosen by the user.</summary>
public sealed class RoomSettings
{
    public string Name { get; set; } = "";
    /// <summary>The server whose room was entered last.</summary>
    public string? Server { get; set; }
    /// <summary>Makes this PC the same member when it comes back to a room.</summary>
    public string? Device { get; set; }
    /// <summary>It was not left, and is entered again at the next start.</summary>
    public bool Inside { get; set; }
}

/// <summary>The one room this PC is in, until the user leaves it. Each server has one, for all who can log in there.</summary>
public sealed class RoomKeeper(Settings settings, Action save, string downloads, RoomHost host) : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    CancellationTokenSource? returning;

    /// <summary>For tests, where no SSH server is.</summary>
    internal (Func<Server, Task> Prepare, Func<Server, IDoor> Door)? Instead { get; set; }

    public RoomSettings Settings => settings.Room;
    public Room? Room { get; private set; }
    /// <summary>The server of the room this PC is in, or is on its way back to.</summary>
    public Server? Server { get; private set; }
    /// <summary>The room is tried again and again after a start.</summary>
    public bool Returning => returning is not null;
    public string? Trouble { get; private set; }
    public event Action? Changed;
    public event Action<Transfer>? Offered;

    /// <summary>Goes into the server's room. Null when that worked, else what to tell.</summary>
    public async Task<string?> EnterAsync(Server server, string name)
    {
        try { await GoInAsync(server, name.Trim(), default); }
        catch (InvalidOperationException e) { return e.Message; }
        (Settings.Name, Settings.Server, Settings.Inside) = (name.Trim(), server.Id, true);
        save();
        return null;
    }

    async Task GoInAsync(Server server, string name, CancellationToken ct)
    {
        if (Secret.Reveal(Settings.Device) is not { } device)
        {
            device = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Settings.Device = Secret.Protect(device);
        }
        await Task.Run(() => Instead is { } other ? other.Prepare(server) : host.PrepareAsync(server, ct), ct);
        var room = await Room.EnterAsync(Instead?.Door(server) ?? host.Door(server), $"{server.Host}:{server.Port}", name, downloads, Convert.FromHexString(device), ct: ct);
        room.Changed += () => Changed?.Invoke();
        room.Offered += t => Offered?.Invoke(t);
        (Room, Server, Trouble) = (room, server, null);
        Changed?.Invoke();
        // What was offered before anybody listened here.
        foreach (var t in room.Transfers.Where(t => t is { Outgoing: false, State: TransferState.Offered })) Offered?.Invoke(t);
    }

    /// <summary>Back into the room of last time, as soon as its server answers.</summary>
    public async Task ReturnAsync()
    {
        if (!Settings.Inside || settings.Servers.FirstOrDefault(s => s.Id == Settings.Server) is not { } server || Room is not null) return;
        var trying = returning = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        Server = server;
        Changed?.Invoke();
        try
        {
            for (var refused = 0; ;)
            {
                try { await GoInAsync(server, Settings.Name, trying.Token); break; }
                // It will not change by itself, and servers lock out who knocks too often.
                catch (RefusedException e) when (++refused == 3) { (Trouble, Settings.Inside) = (e.Message, false); save(); break; }
                catch (InvalidOperationException e) { Trouble = e.Message; }
                Changed?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(15), trying.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally { returning = null; Changed?.Invoke(); }
    }

    public async Task LeaveAsync()
    {
        returning?.Cancel();
        (var room, Room, Server, Trouble, Settings.Inside) = (Room, null, null, null, false);
        save();
        Changed?.Invoke();
        if (room is not null) await room.DisposeAsync();
    }

    /// <summary>The app ends, and comes back to the room next time.</summary>
    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        if (Room is { } room) await room.DisposeAsync();
    }
}

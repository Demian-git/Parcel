using System.Security.Cryptography;

namespace Parcel.Core.Rooms;

/// <summary>What is remembered about rooms. All of it was typed by the user or came from a room.</summary>
public sealed class RoomSettings
{
    public string Name { get; set; } = "";
    /// <summary>Where this PC opens rooms, and the key for it, readable only by this Windows account.</summary>
    public string Server { get; set; } = "";
    public string? ServerKey { get; set; }
    /// <summary>Makes this PC the same member when it comes back to a room.</summary>
    public string? Device { get; set; }
    /// <summary>The room this PC is in, entered again at the next start.</summary>
    public string? Invite { get; set; }
    public bool Opened { get; set; }
}

/// <summary>The one room this PC is in, until the user leaves it.</summary>
public sealed class RoomKeeper(Settings settings, Action save, string downloads) : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    CancellationTokenSource? returning;

    public RoomSettings Settings => settings.Room;
    public Room? Room { get; private set; }
    /// <summary>The room that is tried again and again after a start.</summary>
    public string? Returning => returning is null ? null : Settings.Invite;
    public string? Trouble { get; private set; }
    public event Action? Changed;
    public event Action<Transfer>? Offered;

    /// <summary>Opens a new room. Null when that worked, else what to tell.</summary>
    public async Task<string?> OpenAsync(string address, string key, string name)
    {
        if (Invite.New(address) is not { } invite) return "서버 주소를 확인하세요. 예: room.example.com 또는 192.168.0.10";
        var trouble = await EnterAsync(invite, key, name);
        if (trouble is not null) return trouble;
        (Settings.Server, Settings.ServerKey) = (address.Trim(), Secret.Protect(key.Trim()));
        save();
        return null;
    }

    public async Task<string?> JoinAsync(string text, string name) =>
        Invite.Parse(text) is { } invite ? await EnterAsync(invite, null, name) : "초대를 확인하세요. 주소/XXXX-XXXX-XXXX 모양입니다.";

    async Task<string?> EnterAsync(Invite invite, string? key, string name)
    {
        try { await GoInAsync(invite, key, name.Trim(), default); }
        catch (InvalidOperationException e) { return e.Message; }
        (Settings.Name, Settings.Invite, Settings.Opened) = (name.Trim(), invite.ToString(), key is not null);
        save();
        return null;
    }

    async Task GoInAsync(Invite invite, string? key, string name, CancellationToken ct)
    {
        if (Secret.Reveal(Settings.Device) is not { } device)
        {
            device = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Settings.Device = Secret.Protect(device);
        }
        var room = await Room.EnterAsync(invite, key, name, downloads, Convert.FromHexString(device), ct: ct);
        room.Changed += () => Changed?.Invoke();
        room.Offered += t => Offered?.Invoke(t);
        (Room, Trouble) = (room, null);
        Changed?.Invoke();
        // What was offered before anybody listened here.
        foreach (var t in room.Transfers.Where(t => t is { Outgoing: false, State: TransferState.Offered })) Offered?.Invoke(t);
    }

    /// <summary>Back into the room of last time, as soon as its server answers.</summary>
    public async Task ReturnAsync()
    {
        if (Settings.Invite is null || Invite.Parse(Settings.Invite) is not { } invite || Room is not null) return;
        var trying = returning = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        Changed?.Invoke();
        try
        {
            while (true)
            {
                try { await GoInAsync(invite, Settings.Opened ? Secret.Reveal(Settings.ServerKey) : null, Settings.Name, trying.Token); break; }
                catch (RefusedException e) { (Trouble, Settings.Invite) = (e.Message, null); save(); break; }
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
        (var room, Room, Trouble, Settings.Invite) = (Room, null, null, null);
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

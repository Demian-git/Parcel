using System.Security.Cryptography;

namespace Parcel.Core.Rooms;

/// <summary>What is remembered about rooms. All of it was typed by the user or came from a room.</summary>
public sealed class RoomSettings
{
    public string Name { get; set; } = "";
    /// <summary>The server the last room was made on.</summary>
    public string? Server { get; set; }
    /// <summary>Makes this PC the same member when it comes back to a room.</summary>
    public string? Device { get; set; }
    /// <summary>The room this PC is in, entered again at the next start.</summary>
    public string? Invite { get; set; }
}

/// <summary>The one room this PC is in, until the user leaves it.</summary>
public sealed class RoomKeeper(Settings settings, Action save, string downloads, RoomHost host) : IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    CancellationTokenSource? returning;

    /// <summary>For tests, where no SSH server is.</summary>
    internal (Func<Server, Invite, Task> Open, Func<Invite, IDoor> Door)? Instead { get; set; }

    public RoomSettings Settings => settings.Room;
    public Room? Room { get; private set; }
    /// <summary>The room that is tried again and again after a start.</summary>
    public string? Returning => returning is null ? null : Settings.Invite;
    public string? Trouble { get; private set; }
    public event Action? Changed;
    public event Action<Transfer>? Offered;

    /// <summary>Opens a new room. Null when that worked, else what to tell.</summary>
    public async Task<string?> OpenAsync(Server server, string name)
    {
        var invite = Invite.New(server.User, server.Host, server.Port);
        try { await Task.Run(() => Instead is { } other ? other.Open(server, invite) : host.OpenAsync(server, invite)); }
        catch (InvalidOperationException e) { return e.Message; }
        Settings.Server = server.Id;
        try { await GoInAsync(invite, name.Trim(), default); }
        catch (RefusedException) { return "방은 만들었지만 서버가 초대 키를 받아 주지 않습니다. 서버의 sshd 설정에서 AuthorizedKeysFile과 PubkeyAuthentication을 확인하세요."; }
        catch (InvalidOperationException e) { return e.Message; }
        Keep(invite, name);
        return null;
    }

    public async Task<string?> JoinAsync(string text, string name) =>
        Invite.Parse(text) is { } invite ? await EnterAsync(invite, name) : "초대를 확인하세요. 사용자@주소/XXXX-XXXX-XXXX 모양입니다.";

    async Task<string?> EnterAsync(Invite invite, string name)
    {
        try { await GoInAsync(invite, name.Trim(), default); }
        catch (RefusedException e) { return e.Message == SshDoor.NoRoom ? "그런 방이 없습니다. 초대를 다시 확인하세요. 하루 넘게 아무도 없던 방은 사라집니다." : e.Message; }
        catch (InvalidOperationException e) { return e.Message; }
        Keep(invite, name);
        return null;
    }

    void Keep(Invite invite, string name)
    {
        (Settings.Name, Settings.Invite) = (name.Trim(), invite.ToString());
        save();
    }

    async Task GoInAsync(Invite invite, string name, CancellationToken ct)
    {
        if (Secret.Reveal(Settings.Device) is not { } device)
        {
            device = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Settings.Device = Secret.Protect(device);
        }
        var room = await Room.EnterAsync(invite, name, downloads, Convert.FromHexString(device), Instead?.Door(invite), ct: ct);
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
            for (var refused = 0; ;)
            {
                try { await GoInAsync(invite, Settings.Name, trying.Token); break; }
                catch (RefusedException) when (++refused == 3) { (Trouble, Settings.Invite) = ("지난번 방은 사라졌습니다. 하루 넘게 아무도 없던 방은 사라집니다.", null); save(); break; }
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

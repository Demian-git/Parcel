using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Parcel.Core;

namespace Parcel.Desktop;

/// <summary>Adds or changes a server. It is saved after a connection worked, so its drives will.</summary>
public partial class ServerPage : Page
{
    readonly MainWindow window;
    readonly Server? old;
    string hostKeys;
    /// <summary>The server that was reached and waits for a yes to its fingerprint.</summary>
    Server? met;
    bool removing;

    public ServerPage(MainWindow window, Server? old)
    {
        (this.window, this.old) = (window, old);
        (Title, Note, About) = old is null ? ("서버 추가", "SSH로 들어갈 수 있는 서버면 됩니다. 서버에 설치할 것은 없습니다.", null) : (old.Title, old.Address, old);
        InitializeComponent();
        hostKeys = old?.HostKeys ?? "";
        (Host.Text, Port.Text, User.Text, ServerName.Text) = (old?.Host, old?.Port.ToString(), old?.User, old?.Name);
        KeyFile.Text = old?.KeyFile;
        Passphrase.Text = Secret.Reveal(old?.Passphrase);
        PassphrasePart.IsVisible = Passphrase.Text is { Length: > 0 };
        Remove.IsVisible = old is not null;

        Import.IsVisible = old is null;
        foreach (var box in new[] { Host, Port, User, KeyFile, Passphrase }) box.TextChanged += (_, _) => Changed();
        Import.Click += (_, _) => ShowKnown();
        Cancel.Click += (_, _) => window.GoHome();
        PickKey.Click += PickAsync;
        MakeKey.Click += (_, _) =>
        {
            try { KeyFile.Text = KeyFiles.Create(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Tell(new Trouble(TroubleKind.KeyFile, "키를 만들지 못했습니다.", e.Message)); return; }
            KeyNote.Text = "새 키를 만들었습니다. 공개키를 복사해서 서버의 ~/.ssh/authorized_keys에 한 줄로 넣은 다음 연결하세요.";
            KeyNote.IsVisible = true;
        };
        CopyPublic.Click += async (_, _) =>
        {
            if (KeyFiles.PublicKey(KeyFile.Text ?? "") is not { } line || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(line);
            KeyNote.Text = "복사했습니다. 서버의 ~/.ssh/authorized_keys에 한 줄로 넣으세요.";
            KeyNote.IsVisible = true;
        };
        Save.Click += async (_, _) => { if (met is { } server) await KeepAsync(server); else await ConnectAsync(); };
        SaveAnyway.Click += async (_, _) => { if (Read() is { } server) await KeepAsync(server); };
        NewHostKey.Click += async (_, _) => { hostKeys = ""; await ConnectAsync(); };
        Remove.Click += RemoveAsync;
        Changed();
    }

    public ServerPage() : this(null!, null) { }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (old is null) Host.Focus();
    }

    internal MenuFlyout? Known { get; private set; }

    /// <summary>The servers in this user's own .ssh/config. Read only when asked for.</summary>
    void ShowKnown()
    {
        var menu = Known = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var host in KeyFiles.Hosts())
        {
            var item = new MenuItem { Header = new TextBlock { Text = host.Name } };
            item.Click += (_, _) =>
            {
                (Host.Text, Port.Text, User.Text, ServerName.Text) = (host.Host, host.Port.ToString(), host.User, host.Name);
                if (host.KeyFile.Length > 0) KeyFile.Text = host.KeyFile;
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "이 PC의 .ssh/config에 적힌 서버가 없습니다", IsEnabled = false });
        menu.ShowAt(Import);
    }

    string PortText => Port.Text?.Trim() is { Length: > 0 } text ? text : "22";

    /// <summary>What was found out belongs to the fields as they were.</summary>
    void Changed()
    {
        met = null;
        // Another address is another server, which shows its own key. The keys of the old one stay with the old one.
        hostKeys = old is not null && Host.Text?.Trim() == old.Host && PortText == old.Port.ToString() ? old.HostKeys : "";
        FirstTime.IsVisible = Problem.IsVisible = SaveAnyway.IsVisible = false;
        CopyPublic.IsVisible = KeyFiles.PublicKey(KeyFile.Text ?? "") is not null;
        Save.Content = "연결하기";
    }

    Server? Read()
    {
        var server = new Server
        {
            Id = old?.Id ?? new Server().Id, Name = ServerName.Text?.Trim() ?? "", Host = Host.Text?.Trim() ?? "", User = User.Text?.Trim() ?? "",
            KeyFile = KeyFile.Text?.Trim().Trim('"') ?? "", HostKeys = hostKeys,
            Passphrase = Passphrase.Text is { Length: > 0 } word ? Secret.Protect(word) : null,
        };
        if (server.Host.Length == 0) { Tell(new Trouble(TroubleKind.Other, "서버 주소를 입력하세요.")); return null; }
        if (server.User.Length == 0) { Tell(new Trouble(TroubleKind.Other, "사용자 이름을 입력하세요.")); return null; }
        if (!int.TryParse(PortText, out var port) || port is < 1 or > 65535) { Tell(new Trouble(TroubleKind.Other, "포트는 1부터 65535까지의 숫자입니다.")); return null; }
        server.Port = port;
        return server;
    }

    async Task ConnectAsync()
    {
        if (Read() is not { } server) return;
        Problem.IsVisible = FirstTime.IsVisible = false;
        (Save.IsEnabled, Save.Content) = (false, "연결하는 중");
        var isNew = server.HostKeys.Length == 0;
        var (_, _, trouble) = await window.Drives.Check.ListAsync(server);
        (Save.IsEnabled, Save.Content) = (true, "연결하기");
        if (trouble is not null) { Tell(trouble); return; }
        if (!isNew) { await KeepAsync(server); return; }
        met = server;
        Print.Text = ServerCheck.Fingerprint(server.HostKeys);
        FirstTime.IsVisible = true;
        Save.Content = "맞습니다, 저장";
        FirstTime.BringIntoView();
    }

    void Tell(Trouble trouble)
    {
        ProblemText.Text = trouble.Text;
        (ProblemRaw.Text, ProblemRaw.IsVisible) = (trouble.Raw, trouble.Kind is TroubleKind.Other or TroubleKind.Unreachable && trouble.Raw.Length > 0);
        NewHostKey.IsVisible = trouble.Kind == TroubleKind.HostKeyChanged;
        // A server that is known but away can still get a new name or key.
        SaveAnyway.IsVisible = trouble.Kind == TroubleKind.Unreachable && hostKeys.Length > 0;
        Problem.IsVisible = true;
        if (trouble.Kind == TroubleKind.Passphrase) { PassphrasePart.IsVisible = true; Passphrase.Focus(); }
        Problem.BringIntoView();
    }

    async Task KeepAsync(Server server)
    {
        server.Name = ServerName.Text?.Trim() ?? "";
        Save.IsEnabled = SaveAnyway.IsEnabled = false;
        await window.Drives.PutAsync(server);
        if (old is null) window.Go(new DrivePage(window, server, null));
        else window.GoHome();
    }

    async void PickAsync(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)!.StorageProvider;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "비밀키 파일",
            SuggestedStartLocation = Directory.Exists(KeyFiles.SshFolder) ? await storage.TryGetFolderFromPathAsync(KeyFiles.SshFolder) : null,
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) KeyFile.Text = path;
    }

    async void RemoveAsync(object? sender, RoutedEventArgs e)
    {
        if (!removing)
        {
            removing = true;
            Remove.Content = "정말 지우기";
            RemoveNote.Text = $"이 PC에서 서버와 드라이브 {old!.Drives.Count}개, 포트 {old.Forwards.Count}개의 설정을 지웁니다. 서버의 파일은 그대로 있습니다.";
            RemoveNote.IsVisible = true;
            return;
        }
        Remove.IsEnabled = false;
        if (await window.Drives.RemoveAsync(old!))
        {
            if (window.Rooms.Server == old) await window.Rooms.LeaveAsync();
            window.GoHome();
            return;
        }
        Remove.IsEnabled = true;
        RemoveNote.Text = "아직 서버에 올리지 못한 파일이 있어 지우지 않았습니다. 드라이브를 켜서 다 올린 다음 지우세요.";
    }
}

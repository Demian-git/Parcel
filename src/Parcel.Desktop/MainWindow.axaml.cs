using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Parcel.Core;
using Parcel.Core.Rooms;

namespace Parcel.Desktop;

/// <summary>A page inside the window. The first one is the list of drives.</summary>
public abstract class Page : UserControl
{
    public string Title { get; protected init; } = "";
    /// <summary>A line under the title.</summary>
    public string Note { get; protected init; } = "";
    /// <summary>The server whose link on the left stands for this page.</summary>
    public Server? About { get; protected init; }
    public virtual void Refresh() { }
}

public partial class MainWindow : Window
{
    readonly HomePage home;
    readonly PortsPage ports;
    readonly RoomPage room;
    readonly DispatcherTimer pace = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer look = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly Updater updater = new("Parcel.exe");
    DispatcherTimer? daily;
    string linked = "";
    int shown;

    public Drives Drives { get; }
    public Places Places { get; }
    public RoomKeeper Rooms { get; }
    /// <summary>How long what is put into a room stays there.</summary>
    internal TimeSpan KeepFor { get; set; } = TimeSpan.FromDays(1);
    internal Update? Update { get; private set; }
    public event Action? Quit;

    public MainWindow(Drives drives, Places places)
    {
        (Drives, Places) = (drives, places);
        InitializeComponent();
        home = new HomePage(this);
        ports = new PortsPage(this);
        Rooms = new RoomKeeper(drives.Settings, drives.Save, places.Downloads, new RoomHost(kind => typeof(MainWindow).Assembly.GetManifestResourceStream($"parcel-room-{kind}.gz"), typeof(MainWindow).Assembly.GetName().Version!));
        room = new RoomPage(this);
        All.Children.Add(new DropSheet(this));
        Link(OpenHome, "IconDrive", "드라이브");
        Link(OpenPorts, "IconPort", "포트");
        Link(OpenRoom, "IconRoom", "방");
        Link(AddServer, "IconPlus", "서버 추가");
        Link(OpenSettings, "IconSettings", "설정");
        OpenHome.Click += (_, _) => GoHome();
        OpenPorts.Click += (_, _) => GoPorts();
        OpenRoom.Click += (_, _) => GoRoom();
        // Progress is measured once a second, and only while something moves.
        pace.Tick += (_, _) =>
        {
            if (Rooms.Room is not { } now) return;
            var moving = now.Transfers.Where(t => !t.Over).ToList();
            foreach (var t in moving) t.Measure();
            if (Page.Content == room && IsVisible && (moving.Count > 0 || now.Shelf.Length > 0)) room.Refresh();
        };
        pace.Start();
        AddServer.Click += (_, _) => Go(new ServerPage(this, null));
        OpenSettings.Click += (_, _) => Go(new SettingsPage(this));
        KeyDown += (_, e) => { if (e.Key == Key.Escape && Page.Content != home) { if (Page.Content is PortPage) GoPorts(); else GoHome(); e.Handled = true; } };
        // Only a window that is seen asks how the drives are, and never the servers.
        look.Tick += async (_, _) => { if (IsVisible && WindowState != WindowState.Minimized) await Drives.RefreshAsync(); };
        look.Start();
        GoHome();
    }

    /// <summary>For the designer.</summary>
    public MainWindow() : this(new Drives(new Rclone("rclone"), new Places()), new Places()) { }

    public void GoHome() => Go(home);
    public void GoPorts() => Go(ports);
    public void GoRoom() => Go(room);

    /// <summary>What a first start needs before there can be drives.</summary>
    public Task PrepareAsync() => home.PrepareAsync();

    public void Go(Page page)
    {
        Page.Content = page;
        (TopTitle.Text, TopNote.Text, TopNote.IsVisible) = (page.Title, page.Note, page.Note.Length > 0);
        Scroll.Offset = default;
        Refresh();
    }

    public void Refresh()
    {
        var page = Page.Content as Page;
        var servers = Drives.Settings.Servers;
        // Built again only when the list changed, so that focus and pointer stay where they are.
        var now = string.Join('|', servers.Select(s => $"{s.Id},{s.Title}"));
        if (now != linked)
        {
            linked = now;
            ServerLinks.Children.Clear();
            foreach (var server in servers)
            {
                var link = new Button { Classes = { "nav" }, Tag = server.Id };
                Link(link, "IconServer", server.Title);
                link.Click += (_, _) => Go(new ServerPage(this, server));
                ServerLinks.Children.Add(link);
            }
        }
        foreach (var link in ServerLinks.Children) link.Classes.Set("on", page?.About is { } about && about.Id.Equals(link.Tag));
        OpenHome.Classes.Set("on", page is HomePage or DrivePage);
        OpenPorts.Classes.Set("on", page is PortsPage or PortPage);
        OpenRoom.Classes.Set("on", page is RoomPage);
        var asked = Rooms.Room?.Transfers.Count(t => t is { Outgoing: false, State: TransferState.Offered }) ?? 0;
        if (asked != shown) Link(OpenRoom, "IconRoom", (shown = asked) > 0 ? $"방 ({asked})" : "방");
        AddServer.Classes.Set("on", page is ServerPage { About: null });
        OpenSettings.Classes.Set("on", page is SettingsPage);
        page?.Refresh();
    }

    static void Link(Button button, string icon, string text)
    {
        var words = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(words, 1);
        button.Content = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10, Children = { HomePage.Icon(icon), words } };
        AutomationProperties.SetName(button, text);
    }

    public void Leave() => Quit?.Invoke();

    public void WatchForUpdates()
    {
        if (!OperatingSystem.IsWindows()) return;
        daily = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
        daily.Tick += async (_, _) => await LookForUpdateAsync();
        daily.Start();
        DispatcherTimer.RunOnce(async () => await LookForUpdateAsync(), TimeSpan.FromSeconds(20));
    }

    /// <summary>What to tell somebody who asked.</summary>
    internal async Task<string> LookForUpdateAsync()
    {
        try { Update = await updater.CheckAsync(); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidDataException or IOException or FormatException or ArgumentException or OverflowException)
        { return e is InvalidDataException ? e.Message : "업데이트를 확인하지 못했습니다."; }
        Refresh();
        return Update is null ? "최신 버전입니다." : $"새 버전 {Update.Version}이 있습니다.";
    }

    internal async Task<string?> UpdateAsync(Action<int> percent)
    {
        if (Update is not { } update) return null;
        try
        {
            await SelfUpdate.InstallAsync(updater, update, p => Dispatcher.UIThread.Post(() => percent(p)));
            Leave();
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or PlatformNotSupportedException or InvalidDataException or System.ComponentModel.Win32Exception)
        { return "업데이트하지 못했습니다. " + e.Message; }
    }
}

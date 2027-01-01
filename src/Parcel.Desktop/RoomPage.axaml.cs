using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Parcel.Core;
using Parcel.Core.Rooms;

namespace Parcel.Desktop;

/// <summary>The way into a room, and the room: its people, what is on its way, and what lies there for all.</summary>
public partial class RoomPage : Page
{
    static readonly (string Text, TimeSpan Time)[] Times =
        [("10분", TimeSpan.FromMinutes(10)), ("1시간", TimeSpan.FromHours(1)), ("6시간", TimeSpan.FromHours(6)), ("1일", TimeSpan.FromDays(1)), ("3일", TimeSpan.FromDays(3)), ("7일", TimeSpan.FromDays(7)), ("30일", TimeSpan.FromDays(30))];

    readonly MainWindow window;
    readonly Dictionary<string, Row> rows = [];
    string listed = "-";
    bool busy;

    public RoomPage(MainWindow window)
    {
        this.window = window;
        Title = "방";
        InitializeComponent();
        var known = window.Rooms.Settings;
        MyName.Text = known.Name;
        Join.Click += async (_, _) => await EnterAsync(Join, () => window.Rooms.JoinAsync(InviteBox.Text ?? "", MyName.Text!));
        Open.Click += async (_, _) => await EnterAsync(Open, () => Servers.SelectedItem is ComboBoxItem { Tag: Server server } ? window.Rooms.OpenAsync(server, MyName.Text!) : Task.FromResult<string?>("방을 만들 서버를 고르세요."));
        InviteBox.KeyDown += (_, e) => { if (e.Key == Key.Enter && Join.IsEnabled) Join.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); };
        StopComing.Click += async (_, _) => await window.Rooms.LeaveAsync();
        AddServer.Click += (_, _) => window.Go(new ServerPage(window, null));
        CopyInvite.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard || window.Rooms.Room is not { } room) return;
            await clipboard.SetTextAsync(room.Invite.ToString());
            CopyInvite.Content = "복사했습니다";
            DispatcherTimer.RunOnce(() => CopyInvite.Content = "초대 복사", TimeSpan.FromSeconds(2));
        };
        Leave.Click += async (_, _) =>
        {
            // What is under way would break off.
            if (!Leave.Classes.Contains("danger") && window.Rooms.Room?.Transfers.Any(t => !t.Over) == true)
            {
                Leave.Classes.Add("danger");
                Leave.Content = "멈추고 나가기";
                return;
            }
            await window.Rooms.LeaveAsync();
        };
        Clear.Click += (_, _) => window.Rooms.Room?.Clear();
        Offer(SendAll, () => window.Rooms.Room?.Peers ?? []);
        Pick(Put, paths => LeaveAsync(paths));
        Drop(ShelfCard, LeaveAsync, () => window.Rooms.Room is not null);
        Time.ItemsSource = Times.Select(t => t.Text + " 동안").ToList();
        Time.SelectedIndex = 3;
        ShelfNote.Text = "정한 시간이 지나면 사라집니다. 나중에 온 사람도 받을 수 있습니다.";
    }

    public RoomPage() : this(new MainWindow()) { }

    async Task EnterAsync(Button button, Func<Task<string?>> go)
    {
        string? trouble = null;
        if (string.IsNullOrWhiteSpace(MyName.Text)) { trouble = "내 이름을 입력하세요."; MyName.Focus(); }
        else
        {
            busy = true;
            Problem.IsVisible = Join.IsEnabled = Open.IsEnabled = false;
            var said = button.Content;
            button.Content = "연결하는 중";
            trouble = await go();
            (button.Content, Join.IsEnabled, Open.IsEnabled, busy) = (said, true, true, false);
            if (trouble is null) InviteBox.Text = "";
        }
        (ProblemText.Text, Problem.IsVisible) = (trouble, trouble is not null);
        Refresh();
        if (trouble is not null) Problem.BringIntoView();
    }

    public override void Refresh()
    {
        var keeper = window.Rooms;
        var room = keeper.Room;
        (Outside.IsVisible, Inside.IsVisible) = (room is null, room is not null);
        if (room is null)
        {
            var back = keeper.Returning;
            (Coming.IsVisible, Forms.IsVisible) = (back is not null, back is null);
            ComingText.Text = $"지난번 방에 다시 들어가는 중입니다. {keeper.Trouble}";
            if (back is null && !busy && keeper.Trouble is { } trouble) (ProblemText.Text, Problem.IsVisible) = (trouble, true);
            ShowServers();
            return;
        }
        Problem.IsVisible = false;
        Lost.IsVisible = room.State == RoomState.Lost;
        LostText.Text = $"{room.Trouble} 다시 시도하고 있습니다. 이미 연결된 사람과는 계속 주고받을 수 있습니다.";
        InviteText.Text = room.Invite.ToString();
        var (peers, transfers, shelf) = (room.Peers, room.Transfers.OrderBy(t => t is { Outgoing: false, State: TransferState.Offered } ? 0 : t.Over ? 2 : 1).ToArray(), room.Shelf);
        if (transfers.All(t => t.Over)) { Leave.Classes.Remove("danger"); Leave.Content = "나가기"; }

        Show(TransferList, transfers.Select(t => t.Id), id => new TransferRow(this, room, transfers.First(t => t.Id == id)));
        Show(People, peers.Select(p => p.Id), id => new PeerRow(this, room, peers.First(p => p.Id == id)));
        Show(ShelfList, shelf.Select(l => "shelf " + l.Id), id => new ShelfRow(room, shelf.First(l => "shelf " + l.Id == id)));
        TransferCard.IsVisible = transfers.Length > 0;
        Clear.IsVisible = transfers.Any(t => t.Over);
        Alone.IsVisible = peers.Length == 0;
        PeopleHint.IsVisible = peers.Length > 0;
        SendAll.IsVisible = peers.Length > 1;
    }

    /// <summary>A room can be made on any server that is in Parcel already.</summary>
    void ShowServers()
    {
        var servers = window.Drives.Settings.Servers;
        var now = string.Join('|', servers.Select(s => $"{s.Id},{s.Title},{s.Address}"));
        if (now == listed) return;
        listed = now;
        var any = servers.Count > 0;
        (Servers.IsVisible, Open.IsVisible, AddServer.IsVisible) = (any, any, !any);
        NewNote.Text = any ? "고른 서버가 서로를 이어 줍니다. 앱이 SSH로 들어가 준비하므로 서버에서 할 일은 없습니다." : "서로를 이어 줄 64비트 리눅스 서버가 필요합니다. SSH로 들어갈 수 있는 서버를 추가하세요.";
        Servers.ItemsSource = servers.Select(s => new ComboBoxItem { Content = s.Name.Length > 0 ? $"{s.Name} ({s.Address})" : s.Address, Tag = s }).ToList();
        var last = servers.FindIndex(s => s.Id == window.Rooms.Settings.Server);
        Servers.SelectedIndex = last >= 0 ? last : servers.Count == 1 ? 0 : -1;
    }

    /// <summary>Rows stay the same controls while what they show is there, so that focus and pointer stay where they are.</summary>
    void Show(StackPanel list, IEnumerable<string> ids, Func<string, Row> make)
    {
        var wanted = ids.ToList();
        foreach (var gone in list.Children.Where(c => !wanted.Contains((string)c.Tag!)).ToList()) { list.Children.Remove(gone); rows.Remove((string)gone.Tag!); }
        for (var i = 0; i < wanted.Count; i++)
        {
            if (!rows.TryGetValue(wanted[i], out var row))
            {
                rows[wanted[i]] = row = make(wanted[i]);
                row.Outer.Tag = wanted[i];
                list.Children.Insert(Math.Min(i, list.Children.Count), row.Outer);
            }
            else if (list.Children.IndexOf(row.Outer) is var at && at != i) list.Children.Move(at, i);
            row.Show();
        }
    }

    // ---- Choosing files

    async Task LeaveAsync(IReadOnlyCollection<string> paths)
    {
        if (window.Rooms.Room is { } room && Time.SelectedItem is string time) await room.LeaveAsync(paths, Times.First(t => time == t.Text + " 동안").Time);
    }

    void Offer(Button button, Func<IEnumerable<Peer>> to) => Pick(button, paths => window.Rooms.Room?.OfferAsync(to(), paths) ?? Task.CompletedTask);

    /// <summary>A button that asks for files or for folders: Windows has no window for both.</summary>
    static void Pick(Button button, Func<IReadOnlyCollection<string>, Task> then)
    {
        var (files, folders) = (new MenuItem { Header = "파일 고르기" }, new MenuItem { Header = "폴더 고르기" });
        files.Click += async (_, _) => await Then((await Storage().OpenFilePickerAsync(new FilePickerOpenOptions { Title = "보낼 파일", AllowMultiple = true })).Cast<IStorageItem>());
        folders.Click += async (_, _) => await Then(await Storage().OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "보낼 폴더", AllowMultiple = true }));
        button.Flyout = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight, Items = { files, folders } };
        IStorageProvider Storage() => TopLevel.GetTopLevel(button)!.StorageProvider;
        Task Then(IEnumerable<IStorageItem> items) => items.Select(i => i.TryGetLocalPath()).OfType<string>().ToList() is { Count: > 0 } paths ? then(paths) : Task.CompletedTask;
    }

    static void Drop(Control on, Func<IReadOnlyCollection<string>, Task> then, Func<bool> may)
    {
        DragDrop.SetAllowDrop(on, true);
        on.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var good = may() && e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = good ? DragDropEffects.Copy : DragDropEffects.None;
            on.Classes.Set("over", good);
            e.Handled = true;
        });
        on.AddHandler(DragDrop.DragLeaveEvent, (_, _) => on.Classes.Remove("over"));
        on.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            on.Classes.Remove("over");
            e.Handled = true;
            if (may() && e.DataTransfer.TryGetFiles()?.Select(i => i.TryGetLocalPath()).OfType<string>().ToList() is { Count: > 0 } paths) await then(paths);
        });
    }

    // ---- Rows

    internal static string Size(long bytes) => bytes switch
    {
        < 1000 => $"{bytes}바이트", < 1_000_000 => $"{bytes / 1e3:0}KB", < 1_000_000_000 => $"{bytes / 1e6:0.#}MB", < 1_000_000_000_000 => $"{bytes / 1e9:0.##}GB", _ => $"{bytes / 1e12:0.##}TB",
    };

    internal static string Span(TimeSpan t) => t.TotalDays >= 2 ? $"{t.TotalDays:0}일" : t.TotalHours >= 2 ? $"{t.TotalHours:0}시간" : t.TotalMinutes >= 2 ? $"{t.TotalMinutes:0}분" : $"{Math.Max(1, (int)t.TotalSeconds)}초";

    static string Amount(int files, long total) => $"{(files == 0 ? "빈 폴더" : $"파일 {files}개")}, {Size(total)}";

    abstract class Row
    {
        protected readonly TextBlock Title = new() { FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
        protected readonly TextBlock Detail = new() { Classes = { "small", "wrap" } };
        protected readonly StackPanel Text, Buttons = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        protected readonly Grid View = new() { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 14, MinHeight = 64 };
        public StackPanel Outer { get; } = new();

        protected Row(Control sign)
        {
            Text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 10), Children = { Title, Detail } };
            var box = new Border { Classes = { "letter" }, Child = sign, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20, 0, 0, 0) };
            Buttons.Margin = new Thickness(0, 0, 14, 0);
            Grid.SetColumn(Text, 1);
            Grid.SetColumn(Buttons, 2);
            View.Children.AddRange([box, Text, Buttons]);
            Outer.Children.AddRange([new Border { Classes = { "line" } }, View]);
        }

        public abstract void Show();

        protected Button Add(string text, string look, Action click)
        {
            var button = new Button { Content = text, Height = 32 };
            if (look.Length > 0) button.Classes.Add(look);
            button.Click += (_, _) => click();
            Buttons.Children.Add(button);
            return button;
        }
    }

    sealed class PeerRow : Row
    {
        readonly Peer peer;
        readonly TextBlock word = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        readonly TextBlock initial;
        readonly Border badge;
        readonly Button send;

        public PeerRow(RoomPage page, Room room, Peer peer) : base(new TextBlock { FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center })
        {
            this.peer = peer;
            initial = (TextBlock)((Border)View.Children[0]).Child!;
            Detail.IsVisible = false;
            var dot = new TextBlock { Text = "●", FontSize = 8, VerticalAlignment = VerticalAlignment.Center };
            badge = new Border { Classes = { "badge" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, word } } };
            Buttons.Children.Add(badge);
            send = Add("보내기", "", () => { });
            page.Offer(send, () => [peer]);
            View.Background = Brushes.Transparent;
            Drop(View, paths => room.OfferAsync([peer], paths), () => true);
        }

        public override void Show()
        {
            Title.Text = peer.Name;
            AutomationProperties.SetName(send, $"{peer.Name}에게 보내기");
            initial.Text = new System.Globalization.StringInfo(peer.Name).SubstringByTextElements(0, 1);
            var (say, look, tip) = peer.State switch
            {
                PeerState.Direct => ("직접 연결", "good", "파일이 이 PC에서 그 PC로 바로 갑니다"),
                PeerState.Relayed => ("서버 거쳐서", "look", "두 PC가 직접 이어지지 않아 서버가 전해 줍니다. 서버는 내용을 볼 수 없습니다"),
                PeerState.Linking => ("연결하는 중", "", "서로 가는 길을 찾고 있습니다"),
                _ => ("자리 비움", "", "연결이 끊겼습니다. 곧 돌아오지 않으면 목록에서 사라집니다"),
            };
            word.Text = say;
            ToolTip.SetTip(badge, tip);
            foreach (var name in new[] { "good", "look" }) badge.Classes.Set(name, name == look);
        }
    }

    sealed class TransferRow : Row
    {
        readonly Transfer t;
        readonly ProgressBar bar = new() { Margin = new Thickness(0, 6, 0, 2), Maximum = 1 };
        readonly Button accept, refuse, stop, open;

        public TransferRow(RoomPage page, Room room, Transfer t) : base(HomePage.Icon(t.Outgoing ? "IconUp" : "IconDown"))
        {
            this.t = t;
            Title.Text = t.Name;
            Text.Children.Insert(1, bar);
            refuse = Add("거절", "", () => room.Stop(t));
            accept = Add("받기", "primary", () => room.Accept(t));
            stop = Add("멈추기", "", () => room.Stop(t));
            open = Add("폴더 열기", "", () =>
            {
                if (OperatingSystem.IsWindows() && t.Saved is { } path) Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" })?.Dispose();
            });
            foreach (var (button, does) in new[] { (refuse, "거절"), (accept, "받기"), (stop, "멈추기"), (open, "폴더 열기") }) AutomationProperties.SetName(button, $"{t.Name} {does}");
        }

        public override void Show()
        {
            var who = t.Peer is { } p ? t.Outgoing ? $"{p.Name}에게" : $"{p.Name}에게서" : t.Outgoing ? "방에 올리기" : "방에서 받기";
            var moving = t.State is TransferState.Running or TransferState.Waiting;
            var left = t.Speed > 1000 ? $", {Span(TimeSpan.FromSeconds(Math.Min(1e6, (t.Total - t.Done) / t.Speed)))} 남음" : "";
            Detail.Text = t.State switch
            {
                TransferState.Offered when t.Outgoing => $"{who} · {Amount(t.Files, t.Total)} · 받겠다고 하면 시작합니다",
                TransferState.Offered => t.Trouble ?? $"{p2()} 보내려고 합니다 · {Amount(t.Files, t.Total)}",
                TransferState.Running => $"{who} · {Size(t.Done)} / {Size(t.Total)}{(t.Speed > 0 ? $" · 초당 {Size((long)t.Speed)}{left}" : "")}",
                TransferState.Waiting => $"{who} · {Size(t.Done)} / {Size(t.Total)} · {(t.Done > 0 ? "연결되면 이어서 갑니다" : "차례를 기다립니다")}",
                TransferState.Done => $"{who} · {Amount(t.Files, t.Total)} · {(t is { Outgoing: true, Peer: null } ? "올렸습니다" : t.Outgoing ? "보냈습니다" : "받았습니다")}",
                TransferState.Declined => $"{who} · {(t.Outgoing ? "상대가 받지 않았습니다" : "거절했습니다")}",
                TransferState.Stopped => $"{who} · 멈췄습니다",
                _ => $"{who} · {t.Trouble}",
            };
            Detail.Classes.Set("bad", t.State == TransferState.Failed || t is { State: TransferState.Offered, Trouble: not null });
            bar.IsVisible = moving;
            bar.Value = t.Total > 0 ? (double)t.Done / t.Total : 0;
            accept.IsVisible = refuse.IsVisible = t is { State: TransferState.Offered, Outgoing: false };
            stop.IsVisible = moving || t is { State: TransferState.Offered, Outgoing: true };
            open.IsVisible = t is { State: TransferState.Done, Outgoing: false, Saved: not null };
            string p2() => $"{t.Peer?.Name} 님이";
        }
    }

    sealed class ShelfRow : Row
    {
        readonly Left left;

        public ShelfRow(Room room, Left left) : base(HomePage.Icon("IconFile"))
        {
            this.left = left;
            Title.Text = left.Name;
            if (left.Mine)
            {
                var remove = HomePage.IconButton("IconClose", $"{left.Name} 지우기", "서버에서 지우기");
                remove.Click += async (_, _) => { remove.IsEnabled = false; await room.RemoveAsync(left); remove.IsEnabled = true; };
                Buttons.Children.Add(remove);
            }
            AutomationProperties.SetName(Add("받기", "", () => room.Fetch(left)), $"{left.Name} 받기");
        }

        public override void Show() => Detail.Text = $"{(left.Mine ? "내가 올림" : left.By)} · {Amount(left.Files, left.Total)} · {Span(left.Until - DateTime.UtcNow)} 뒤 사라짐";
    }
}

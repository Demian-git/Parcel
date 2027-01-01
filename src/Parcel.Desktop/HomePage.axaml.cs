using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using IconPath = Avalonia.Controls.Shapes.Path;
using Avalonia.Layout;
using Avalonia.Media;
using Parcel.Core;

namespace Parcel.Desktop;

/// <summary>Every server with its drives and ports.</summary>
public partial class HomePage : Page
{
    readonly MainWindow window;
    readonly List<Action> rows = [];
    string drawn = "-";
    bool busy;

    public HomePage(MainWindow window)
    {
        this.window = window;
        Title = "드라이브";
        InitializeComponent();
        AddFirst.Click += (_, _) => window.Go(new ServerPage(window, null));
        InstallWinFsp.Click += async (_, _) => await PrepareAsync();
        InstallUpdate.Click += async (_, _) =>
        {
            busy = true;
            InstallUpdate.IsEnabled = false;
            var trouble = await window.UpdateAsync(p => UpdateNote.Text = $"받는 중 {p}%");
            if (trouble is not null) UpdateNote.Text = trouble;
            InstallUpdate.IsEnabled = true;
            busy = false;
        };
    }

    public HomePage() : this(null!) { }

    /// <summary>Installs WinFsp when it is missing. Done at the first start without being asked; the button is for another try.</summary>
    public async Task PrepareAsync()
    {
        if (WinFsp.Installed || !InstallWinFsp.IsVisible) return;
        InstallWinFsp.IsVisible = false;
        WinFspTitle.Text = "드라이브를 준비하고 있습니다";
        WinFspNote.Text = "폴더를 드라이브로 보여 주는 WinFsp를 공식 배포처(github.com/winfsp/winfsp)에서 받아 설치합니다. Windows가 물으면 “예”를 누르세요. 처음 한 번만 나옵니다.";
        var trouble = await WinFsp.InstallAsync(window.Places.Tools);
        WinFspTitle.Text = "드라이브를 쓰려면 WinFsp가 필요합니다";
        WinFspNote.Text = trouble;
        InstallWinFsp.IsVisible = true;
        window.Drives.TryNow();
        Refresh();
    }

    public override void Refresh()
    {
        var servers = window.Drives.Settings.Servers;
        WinFspCard.IsVisible = !WinFsp.Installed;
        UpdateCard.IsVisible = window.Update is not null;
        if (!busy) UpdateTitle.Text = $"새 버전 {window.Update?.Version}";
        Empty.IsVisible = servers.Count == 0;
        AddFirst.Classes.Set("primary", !WinFspCard.IsVisible);

        // Built again only when the list itself changed, so that focus and pointer stay where they are.
        var now = string.Join('|', servers.Select(s => $"{s.Id},{s.Title},{s.Address}:{string.Join(',', s.Drives.Select(d => d.Id + d.Letter + d.Name + d.Folder))}:{string.Join(',', s.Forwards.Select(f => $"{f.Id}{f.Name} {f.Remote} {f.Local}"))}"));
        if (now != drawn)
        {
            drawn = now;
            rows.Clear();
            Servers.Children.Clear();
            foreach (var server in servers) Servers.Children.Add(Card(server));
        }
        foreach (var show in rows) show();
    }

    Border Card(Server server)
    {
        var list = new StackPanel();
        var head = new Grid { ColumnDefinitions = new("*,Auto,Auto,Auto"), ColumnSpacing = 4, Margin = new Thickness(20, 12, 14, 12) };
        head.Children.Add(new StackPanel
        {
            Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = server.Title, Classes = { "h4" }, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = server.Address, Classes = { "small", "mono" }, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        });
        var add = Plus("드라이브 추가", $"{server.Title}에 드라이브 추가");
        add.Click += (_, _) => window.Go(new DrivePage(window, server, null));
        var port = Plus("포트 추가", $"{server.Title}에 포트 추가");
        port.Click += (_, _) => window.Go(new PortPage(window, server, null));
        var edit = IconButton("IconEdit", $"{server.Title} 서버 고치기", "서버 고치기");
        edit.Click += (_, _) => window.Go(new ServerPage(window, server));
        Grid.SetColumn(add, 1);
        Grid.SetColumn(port, 2);
        Grid.SetColumn(edit, 3);
        head.Children.AddRange([add, port, edit]);
        list.Children.Add(head);
        foreach (var drive in server.Drives)
        {
            var row = new DriveRow(window, server, drive);
            rows.Add(row.Show);
            list.Children.Add(new Border { Classes = { "line" } });
            list.Children.Add(row.View);
        }
        foreach (var forward in server.Forwards)
        {
            var row = new PortRow(window, server, forward);
            rows.Add(row.Show);
            list.Children.Add(new Border { Classes = { "line" } });
            list.Children.Add(row.View);
        }
        return new Border { Classes = { "card" }, Child = list };
    }

    static Button Plus(string text, string name)
    {
        var button = new Button
        {
            Classes = { "link" }, VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Icon("IconPlus", 14), new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } } },
        };
        AutomationProperties.SetName(button, name);
        return button;
    }

    internal static Viewbox Icon(string name, double size = 18) => new() { Width = size, Height = size, Child = new IconPath { Classes = { "icon" }, Data = (Geometry)Application.Current!.FindResource(name)! } };

    internal static Button IconButton(string icon, string name, string tip)
    {
        var button = new Button { Classes = { "icon" }, Content = Icon(icon), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, tip);
        return button;
    }

    /// <summary>What a drive is doing: a word, its colour, and what there is to know.</summary>
    internal static (string Say, string Look, string? More) Tell(DriveStatus status) => status switch
    {
        { State: DriveState.Failed, Trouble: { } t } => ("연결 안 됨", "bad", t.Text),
        { State: DriveState.Waiting, Trouble: { } t } => ("다시 시도 중", "warn", t.Text),
        { State: DriveState.Off, Uploads: > 0 and var n } => ("꺼짐", "warn", $"올리지 못한 파일 {n}개는 켜면 올립니다."),
        { State: DriveState.Off } => ("꺼짐", "", null),
        { State: DriveState.Starting } => ("연결하는 중", "", null),
        { Trouble: { } t } => ("확인 필요", "warn", t.Text),
        { Uploads: > 0 and var n } => ($"파일 {n}개 올리는 중", "look", null),
        { State: DriveState.Active } => ("연결됨", "good", null),
        _ => ("쉬는 중", "", null),
    };

    /// <summary>A line of the list: a mark, name and detail (or what is wrong), what it is doing, and its switch.</summary>
    abstract class Row
    {
        readonly TextBlock detail = new() { Classes = { "small", "wrap" } };
        readonly TextBlock word = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        readonly Border badge;
        readonly ToggleSwitch on = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        bool showing;

        protected Button Open { get; }
        public Grid View { get; }

        /// <param name="called">What it is called for those who do not see it.</param>
        protected Row(Control mark, string title, string called, string editing, Func<Page> change, Action<Page> go, Func<bool, Task> turn)
        {
            var text = new StackPanel
            {
                Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
                Children = { new TextBlock { Text = title, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis }, detail },
            };
            var dot = new TextBlock { Text = "●", FontSize = 8, VerticalAlignment = VerticalAlignment.Center };
            badge = new Border { Classes = { "badge" }, VerticalAlignment = VerticalAlignment.Center, Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, word } } };
            var inside = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 14 };
            inside.Children.Add(new Border { Classes = { "letter" }, Child = mark, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(text, 1);
            Grid.SetColumn(badge, 2);
            inside.Children.AddRange([text, badge]);
            Open = new Button { Classes = { "row" }, MinHeight = 64, Padding = new Thickness(20, 10, 12, 10), Content = inside };
            var edit = IconButton("IconEdit", $"{called} {editing}", editing);
            edit.Click += (_, _) => go(change());
            AutomationProperties.SetName(on, $"{called} 켜기");
            on.IsCheckedChanged += async (_, _) => { if (!showing) await turn(on.IsChecked == true); };

            View = new Grid { ColumnDefinitions = new("*,34,Auto"), ColumnSpacing = 2, Margin = new Thickness(0, 0, 20, 0) };
            Control[] parts = [Open, edit, on];
            for (var i = 0; i < parts.Length; i++) { Grid.SetColumn(parts[i], i); View.Children.Add(parts[i]); }
        }

        public abstract void Show();

        /// <param name="wrong">The detail tells what is wrong, in the colour of the badge.</param>
        protected void Show(string say, string look, string text, bool wrong, bool isOn)
        {
            (word.Text, detail.Text) = (say, text);
            foreach (var name in new[] { "bad", "warn", "look", "good" })
            {
                badge.Classes.Set(name, name == look);
                detail.Classes.Set(name, name == look && wrong);
            }
            showing = true;
            on.IsChecked = isOn;
            showing = false;
        }
    }

    sealed class DriveRow : Row
    {
        readonly MainWindow window;
        readonly Drive drive;
        readonly TextBlock letter;

        public DriveRow(MainWindow window, Server server, Drive drive)
            : this(window, server, drive, new TextBlock { Text = drive.Letter + ":", FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }) { }

        DriveRow(MainWindow window, Server server, Drive drive, TextBlock letter)
            : base(letter, DriveMount.TitleOf(server, drive), drive.Letter + ":", "드라이브 고치기", () => new DrivePage(window, server, drive), window.Go, on => window.Drives.SwitchAsync(drive, on))
        {
            (this.window, this.drive, this.letter) = (window, drive, letter);
            AutomationProperties.SetName(Open, $"{drive.Letter}: {DriveMount.TitleOf(server, drive)} 열기");
            Open.Click += (_, _) =>
            {
                if (window.Drives[drive].Status.State is DriveState.Failed or DriveState.Waiting) window.Drives[drive].TryNow();
                else if (OperatingSystem.IsWindows()) Process.Start("explorer.exe", drive.Letter + @":\")?.Dispose();
            };
        }

        public override void Show()
        {
            var now = window.Drives[drive].Status;
            var (say, look, more) = Tell(now);
            Show(say, look, more ?? (drive.Folder.Length > 0 ? drive.Folder : "홈 폴더"), more is not null, drive.On);
            var usable = now.State is DriveState.Active or DriveState.Resting;
            letter.Foreground = (IBrush)Application.Current!.FindResource(usable ? "Primary" : "Muted")!;
            Open.IsEnabled = usable || now.State is DriveState.Failed or DriveState.Waiting;
            ToolTip.SetTip(Open, usable ? "탐색기에서 열기" : "다시 시도");
        }
    }

    sealed class PortRow : Row
    {
        readonly MainWindow window;
        readonly Forward forward;
        readonly Viewbox mark;

        public PortRow(MainWindow window, Server server, Forward forward) : this(window, server, forward, Icon("IconPort")) { }

        PortRow(MainWindow window, Server server, Forward forward, Viewbox mark)
            : base(mark, PortPage.TitleOf(forward), PortPage.TitleOf(forward), "포트 고치기", () => new PortPage(window, server, forward), window.Go, on => window.Drives.SwitchAsync(forward, on))
        {
            (this.window, this.forward, this.mark) = (window, forward, mark);
            AutomationProperties.SetName(Open, $"{PortPage.TitleOf(forward)} 열기");
            Open.Click += (_, _) =>
            {
                if (window.Drives[forward].Status.State == ForwardState.Failed) window.Drives[forward].TryNow();
                else if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo($"http://localhost:{forward.Local}/") { UseShellExecute = true })?.Dispose();
            };
        }

        public override void Show()
        {
            var now = window.Drives[forward].Status;
            var (say, look) = now switch
            {
                { State: ForwardState.Failed } => ("연결 안 됨", "bad"),
                { State: ForwardState.Off } => ("꺼짐", ""),
                { State: ForwardState.Starting } => ("준비하는 중", ""),
                { Trouble: not null } => ("확인 필요", "warn"),
                { State: ForwardState.Active } => ("연결됨", "good"),
                _ => ("쉬는 중", ""),
            };
            Show(say, look, now.Trouble?.Text ?? $"localhost:{forward.Local} → 서버의 {forward.Remote}", now.Trouble is not null, forward.On);
            var usable = now.State is ForwardState.Ready or ForwardState.Active;
            ((IconPath)mark.Child!).Stroke = (IBrush)Application.Current!.FindResource(usable ? "Primary" : "Muted")!;
            Open.IsEnabled = usable || now.State == ForwardState.Failed;
            ToolTip.SetTip(Open, usable ? "브라우저에서 열기" : "다시 시도");
        }
    }
}

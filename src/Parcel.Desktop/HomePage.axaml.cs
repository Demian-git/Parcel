using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using IconPath = Avalonia.Controls.Shapes.Path;
using Avalonia.Layout;
using Avalonia.Media;
using Parcel.Core;

namespace Parcel.Desktop;

/// <summary>Every server with its drives.</summary>
public partial class HomePage : Page
{
    readonly MainWindow window;
    readonly List<Row> rows = [];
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
        var now = string.Join('|', servers.Select(s => $"{s.Id},{s.Title},{s.Address}:{string.Join(',', s.Drives.Select(d => d.Id + d.Letter + d.Name + d.Folder))}"));
        if (now != drawn)
        {
            drawn = now;
            rows.Clear();
            Servers.Children.Clear();
            foreach (var server in servers) Servers.Children.Add(Card(server));
        }
        foreach (var row in rows) row.Show();
    }

    Border Card(Server server)
    {
        var list = new StackPanel();
        var head = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 4, Margin = new Thickness(20, 12, 14, 12) };
        head.Children.Add(new StackPanel
        {
            Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = server.Title, Classes = { "h4" }, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = server.Address, Classes = { "small", "mono" }, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        });
        var add = new Button
        {
            Classes = { "link" }, VerticalAlignment = VerticalAlignment.Center,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Icon("IconPlus", 14), new TextBlock { Text = "드라이브 추가", VerticalAlignment = VerticalAlignment.Center } } },
        };
        AutomationProperties.SetName(add, $"{server.Title}에 드라이브 추가");
        add.Click += (_, _) => window.Go(new DrivePage(window, server, null));
        var edit = IconButton("IconEdit", $"{server.Title} 서버 고치기", "서버 고치기");
        edit.Click += (_, _) => window.Go(new ServerPage(window, server));
        Grid.SetColumn(add, 1);
        Grid.SetColumn(edit, 2);
        head.Children.AddRange([add, edit]);
        list.Children.Add(head);
        foreach (var drive in server.Drives)
        {
            var row = new Row(window, server, drive);
            rows.Add(row);
            list.Children.Add(new Border { Classes = { "line" } });
            list.Children.Add(row.View);
        }
        return new Border { Classes = { "card" }, Child = list };
    }

    internal static Viewbox Icon(string name, double size = 18) => new() { Width = size, Height = size, Child = new IconPath { Classes = { "icon" }, Data = (Geometry)Application.Current!.FindResource(name)! } };

    internal static Button IconButton(string icon, string name, string tip)
    {
        var button = new Button { Classes = { "icon" }, Content = Icon(icon), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, tip);
        return button;
    }

    /// <summary>One drive: letter, name and folder (or what is wrong), what it is doing, and its switch.</summary>
    sealed class Row
    {
        readonly MainWindow window;
        readonly Drive drive;
        readonly string folder;
        readonly TextBlock detail = new() { Classes = { "small", "wrap" } };
        readonly TextBlock word = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        readonly Border badge;
        readonly TextBlock letter;
        readonly ToggleSwitch on = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        readonly Button open, fresh;
        bool showing;

        public Grid View { get; }

        public Row(MainWindow window, Server server, Drive drive)
        {
            (this.window, this.drive) = (window, drive);
            var title = DriveMount.TitleOf(server, drive);
            letter = new TextBlock { Text = drive.Letter + ":", FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            folder = drive.Folder.Length > 0 ? drive.Folder : "홈 폴더";
            var text = new StackPanel
            {
                Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
                Children = { new TextBlock { Text = title, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis }, detail },
            };
            var dot = new TextBlock { Text = "●", FontSize = 8, VerticalAlignment = VerticalAlignment.Center };
            badge = new Border { Classes = { "badge" }, VerticalAlignment = VerticalAlignment.Center, Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, word } } };
            var inside = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 14 };
            inside.Children.Add(new Border { Classes = { "letter" }, Child = letter, VerticalAlignment = VerticalAlignment.Center });
            Grid.SetColumn(text, 1);
            Grid.SetColumn(badge, 2);
            inside.Children.AddRange([text, badge]);
            open = new Button { Classes = { "row" }, MinHeight = 64, Padding = new Thickness(20, 10, 12, 10), Content = inside };
            AutomationProperties.SetName(open, $"{drive.Letter}: {title} 열기");
            open.Click += (_, _) =>
            {
                if (window.Drives[drive].Status.State is DriveState.Failed or DriveState.Waiting) window.Drives[drive].TryNow();
                else if (OperatingSystem.IsWindows()) Process.Start("explorer.exe", drive.Letter + @":\")?.Dispose();
            };
            fresh = IconButton("IconRefresh", $"{drive.Letter}: 목록 새로 읽기", "다른 곳에서 바꾼 파일을 지금 보기");
            fresh.Click += async (_, _) => await window.Drives[drive].ForgetAsync();
            var edit = IconButton("IconEdit", $"{drive.Letter}: 드라이브 고치기", "드라이브 고치기");
            edit.Click += (_, _) => window.Go(new DrivePage(window, server, drive));
            AutomationProperties.SetName(on, $"{drive.Letter}: 켜기");
            on.IsCheckedChanged += async (_, _) => { if (!showing) await window.Drives.SwitchAsync(drive, on.IsChecked == true); };

            View = new Grid { ColumnDefinitions = new("*,34,34,Auto"), ColumnSpacing = 2, Margin = new Thickness(0, 0, 20, 0) };
            Control[] parts = [open, fresh, edit, on];
            for (var i = 0; i < parts.Length; i++) { Grid.SetColumn(parts[i], i); View.Children.Add(parts[i]); }
        }

        public void Show()
        {
            var now = window.Drives[drive].Status;
            var (say, look, more) = now switch
            {
                { State: DriveState.Failed, Trouble: { } t } => ("연결 안 됨", "bad", t.Text),
                { State: DriveState.Waiting, Trouble: { } t } => ("다시 시도 중", "warn", t.Text),
                { State: DriveState.Off, Uploads: > 0 and var n } => ("꺼짐", "warn", $"올리지 못한 파일 {n}개는 켜면 올립니다."),
                { State: DriveState.Off } => ("꺼짐", "", null),
                { State: DriveState.Starting } => ("연결하는 중", "", null),
                { Trouble: { } t } => ("확인 필요", "warn", t.Text),
                { Uploads: > 0 and var n } => ($"파일 {n}개 올리는 중", "look", null),
                { State: DriveState.Active } => ("사용 중", "good", null),
                _ => ("쉬는 중", "", null),
            };
            (word.Text, detail.Text) = (say, more ?? folder);
            foreach (var name in new[] { "bad", "warn", "look", "good" })
            {
                badge.Classes.Set(name, name == look);
                detail.Classes.Set(name, name == look && more is not null);
            }
            var usable = now.State is DriveState.Active or DriveState.Resting;
            letter.Foreground = (IBrush)Application.Current!.FindResource(usable ? "Primary" : "Muted")!;
            open.IsEnabled = usable || now.State is DriveState.Failed or DriveState.Waiting;
            ToolTip.SetTip(open, usable ? "탐색기에서 열기" : "다시 시도");
            fresh.IsVisible = usable;
            showing = true;
            on.IsChecked = drive.On;
            showing = false;
        }
    }
}

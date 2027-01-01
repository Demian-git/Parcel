using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Parcel.Core;
using IconPath = Avalonia.Controls.Shapes.Path;

namespace Parcel.Desktop;

/// <summary>A card for every server, with what it has of one kind: drives or ports.</summary>
/// <param name="add">What the button for one more says, as "드라이브 추가".</param>
/// <param name="key">All that is drawn of a server's rows, to see when it changed.</param>
sealed class ServerCards(MainWindow window, StackPanel into, string add, Func<Server, Page> adding, Func<Server, string> key, Func<Server, IEnumerable<Row>> rowsOf)
{
    readonly List<Row> rows = [];
    string drawn = "-";

    public void Refresh()
    {
        var servers = window.Drives.Settings.Servers;
        // Built again only when the list itself changed, so that focus and pointer stay where they are.
        var now = string.Join('|', servers.Select(s => $"{s.Id},{s.Title},{s.Address}:{key(s)}"));
        if (now != drawn)
        {
            drawn = now;
            rows.Clear();
            into.Children.Clear();
            foreach (var server in servers) into.Children.Add(Card(server));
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
        var more = Plus(add, $"{server.Title}에 {add}");
        more.Click += (_, _) => window.Go(adding(server));
        var edit = HomePage.IconButton("IconEdit", $"{server.Title} 서버 고치기", "서버 고치기");
        edit.Click += (_, _) => window.Go(new ServerPage(window, server));
        Grid.SetColumn(more, 1);
        Grid.SetColumn(edit, 2);
        head.Children.AddRange([more, edit]);
        list.Children.Add(head);
        foreach (var row in rowsOf(server))
        {
            rows.Add(row);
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
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { HomePage.Icon("IconPlus", 14), new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } } },
        };
        AutomationProperties.SetName(button, name);
        return button;
    }
}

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
        var edit = HomePage.IconButton("IconEdit", $"{called} {editing}", editing);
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

/// <summary>A drive, which opens in Explorer.</summary>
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
        var (say, look, more) = HomePage.Tell(now);
        Show(say, look, more ?? (drive.Folder.Length > 0 ? drive.Folder : "홈 폴더"), more is not null, drive.On);
        var usable = now.State is DriveState.Active or DriveState.Resting;
        letter.Foreground = (IBrush)Application.Current!.FindResource(usable ? "Primary" : "Muted")!;
        Open.IsEnabled = usable || now.State is DriveState.Failed or DriveState.Waiting;
        ToolTip.SetTip(Open, usable ? "탐색기에서 열기" : "다시 시도");
    }
}

/// <summary>A port, which opens in the browser.</summary>
sealed class PortRow : Row
{
    readonly MainWindow window;
    readonly Forward forward;
    readonly Viewbox mark;

    public PortRow(MainWindow window, Server server, Forward forward) : this(window, server, forward, HomePage.Icon("IconPort")) { }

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

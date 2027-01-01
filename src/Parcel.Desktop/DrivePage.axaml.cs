using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Parcel.Core;

namespace Parcel.Desktop;

/// <summary>A letter for a folder on the server, which is chosen by walking through its folders.</summary>
public partial class DrivePage : Page
{
    readonly MainWindow window;
    readonly Server server;
    readonly Drive? old;
    CancellationTokenSource reading = new();
    bool removing;

    public DrivePage(MainWindow window, Server server, Drive? old)
    {
        (this.window, this.server, this.old) = (window, server, old);
        (Title, Note) = (old is null ? "드라이브 추가" : $"{old.Letter}: {DriveMount.TitleOf(server, old)}", server.Title);
        InitializeComponent();
        var letters = window.Drives.FreeLetters(old).ToList();
        if (old is not null && !letters.Contains(old.Letter)) letters.Insert(0, old.Letter);
        Letter.ItemsSource = letters.Select(l => l + ":").ToList();
        Letter.SelectedIndex = old is null ? 0 : letters.IndexOf(old.Letter);
        (DriveName.Text, Folder.Text) = (old?.Name, old?.Folder ?? "");
        Save.Content = old is null ? "드라이브 만들기" : "저장";
        Remove.IsVisible = old is not null;

        Folder.TextChanged += (_, _) => Named();
        Folder.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await ReadAsync(); } };
        HomeFolder.Click += async (_, _) => await GoAsync("");
        Root.Click += async (_, _) => await GoAsync("/");
        Find.Click += async (_, _) => await FindAsync();
        Up.Click += async (_, _) => await GoAsync(Above(Path));
        Cancel.Click += (_, _) => window.GoHome();
        Save.Click += SaveAsync;
        Remove.Click += RemoveAsync;
        DetachedFromVisualTree += (_, _) => reading.Cancel();
        Named();
        _ = ReadAsync();
    }

    public DrivePage() : this(null!, null!, null) { }

    string Path => Folder.Text?.Trim() is { Length: > 1 } path ? path.TrimEnd('/') is { Length: > 0 } cut ? cut : "/" : Folder.Text?.Trim() ?? "";

    internal static string Above(string path) => path.LastIndexOf('/') switch { < 0 => "", 0 => "/", var at => path[..at] };

    internal static string Below(string path, string name) => path.Length == 0 ? name : path.EndsWith('/') ? path + name : path + "/" + name;

    void Named() => DriveName.PlaceholderText = DriveMount.TitleOf(server, new Drive { Folder = Path });

    Task GoAsync(string path)
    {
        Folder.Text = path;
        return ReadAsync();
    }

    async Task ReadAsync()
    {
        await reading.CancelAsync();
        reading = new CancellationTokenSource();
        var ct = reading.Token;
        var path = Path;
        Up.IsEnabled = path is not ("" or "/");
        Folders.Children.Clear();
        ListNote.Text = "읽는 중";
        List<string> folders, files;
        Trouble? trouble;
        try { (folders, files, trouble) = await window.Drives.Check.ListAsync(server, path, ct); }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested) return;
        ListNote.Text = trouble?.Text ?? (folders.Count + files.Count == 0 ? "빈 폴더입니다. 그대로 쓸 수 있습니다." : "");
        ListScroll.Offset = default;
        // A folder may hold thousands; the box above takes any path.
        const int most = 500;
        foreach (var name in folders.Take(most)) Folders.Children.Add(Row("IconFolder", name, () => GoAsync(Below(path, name))));
        // Files cannot be chosen, but without them a folder that holds only files looks empty.
        foreach (var name in files.Take(most - Math.Min(most, folders.Count)))
            Folders.Children.Add(new Border { Padding = new Thickness(16, 6), MinHeight = 38, Opacity = 0.6, Child = Line("IconFile", name) });
        if (folders.Count + files.Count - Folders.Children.Count is > 0 and var more)
            Folders.Children.Add(new TextBlock { Classes = { "small" }, Margin = new Thickness(16, 8), Text = $"그 밖에 {more:N0}개" });
    }

    /// <summary>Shows the folders the user was given, wherever they are, in place of the list. Only when asked, as the server has to look for them.</summary>
    async Task FindAsync()
    {
        await reading.CancelAsync();
        reading = new CancellationTokenSource();
        var ct = reading.Token;
        Folders.Children.Clear();
        ListScroll.Offset = default;
        ListNote.Text = "찾는 중";
        Given given;
        try { given = await GivenFolders.FindAsync(server, ct: ct); }
        catch (OperationCanceledException) { return; }
        if (ct.IsCancellationRequested) return;
        ListNote.Text = given.Trouble?.Text ?? (given.Folders.Count + given.Disks.Count == 0 ? "허용된 폴더를 찾지 못했습니다." : "");
        foreach (var row in Found(given)) Folders.Children.Add(row);
        if (given.Disks.Count == 0) return;
        Folders.Children.Add(Say("아래 저장장치는 아직 보지 않았습니다. 고르면 그것만 찾아봅니다. 하드디스크가 멈춰 있었다면 켜지느라 10초 넘게 걸릴 수 있습니다."));
        foreach (var disk in given.Disks)
        {
            Button row = null!;
            row = Row("IconServer", disk, async () =>
            {
                row.IsEnabled = false;
                row.Content = Line("IconServer", $"{disk} 찾는 중");
                Given more;
                try { more = await GivenFolders.FindAsync(server, disk, ct); }
                catch (OperationCanceledException) { return; }
                if (ct.IsCancellationRequested) return;
                var at = Folders.Children.IndexOf(row);
                Folders.Children.RemoveAt(at);
                Folders.Children.InsertRange(at, more.Trouble is not null ? [Say($"{disk}: {more.Trouble.Text}")] : more.Folders.Count == 0 && more.Whole ? [Say($"{disk}: 허용된 폴더가 없습니다.")] : Found(more));
            });
            Folders.Children.Add(row);
        }
    }

    IEnumerable<Control> Found(Given given)
    {
        foreach (var path in given.Folders.Take(500)) yield return Row("IconFolder", path, () => GoAsync(path));
        if (!given.Whole) yield return Say("오래 걸려서 다 찾지 못했습니다.");
    }

    internal static TextBlock Say(string text) => new() { Classes = { "small", "wrap" }, Margin = new Thickness(16, 8), Text = text };

    internal static Button Row(string icon, string name, Func<Task> does)
    {
        var row = new Button { Classes = { "row" }, CornerRadius = new CornerRadius(6), Content = Line(icon, name) };
        row.Click += async (_, _) => await does();
        return row;
    }

    static StackPanel Line(string icon, string name) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 12,
        Children = { HomePage.Icon(icon), new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center } },
    };

    async void SaveAsync(object? sender, RoutedEventArgs e)
    {
        Problem.IsVisible = false;
        if (Letter.SelectedItem is not string letter) { Tell("비어 있는 드라이브 문자를 고르세요."); return; }
        Save.IsEnabled = false;
        var drive = new Drive { Id = old?.Id ?? new Drive().Id, Letter = letter[..1], Name = DriveName.Text?.Trim() ?? "", Folder = Path };
        if (await window.Drives.PutAsync(server, drive)) { window.GoHome(); return; }
        Save.IsEnabled = true;
        Tell("아직 서버에 올리지 못한 파일이 있어 폴더를 바꾸지 않았습니다. 다 올린 다음 바꾸세요.");
    }

    void Tell(string text)
    {
        ProblemText.Text = text;
        Problem.IsVisible = true;
        Problem.BringIntoView();
    }

    async void RemoveAsync(object? sender, RoutedEventArgs e)
    {
        if (!removing)
        {
            removing = true;
            Remove.Content = "정말 지우기";
            RemoveNote.Text = "이 PC에서 드라이브만 없앱니다. 서버의 파일은 그대로 있습니다.";
            RemoveNote.IsVisible = true;
            return;
        }
        Remove.IsEnabled = false;
        if (await window.Drives.RemoveAsync(server, old!)) { window.GoHome(); return; }
        Remove.IsEnabled = true;
        RemoveNote.Text = "아직 서버에 올리지 못한 파일이 있어 지우지 않았습니다. 드라이브를 켜서 다 올린 다음 지우세요.";
    }
}

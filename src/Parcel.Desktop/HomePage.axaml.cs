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
    readonly ServerCards cards;
    bool busy;

    public HomePage(MainWindow window)
    {
        this.window = window;
        Title = "드라이브";
        InitializeComponent();
        cards = new ServerCards(window, Servers, "드라이브 추가", server => new DrivePage(window, server, null),
            server => string.Join(',', server.Drives.Select(d => d.Id + d.Letter + d.Name + d.Folder)), server => server.Drives.Select(d => new DriveRow(window, server, d)));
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
        WinFspCard.IsVisible = !WinFsp.Installed;
        UpdateCard.IsVisible = window.Update is not null;
        if (!busy) UpdateTitle.Text = $"새 버전 {window.Update?.Version}";
        Empty.IsVisible = window.Drives.Settings.Servers.Count == 0;
        AddFirst.Classes.Set("primary", !WinFspCard.IsVisible);
        cards.Refresh();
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
}

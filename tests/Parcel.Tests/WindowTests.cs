using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Parcel.Core;
using Parcel.Desktop;
using Parcel.Tests;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(HeadlessApp))]

namespace Parcel.Tests;

public static class HeadlessApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>The window as a user goes through it, with a real server behind. PARCEL_SHOTS keeps a picture of each step.</summary>
public sealed class WindowTests : IAsyncDisposable
{
    readonly string home = Directory.CreateTempSubdirectory("parcel-window-").FullName;
    readonly SftpServer sftp = new(SftpServer.HasOpenSsh);
    readonly Places places;
    readonly Drives drives;
    readonly MainWindow window;

    public WindowTests()
    {
        places = new Places(home);
        drives = new Drives(SftpServer.Rclone, places) { Settings = { RestSeconds = SftpServer.Idle } };
        window = new MainWindow(drives, places);
        drives.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(window.Refresh);
    }

    [AvaloniaFact]
    public async Task A_first_server_and_drive()
    {
        foreach (var name in new[] { "사진", "영화", "문서", ".config" }) Directory.CreateDirectory(Path.Combine(sftp.Files, name));
        foreach (var name in new[] { "메모.txt", "사진/바다.jpg", "사진/산.jpg" }) File.WriteAllText(Path.Combine(sftp.Files, name), "x");
        File.WriteAllText(Path.Combine(sftp.Files, "사진", "바다.txt"), "파도");
        window.Show();
        Shot("1-empty");

        Click(Get<Button>("AddServer"));
        // Nothing of this PC is filled in by itself.
        foreach (var name in new[] { "Host", "Port", "User", "ServerName", "KeyFile", "Passphrase" }) Assert.True(string.IsNullOrEmpty(Get<TextBox>(name).Text), name);
        Shot("1-new");
        Click(Get<Button>("Import"));
        var known = window.GetVisualDescendants().OfType<ServerPage>().Single().Known!;
        Assert.True(known.IsOpen);
        Assert.NotEmpty(known.Items);
        Shot("1-import");
        known.Hide();
        Get<TextBox>("KeyFile").Text = sftp.Key;
        Click(Get<Button>("Save"));
        Assert.Equal("서버 주소를 입력하세요.", Get<TextBlock>("ProblemText").Text);
        (Get<TextBox>("Host").Text, Get<TextBox>("Port").Text, Get<TextBox>("User").Text, Get<TextBox>("ServerName").Text) = ("127.0.0.1", "1", Environment.UserName, "집 서버");
        Click(Get<Button>("Save"));
        await Until(() => Get<Border>("Problem").IsVisible);
        Shot("2-refused");
        Get<TextBox>("Port").Text = sftp.Port.ToString();
        Click(Get<Button>("Save"));
        await Until(() => Get<Border>("FirstTime").IsVisible);
        Assert.StartsWith("ECDSA 256 SHA256:", Get<SelectableTextBlock>("Print").Text);
        Assert.Empty(drives.Settings.Servers);
        Shot("3-fingerprint");

        Click(Get<Button>("Save"));
        await Until(() => window.GetVisualDescendants().OfType<TextBox>().Any(b => b.Name == "Folder"));
        Get<TextBox>("Folder").Text = sftp.Remote;
        Get<TextBox>("Folder").RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
        await Until(() => Get<StackPanel>("Folders").Children.Count == 5);
        Shot("4-folders");
        if (SftpServer.HasOpenSsh)
        {
            Click(Get<Button>("Find"));
            await Until(() => Get<StackPanel>("Folders").GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
            Shot("4-given");
            // Looking changes nothing that is chosen.
            Assert.Equal(sftp.Remote, Get<TextBox>("Folder").Text);
            Get<TextBox>("Folder").RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
            await Until(() => Get<StackPanel>("Folders").GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "사진"));
        }
        Click((Button)Get<StackPanel>("Folders").Children.First(c => c.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "사진")));
        Assert.EndsWith("사진", Get<TextBox>("Folder").Text);
        // A folder with nothing but files must not look empty.
        await Until(() => Get<StackPanel>("Folders").GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "바다.jpg"));
        Assert.Equal(3, Get<StackPanel>("Folders").Children.Count);
        Assert.Equal("", Get<TextBlock>("ListNote").Text);
        Shot("4b-only-files");
        Click(Get<Button>("Save"));

        await Until(() => drives.All.SingleOrDefault()?.Status.State is DriveState.Active or DriveState.Resting);
        var mount = drives.All.Single();
        Assert.Equal("파도", File.ReadAllText(Path.Combine(mount.Target + Path.DirectorySeparatorChar, "바다.txt")));
        Assert.Equal("집 서버", drives.Settings.Servers.Single().Name);
        await Until(() => Texts().Contains("연결됨"));
        Shot("5-drive");
        await Until(() => Texts().Contains("쉬는 중"));

        // Off and on again with its switch.
        var on = window.GetVisualDescendants().OfType<ToggleSwitch>().Single();
        on.IsChecked = false;
        await Until(() => Texts().Contains("꺼짐"));
        Assert.False(SettingsFile.Load(places.Settings).Drives.Single().Drive.On);

        Click(window.FindControl<Button>("OpenSettings")!);
        Shot("6-settings");
        Assert.Equal("30분", Get<ComboBox>("Idle").SelectedItem);
        Get<ComboBox>("Idle").SelectedItem = "1시간";
        Assert.Equal(3600, SettingsFile.Load(places.Settings).IdleSeconds);
        Shot("6-settings-30");
        window.GoHome();
        Click(window.GetVisualDescendants().OfType<Button>().First(b => Avalonia.Automation.AutomationProperties.GetName(b) == $"{mount.Drive.Letter}: 드라이브 고치기"));
        Shot("7-edit");
        Click(Get<Button>("Remove"));
        Assert.Single(drives.Settings.Drives);
        Click(Get<Button>("Remove"));
        await Until(() => !drives.Settings.Drives.Any());
    }

    [AvaloniaFact]
    public async Task A_port()
    {
        window.Show();
        Click(Get<Button>("OpenPorts"));
        Shot("p0-empty");
        var server = sftp.Server("집 서버");
        await drives.PutAsync(server);
        await Until(() => Texts().Contains("포트 추가"));
        Click(Named("집 서버에 포트 추가"));
        foreach (var name in new[] { "Remote", "Local", "PortName" }) Assert.True(string.IsNullOrEmpty(Get<TextBox>(name).Text), name);
        Shot("p1-new");
        Click(Get<Button>("Save"));
        Assert.Equal("서버의 포트를 1부터 65535까지의 숫자로 입력하세요.", Get<TextBlock>("ProblemText").Text);
        // The SSH server's own port is taken on this PC.
        if (SftpServer.HasOpenSsh)
        {
            File.WriteAllText(sftp.Allowed, $"permitopen=\"127.0.0.1:{sftp.Port}\" " + File.ReadAllText(sftp.Allowed));
            Assert.Null((await drives.Check.ListAsync(server)).Trouble);
            Click(Get<Button>("Find"));
            await Until(() => Get<StackPanel>("Found").Children[0] is Button);
            Shot("p1-found");
            Click((Button)Get<StackPanel>("Found").Children[0]);
            Assert.Equal(sftp.Port.ToString(), Get<TextBox>("Remote").Text);
        }
        else Get<TextBox>("Remote").Text = sftp.Port.ToString();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Click(Get<Button>("Save"));
        Assert.Contains("다른 프로그램이 쓰고 있습니다", Get<TextBlock>("ProblemText").Text);
        Shot("p2-taken");
        var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        free.Start();
        var here = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
        free.Dispose();
        (Get<TextBox>("Local").Text, Get<TextBox>("PortName").Text) = (here.ToString(), "영화 서버");
        await Until(() => Get<TextBlock>("Says").Text!.Contains($"localhost:{here}로"));
        Click(Get<Button>("Save"));
        await Until(() => Texts().Contains("쉬는 중") && Texts().Contains($"localhost:{here} → 서버의 {sftp.Port}"));
        Shot("p3-listed");

        Click(Named("집 서버에 포트 추가"));
        (Get<TextBox>("Remote").Text, Get<TextBox>("Local").Text) = ("80", here.ToString());
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Click(Get<Button>("Save"));
        Assert.Contains("“영화 서버”에서 쓰고 있습니다", Get<TextBlock>("ProblemText").Text);
        // Ports are not among the drives.
        window.GoHome();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain("포트 추가", Texts());
        Assert.Empty(window.GetVisualDescendants().OfType<ToggleSwitch>());
        Click(Get<Button>("OpenPorts"));
        window.GetVisualDescendants().OfType<ToggleSwitch>().Single().IsChecked = false;
        await Until(() => Texts().Contains("꺼짐"));
        Assert.False(ForwardMount.Taken(here));
        Click(Named("영화 서버 포트 고치기"));
        Click(Get<Button>("Remove"));
        await Until(() => server.Forwards.Count == 0 && Get<TextBlock>("TopTitle").Text == "포트");
    }

    [AvaloniaFact]
    public async Task The_tray_turns_drives_on_with_ten_minutes()
    {
        var server = sftp.Server("집 서버");
        var (first, other) = (new Drive { Letter = "X", Name = "사진", Folder = sftp.Remote, On = false }, new Drive { Letter = "Y", Name = "문서", Folder = sftp.Remote });
        server.Drives.AddRange([first, other]);
        await drives.PutAsync(new Server { Id = server.Id, Name = server.Name, Host = server.Host, Port = server.Port, User = server.User, KeyFile = server.KeyFile, HostKeys = server.HostKeys });
        foreach (var drive in new[] { first, other }) await drives.PutAsync(drives.Settings.Servers.Single(), drive);
        await Until(() => drives[other].Status.State is DriveState.Active or DriveState.Resting);

        var panel = new TrayPanel(drives, null);
        drives.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(panel.Refresh);
        var asked = false;
        panel.OpenWindow += () => asked = true;
        panel.Show();
        Shot("t1-tray", panel);
        ToggleSwitch Switch(string letter) => panel.GetVisualDescendants().OfType<ToggleSwitch>().Single(s => Avalonia.Automation.AutomationProperties.GetName(s) == letter + ": 켜기");
        Assert.Equal((false, true), (Switch("X").IsChecked, Switch("Y").IsChecked));

        Switch("X").IsChecked = true;
        await Until(() => drives[first].Status.State is DriveState.Active or DriveState.Resting);
        await Task.Delay(400); // The switch slides.
        Shot("t2-tray-on", panel);
        Assert.Equal((600, 1800), (drives.Settings.LimitOf(first), drives.Settings.LimitOf(other)));
        Assert.Equal([true, false], SettingsFile.Load(places.Settings).Drives.Select(d => d.Drive.FromTray));
        // The setting is for the others.
        drives.OffAfter(3600);
        Assert.Equal((600, 3600), (drives.Settings.LimitOf(first), drives.Settings.LimitOf(other)));

        Switch("X").IsChecked = false;
        await Until(() => drives[first].Status.State == DriveState.Off);
        // From the window, the setting counts again.
        await drives.SwitchAsync(first, true);
        await Until(() => drives[first].Status.State is DriveState.Active or DriveState.Resting);
        Assert.Equal(3600, drives.Settings.LimitOf(first));
        Click(panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "OpenParcel"));
        Assert.True(asked);
        Assert.False(panel.IsVisible);

        var none = new TrayPanel(new Drives(SftpServer.Rclone, new Places(Path.Combine(home, "none"))), null);
        none.Show();
        Shot("t3-tray-empty", none);
        Assert.False(none.FindControl<TextBlock>("Limit")!.IsVisible);
        none.Close();
    }

    Button Named(string name) => window.GetVisualDescendants().OfType<Button>().First(b => Avalonia.Automation.AutomationProperties.GetName(b) == name);

    [AvaloniaFact]
    public async Task Every_state_of_a_drive_is_told()
    {
        // Drives of servers that are not there, for a picture of a full list.
        drives.Settings.Servers.Add(new Server { Name = "집 NAS", Host = "nas.example.com", User = "kim", Drives = { new Drive { Letter = "X", Folder = "/data/사진", On = false }, new Drive { Letter = "Y", Folder = "/data/영화", On = false } }, Forwards = { new Forward { Name = "Jellyfin", Remote = 8096, Local = 8096, On = false }, new Forward { Remote = 5432, Local = 15432, On = false } } });
        drives.Settings.Servers.Add(new Server { Name = "회사", Host = "files.example.com", Port = 2222, User = "minji", KeyFile = "/none", Drives = { new Drive { Letter = "Z", Name = "공유 문서", Folder = "/srv/share", On = false } } });
        drives.Save();
        var full = new Drives(SftpServer.Rclone, places);
        var second = new MainWindow(full, places);
        second.Show();
        Assert.Equal(3, second.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text == "꺼짐"));
        Shot("8-servers", second);
        second.GoPorts();
        Shot("8-ports", second);
        Assert.Equal(2, second.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Text == "꺼짐"));
        second.GoHome();
        // Its key file is not there.
        var broken = full.Settings.Servers[1];
        await full.SwitchAsync(broken.Drives[0], true);
        for (var i = 0; i < 100 && full[broken.Drives[0]].Status.State != DriveState.Failed; i++) await Task.Delay(50);
        second.Refresh();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var said = second.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("연결 안 됨", said);
        Assert.Contains("비밀키 파일이 그 자리에 없습니다.", said);
        await Task.Delay(400); // The switch slides.
        Shot("9-failed", second);
        second.Go(new ServerPage(second, broken));
        Shot("9-server", second);
        await full.DisposeAsync();
        second.Close();
    }

    IEnumerable<string?> Texts() => window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text);

    T Get<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    static void Click(Button button)
    {
        Assert.True(button.IsEffectivelyEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        // A new page is only there to be found once it is laid out.
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    async Task Until(Func<bool> done)
    {
        for (var i = 0; !done(); i++)
        {
            Assert.True(i < 300, "Waited too long. On screen: " + string.Join(" / ", Texts()));
            await Task.Delay(100);
            await drives.RefreshAsync();
        }
    }

    void Shot(string name, Window? of = null)
    {
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        if (Environment.GetEnvironmentVariable("PARCEL_SHOTS") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        (of ?? window).CaptureRenderedFrame()!.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
    }

    public async ValueTask DisposeAsync()
    {
        await drives.DisposeAsync();
        sftp.Dispose();
        try { Directory.Delete(home, true); } catch (IOException) { }
    }
}

public sealed class TrayPlaceTests
{
    [Theory]
    [InlineData(1850, 1060, 1572, 732)] // Taskbar below: as far right as there is room.
    [InlineData(1000, 1060, 830, 732)]
    [InlineData(1850, 10, 1572, 8)] // Above.
    [InlineData(10, 1000, 8, 732)] // On the left.
    public void The_tray_panel_stays_on_the_screen(int x, int y, int left, int top) =>
        Assert.Equal(new PixelPoint(left, top), TrayPanel.Spot(new PixelRect(0, 0, 1920, 1040), new PixelPoint(x, y), new PixelSize(340, 300), 8));
}

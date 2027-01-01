using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Parcel.Core;
using Parcel.Core.Rooms;
using Parcel.Desktop;
using Xunit;

namespace Parcel.Tests;

/// <summary>The room as a user goes through it, with real others in it.</summary>
public sealed class RoomWindowTests : RoomTests
{
    readonly MainWindow window;
    readonly Places places;
    readonly Drives drives;

    public RoomWindowTests()
    {
        places = new Places(Path.Combine(home, "app"));
        drives = new Drives(SftpServer.Rclone, places);
        drives.Settings.Servers.Add(new Server { Name = "집 서버", Host = "nas.example.com", User = "kim" });
        drives.Settings.Servers.Add(new Server { Host = "files.example.com", User = "minji", Port = 2222 });
        drives.Save();
        window = Open();
    }

    MainWindow Open()
    {
        var made = new MainWindow(new Drives(SftpServer.Rclone, places), places) { Height = 900 };
        // There is no SSH server to put the room's program on, so the test has one already.
        made.Rooms.Instead = ((server, _) => server.Host == "nas.example.com" ? Task.CompletedTask : throw new InvalidOperationException("이 서버는 안 됩니다."), DoorOf);
        made.Rooms.Changed += () => Dispatcher.UIThread.Post(made.Refresh);
        made.Show();
        return made;
    }

    [AvaloniaFact]
    public async Task Open_a_room_send_and_leave_files()
    {
        Click(Get<Button>("OpenRoom"));
        foreach (var name in new[] { "MyName", "InviteBox" }) Assert.True(string.IsNullOrEmpty(Get<TextBox>(name).Text), name);
        Shot("room-1-empty");
        Click(Get<Button>("Open"));
        Assert.Equal("내 이름을 입력하세요.", Get<TextBlock>("ProblemText").Text);
        Get<TextBox>("MyName").Text = "가람";
        Click(Get<Button>("Open"));
        await See(() => Texts().Contains("방을 만들 서버를 고르세요."));
        Get<ComboBox>("Servers").SelectedIndex = 1;
        Click(Get<Button>("Open"));
        await See(() => Texts().Contains("이 서버는 안 됩니다."));
        Shot("room-2-wrong");
        Get<ComboBox>("Servers").SelectedIndex = 0;
        Click(Get<Button>("Open"));
        await See(() => window.Rooms.Room is not null && Get<StackPanel>("Inside").IsVisible);
        Shot("room-3-alone");

        var invite = Invite.Parse(Get<SelectableTextBlock>("InviteText").Text!)!;
        var (b, c) = (await EnterAsync(invite, "나리"), await EnterAsync(invite, "다온", straight: false));
        await See(() => Texts().Contains("직접 연결") && Texts().Contains("서버 거쳐서"));
        var mine = window.Rooms.Room!;
        var (film, photos) = (Make("여행 영상.mp4", 30_000_000), Make("가족 사진/1.jpg", 2_400_000));
        await b.OfferAsync(b.Peers.Where(p => p.Name == "가람"), [film]);
        await mine.OfferAsync(mine.Peers, [Path.GetDirectoryName(photos)!]);
        await mine.LeaveAsync([Make("회의록.docx", 84_000)], TimeSpan.FromDays(1));
        await b.LeaveAsync([Make("설치 파일.zip", 9_300_000)], TimeSpan.FromHours(6));
        await See(() => mine.Shelf.Length == 2 && Texts().Any(t => t!.StartsWith("나리 님이 보내려고 합니다")));
        Assert.Equal("방 (1)", AutomationProperties.GetName(Get<Button>("OpenRoom")));
        Shot("room-4-full");
        Click(Named("여행 영상.mp4 받기"));
        await See(() => mine.Transfers.Any(t => t is { Name: "여행 영상.mp4", State: TransferState.Done }));
        Same(film, Path.Combine(places.Downloads, "여행 영상.mp4"));
        Click(Named("설치 파일.zip 받기"));
        await See(() => File.Exists(Path.Combine(places.Downloads, "설치 파일.zip")) && mine.Transfers.Count(t => t.State == TransferState.Done) == 3);
        Click(Named("회의록.docx 지우기"));
        await See(() => mine.Shelf.Length == 1);
        Shot("room-5-done");
        Click(Get<Button>("Clear"));
        await See(() => mine.Transfers.All(t => !t.Over));

        // The app starts again and is back by itself, as the same member. The name and the server are still there.
        await window.Rooms.DisposeAsync();
        window.Close();
        var second = Open();
        _ = second.Rooms.ReturnAsync();
        await See(() => second.Rooms.Room is { State: RoomState.In });
        Assert.Equal((mine.Me, invite.ToString()), (second.Rooms.Room!.Me, second.Rooms.Room.Invite.ToString()));
        await second.Rooms.LeaveAsync();
        second.Close();
        var third = Open();
        await third.Rooms.ReturnAsync();
        third.GoRoom();
        Dispatcher.UIThread.RunJobs();
        Assert.Null(third.Rooms.Room);
        Assert.Equal(("가람", third.Drives.Settings.Servers[0].Id), (third.Rooms.Settings.Name, third.Rooms.Settings.Server));
        third.Close();
        await drives.DisposeAsync();
    }

    IEnumerable<string?> Texts() => window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text is not null).Select(t => t.Text);
    T Get<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);
    Button Named(string name) => window.GetVisualDescendants().OfType<Button>().Last(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == name);

    static void Click(Button button)
    {
        Assert.True(button.IsEffectivelyEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    async Task See(Func<bool> done)
    {
        for (var i = 0; !done(); i++) { Assert.True(i < 300, "Waited too long. On screen: " + string.Join(" / ", Texts())); await Task.Delay(50); Dispatcher.UIThread.RunJobs(); }
    }

    void Shot(string name)
    {
        window.Refresh();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        if (Environment.GetEnvironmentVariable("PARCEL_SHOTS") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        window.CaptureRenderedFrame()!.Save(Path.Combine(folder, name + ".png"), PngBitmapEncoderOptions.Default);
    }
}

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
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
        made.Rooms.Instead = (server => server.Host == "nas.example.com" ? Task.CompletedTask : throw new InvalidOperationException("이 서버는 안 됩니다."), _ => Door);
        made.Rooms.Changed += () => Dispatcher.UIThread.Post(made.Refresh);
        made.Show();
        return made;
    }

    [AvaloniaFact]
    public async Task Open_a_room_send_and_leave_files()
    {
        Click(Get<Button>("OpenRoom"));
        Assert.True(string.IsNullOrEmpty(Get<TextBox>("MyName").Text));
        Assert.Equal(-1, Get<ComboBox>("Servers").SelectedIndex);
        Shot("room-1-empty");
        Click(Get<Button>("Enter"));
        Assert.Equal("내 이름을 입력하세요.", Get<TextBlock>("ProblemText").Text);
        Get<TextBox>("MyName").Text = "가람";
        Click(Get<Button>("Enter"));
        await See(() => Texts().Contains("서버를 고르세요."));
        Get<ComboBox>("Servers").SelectedIndex = 1;
        Click(Get<Button>("Enter"));
        await See(() => Texts().Contains("이 서버는 안 됩니다."));
        Shot("room-2-wrong");
        Get<ComboBox>("Servers").SelectedIndex = 0;
        Click(Get<Button>("Enter"));
        await See(() => window.Rooms.Room is not null && Get<StackPanel>("Inside").IsVisible);
        Shot("room-3-alone");
        // Alone, what is dragged here can only be put into the room.
        var hint = await HoldAsync(Make("혼자.txt", 10));
        Drag(RawDragEventType.DragEnter, hint, new Point(600, 500));
        Assert.Equal(["방에 올려 두기"], Fields().Keys);
        Shot("room-3-drop");
        Drag(RawDragEventType.DragLeave, hint, new Point(-5, -5));
        await See(() => Fields().Count == 0);

        Assert.Contains("집 서버의 방", Texts());
        var (b, c) = (await EnterAsync("나리"), await EnterAsync("다온", straight: false));
        await See(() => Texts().Contains("직접 연결") && Texts().Contains("서버 거쳐서"));
        var mine = window.Rooms.Room!;
        var (film, photos) = (Make("여행 영상.mp4", 30_000_000), Make("가족 사진/1.jpg", 2_400_000));
        await b.OfferAsync(b.Peers.Where(p => p.Name == "가람"), [film]);

        // Dragged over any page of the window. A folder and a file at once, to everybody.
        Click(Get<Button>("OpenHome"));
        var both = await HoldAsync(Path.GetDirectoryName(photos)!, Make("지도.png", 1_200_000));
        Drag(RawDragEventType.DragEnter, both, new Point(100, 300));
        Drag(RawDragEventType.DragOver, both, new Point(100, 300));
        Assert.Equal(new[] { "모두에게", "나리", "다온", "방에 올려 두기" }.Order(), Fields().Keys.Order());
        Drag(RawDragEventType.DragOver, both, Fields()["나리"]);
        Shot("room-4-drop");
        Drag(RawDragEventType.Drop, both, Fields()["모두에게"]);
        await See(() => mine.Transfers.Count(t => t is { Outgoing: true, Files: 2 }) == 2);
        Assert.Empty(Fields());
        Assert.True(Get<StackPanel>("Inside").IsEffectivelyVisible);
        // To one.
        var one = await HoldAsync(Make("메모.txt", 20));
        Drag(RawDragEventType.DragOver, one, new Point(100, 300));
        Drag(RawDragEventType.Drop, one, Fields()["다온"]);
        await See(() => mine.Transfers.Any(t => t is { Name: "메모.txt", Peer.Name: "다온" }));
        Assert.DoesNotContain(mine.Transfers, t => t is { Name: "메모.txt", Peer.Name: "나리" });
        // Beside the fields, and what is no file, nothing happens.
        Drag(RawDragEventType.DragOver, one, new Point(100, 300));
        Drag(RawDragEventType.Drop, one, new Point(3, 3));
        var words = new DataTransfer();
        words.Add(DataTransferItem.CreateText("글"));
        Drag(RawDragEventType.DragOver, words, new Point(300, 300));
        Assert.Empty(Fields());
        Assert.Equal(3, mine.Transfers.Count(t => t.Outgoing));
        // Copied elsewhere and pasted here: the same places, to click. Escape puts it away, and text is nobody's business.
        await window.Clipboard!.SetTextAsync("글");
        await PasteAsync();
        Assert.Empty(Fields());
        var copied = await HoldAsync(Make("붙인 것.txt", 30), Path.GetDirectoryName(photos)!);
        await window.Clipboard!.SetFilesAsync(copied.TryGetFiles()!);
        await PasteAsync();
        Assert.Equal(4, Fields().Count);
        Shot("room-4-paste");
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Assert.Empty(Fields());
        Assert.True(Get<StackPanel>("Inside").IsEffectivelyVisible);
        await PasteAsync();
        var place = Fields()["나리"];
        window.MouseMove(place);
        window.MouseDown(place, MouseButton.Left);
        window.MouseUp(place, MouseButton.Left);
        await See(() => mine.Transfers.Any(t => t is { Name: "붙인 것.txt 외 1개", Peer.Name: "나리", Files: 2 }));
        Assert.Empty(Fields());
        Assert.Equal(4, mine.Transfers.Count(t => t.Outgoing));
        mine.Stop(mine.Transfers.First(t => t.Name == "붙인 것.txt 외 1개"));
        // Into the room, for the time that is set there.
        Get<ComboBox>("Time").SelectedIndex = 4;
        var paper = await HoldAsync(Make("회의록.docx", 84_000));
        Drag(RawDragEventType.DragOver, paper, new Point(300, 300));
        Drag(RawDragEventType.Drop, paper, Fields()["방에 올려 두기"]);
        await See(() => mine.Shelf.Length == 1);
        Assert.InRange(mine.Shelf[0].Until - DateTime.UtcNow, TimeSpan.FromHours(71), TimeSpan.FromHours(73));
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
        Assert.Equal((mine.Me, "집 서버"), (second.Rooms.Room!.Me, second.Rooms.Server!.Title));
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

    /// <summary>Where the places to drop something are, by name. None while nothing is dragged.</summary>
    Dictionary<string, Point> Fields() => window.GetVisualDescendants().OfType<DropSheet>().Single() is { IsVisible: true } sheet
        ? sheet.GetVisualDescendants().OfType<Panel>().Where(p => AutomationProperties.GetName(p) is { Length: > 0 }).ToDictionary(p => AutomationProperties.GetName(p)!, p => p.TranslatePoint(new Point(p.Bounds.Width / 2, p.Bounds.Height / 2), window)!.Value) : [];

    async Task<DataTransfer> HoldAsync(params string[] paths)
    {
        var held = new DataTransfer();
        foreach (var path in paths)
            held.Add(DataTransferItem.CreateFile(Directory.Exists(path) ? (IStorageItem)(await window.StorageProvider.TryGetFolderFromPathAsync(path))! : (await window.StorageProvider.TryGetFileFromPathAsync(path))!));
        return held;
    }

    async Task PasteAsync()
    {
        window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, "v");
        for (var i = 0; i < 5; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
    }

    void Drag(RawDragEventType what, IDataTransfer held, Point at)
    {
        window.DragDrop(at, what, held, DragDropEffects.Copy);
        Dispatcher.UIThread.RunJobs();
    }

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

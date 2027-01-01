using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Parcel.Core;

namespace Parcel.Desktop;

/// <summary>What a click on the icon in the tray opens: every drive with its switch. It goes when the user does something else.</summary>
public partial class TrayPanel : Window
{
    readonly Drives drives;
    readonly PixelPoint? pointer;
    readonly List<Action> rows = [];
    readonly DispatcherTimer look = new() { Interval = TimeSpan.FromSeconds(2) };
    string drawn = "-";
    bool closing;

    public event Action? OpenWindow;

    /// <param name="pointer">Where the icon was clicked.</param>
    public TrayPanel(Drives drives, PixelPoint? pointer)
    {
        (this.drives, this.pointer) = (drives, pointer);
        InitializeComponent();
        OpenParcel.Click += (_, _) => { OpenWindow?.Invoke(); Leave(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Leave(); };
        Deactivated += (_, _) => Leave();
        SizeChanged += (_, _) => Place();
        Closing += (_, _) => closing = true;
        Closed += (_, _) => look.Stop();
        Opened += async (_, _) => { Place(); await drives.RefreshAsync(); };
        look.Tick += async (_, _) => await drives.RefreshAsync();
        look.Start();
        Refresh();
    }

    /// <summary>For the designer.</summary>
    public TrayPanel() : this(new Drives(new Rclone("rclone"), new Places()), null) { }

    void Leave() { if (!closing) Close(); }

    public void Refresh()
    {
        var all = drives.Settings.Drives.ToList();
        // Built again only when the list itself changed, so that focus and pointer stay where they are.
        var now = string.Join('|', all.Select(d => $"{d.Server.Title},{d.Drive.Id}{d.Drive.Letter}{d.Drive.Name}{d.Drive.Folder}"));
        if (now != drawn)
        {
            drawn = now;
            rows.Clear();
            List.Children.Clear();
            foreach (var (server, drive) in all) List.Children.Add(Row(server, drive, all.Any(d => d.Server != server)));
            Empty.IsVisible = all.Count == 0;
            Scroll.IsVisible = Limit.IsVisible = all.Count > 0;
        }
        foreach (var show in rows) show();
    }

    Grid Row(Server server, Drive drive, bool several)
    {
        var letter = new TextBlock { Text = drive.Letter + ":", FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var detail = new TextBlock { Classes = { "small", "wrap" }, FontSize = 12 };
        var text = new StackPanel
        {
            Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = DriveMount.TitleOf(server, drive), FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis }, detail },
        };
        var on = new ToggleSwitch { VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(on, $"{drive.Letter}: 켜기");
        var showing = false;
        on.IsCheckedChanged += async (_, _) => { if (!showing) await drives.SwitchAsync(drive, on.IsChecked == true, fromTray: true); };
        rows.Add(() =>
        {
            var status = drives[drive].Status;
            var (say, look, more) = HomePage.Tell(status);
            detail.Text = more ?? (several ? $"{server.Title} · {say}" : say);
            foreach (var name in new[] { "bad", "warn" }) detail.Classes.Set(name, name == look);
            letter.Foreground = (IBrush)Application.Current!.FindResource(status.State is DriveState.Active or DriveState.Resting ? "Primary" : "Muted")!;
            showing = true;
            on.IsChecked = drive.On;
            showing = false;
        });
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 12, Margin = new Thickness(16, 8) };
        Control[] parts = [new Border { Classes = { "letter" }, Child = letter, VerticalAlignment = VerticalAlignment.Center }, text, on];
        for (var i = 0; i < parts.Length; i++) { Grid.SetColumn(parts[i], i); row.Children.Add(parts[i]); }
        return row;
    }

    /// <summary>Over the icon, and always wholly on the screen, at whichever edge the taskbar is.</summary>
    void Place()
    {
        if ((pointer is { } p ? Screens.ScreenFromPoint(p) : null) is not { } screen && (screen = Screens.Primary) is null) return;
        Position = Spot(screen.WorkingArea, pointer ?? screen.Bounds.BottomRight, PixelSize.FromSize(Bounds.Size, screen.Scaling), (int)(8 * screen.Scaling));
    }

    internal static PixelPoint Spot(PixelRect area, PixelPoint pointer, PixelSize size, int gap) => new(
        Math.Max(area.X + gap, Math.Min(pointer.X - size.Width / 2, area.Right - size.Width - gap)),
        pointer.Y < area.Center.Y ? area.Y + gap : Math.Max(area.Y + gap, area.Bottom - size.Height - gap));

    [StructLayout(LayoutKind.Sequential)]
    struct Spotted { public int X, Y; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Spotted at);

    internal static PixelPoint? Pointer() => OperatingSystem.IsWindows() && GetCursorPos(out var at) ? new PixelPoint(at.X, at.Y) : null;
}

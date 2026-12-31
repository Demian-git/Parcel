using Avalonia.Controls;
using Parcel.Core;

namespace Parcel.Desktop;

public partial class SettingsPage : Page
{
    static readonly int[] Sizes = [1, 2, 5, 10, 20, 50, 100];
    static readonly (int Seconds, string Text)[] Times = [(10, "10초"), (60, "1분"), (300, "5분"), (3600, "1시간"), (86400, "하루")];

    readonly MainWindow window;

    public SettingsPage(MainWindow window)
    {
        this.window = window;
        Title = "설정";
        InitializeComponent();
        var settings = window.Drives.Settings;
        StartupPart.IsVisible = OperatingSystem.IsWindows();
        if (OperatingSystem.IsWindows())
        {
            WithWindows.IsChecked = Startup.IsOn;
            WithWindows.IsCheckedChanged += (_, _) => { if (OperatingSystem.IsWindows()) Startup.Set(WithWindows.IsChecked == true); };
        }
        Cache.ItemsSource = Sizes.Select(s => $"드라이브마다 {s}GB까지").ToList();
        Cache.SelectedIndex = Math.Max(0, Array.IndexOf(Sizes, settings.CacheGigabytes));
        Cache.SelectionChanged += async (_, _) => { settings.CacheGigabytes = Sizes[Cache.SelectedIndex]; await window.Drives.RestartAsync(); };
        Listing.ItemsSource = Times.Select(t => t.Text).ToList();
        Listing.SelectedIndex = Math.Max(0, Array.FindIndex(Times, t => t.Seconds == settings.ListSeconds));
        Listing.SelectionChanged += async (_, _) => { settings.ListSeconds = Times[Listing.SelectedIndex].Seconds; await window.Drives.RestartAsync(); };
        VersionText.Text = $"Parcel {Updater.Current}";
        CheckUpdate.Click += async (_, _) =>
        {
            CheckUpdate.IsEnabled = false;
            UpdateNote.Text = await window.LookForUpdateAsync();
            CheckUpdate.IsEnabled = true;
            if (window.Update is not null) window.GoHome();
        };
        QuitApp.Click += (_, _) => window.Leave();
    }

    public SettingsPage() : this(null!) { }

    public override void Refresh()
    {
        var used = window.Drives.All.Sum(m => m.Status.CacheBytes);
        CacheNote.Text = $"켜진 드라이브가 지금 {used / 1e9:0.0}GB를 쓰고 있습니다.";
    }
}

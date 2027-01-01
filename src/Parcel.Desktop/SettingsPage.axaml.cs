using Avalonia.Controls;
using Parcel.Core;

namespace Parcel.Desktop;

public partial class SettingsPage : Page
{
    static readonly (string Text, int Seconds)[] Times = [("20초", 20), ("1분", 60), ("5분", 300), ("10분", 600), ("30분", 1800), ("1시간", 3600), ("3시간", 10800), ("끊지 않음", 0)];

    readonly MainWindow window;

    public SettingsPage(MainWindow window)
    {
        this.window = window;
        Title = "설정";
        InitializeComponent();
        StartupPart.IsVisible = OperatingSystem.IsWindows();
        if (OperatingSystem.IsWindows())
        {
            WithWindows.IsChecked = Startup.IsOn;
            WithWindows.IsCheckedChanged += (_, _) => { if (OperatingSystem.IsWindows()) Startup.Set(WithWindows.IsChecked == true); };
        }
        Idle.ItemsSource = Times.Select(t => t.Text).ToList();
        Idle.SelectedIndex = Array.FindIndex(Times, t => t.Seconds == window.Drives.Settings.IdleSeconds);
        Idle.SelectionChanged += async (_, _) => { if (Idle.SelectedIndex >= 0) await window.Drives.IdleAsync(Times[Idle.SelectedIndex].Seconds); };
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
}

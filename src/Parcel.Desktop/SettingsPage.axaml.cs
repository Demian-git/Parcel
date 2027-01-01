using Avalonia.Controls;
using Parcel.Core;

namespace Parcel.Desktop;

public partial class SettingsPage : Page
{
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

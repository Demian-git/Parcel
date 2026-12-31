using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Parcel.Core;

namespace Parcel.Desktop;

/// <summary>A page inside the window. The first one is the list of drives.</summary>
public abstract class Page : UserControl
{
    public string Title { get; protected init; } = "";
    public virtual void Refresh() { }
}

public partial class MainWindow : Window
{
    readonly HomePage home;
    readonly DispatcherTimer look = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly Updater updater = new("Parcel.exe");
    DispatcherTimer? daily;

    public Drives Drives { get; }
    public Places Places { get; }
    internal Update? Update { get; private set; }
    public event Action? Quit;

    public MainWindow(Drives drives, Places places)
    {
        (Drives, Places) = (drives, places);
        InitializeComponent();
        home = new HomePage(this);
        Back.Click += (_, _) => GoHome();
        OpenSettings.Click += (_, _) => Go(new SettingsPage(this));
        KeyDown += (_, e) => { if (e.Key == Key.Escape && Page.Content != home) { GoHome(); e.Handled = true; } };
        // Only a window that is seen asks how the drives are, and never the servers.
        look.Tick += async (_, _) => { if (IsVisible && WindowState != WindowState.Minimized) await Drives.RefreshAsync(); };
        look.Start();
        GoHome();
    }

    /// <summary>For the designer.</summary>
    public MainWindow() : this(new Drives(new Rclone("rclone"), new Places()), new Places()) { }

    public void GoHome() => Go(home);

    /// <summary>What a first start needs before there can be drives.</summary>
    public Task PrepareAsync() => home.PrepareAsync();

    public void Go(Page page)
    {
        Page.Content = page;
        Back.IsVisible = page != home;
        Brand.IsVisible = OpenSettings.IsVisible = page == home;
        TopTitle.Text = page.Title;
        Scroll.Offset = default;
        page.Refresh();
    }

    public void Refresh() => (Page.Content as Page)?.Refresh();

    public void Leave() => Quit?.Invoke();

    public void WatchForUpdates()
    {
        if (!OperatingSystem.IsWindows()) return;
        daily = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
        daily.Tick += async (_, _) => await LookForUpdateAsync();
        daily.Start();
        DispatcherTimer.RunOnce(async () => await LookForUpdateAsync(), TimeSpan.FromSeconds(20));
    }

    /// <summary>What to tell somebody who asked.</summary>
    internal async Task<string> LookForUpdateAsync()
    {
        try { Update = await updater.CheckAsync(); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidDataException or IOException or FormatException or ArgumentException or OverflowException)
        { return e is InvalidDataException ? e.Message : "업데이트를 확인하지 못했습니다."; }
        Refresh();
        return Update is null ? "최신 버전입니다." : $"새 버전 {Update.Version}이 있습니다.";
    }

    internal async Task<string?> UpdateAsync(Action<int> percent)
    {
        if (Update is not { } update) return null;
        try
        {
            await SelfUpdate.InstallAsync(updater, update, p => Dispatcher.UIThread.Post(() => percent(p)));
            Leave();
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or PlatformNotSupportedException or InvalidDataException or System.ComponentModel.Win32Exception)
        { return "업데이트하지 못했습니다. " + e.Message; }
    }
}

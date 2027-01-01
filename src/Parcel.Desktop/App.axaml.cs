using System.Net.NetworkInformation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Parcel.Core;

namespace Parcel.Desktop;

public partial class App : Application
{
    /// <summary>Start without showing the window, as with Windows.</summary>
    internal const string TrayArgument = "--tray";
    internal static EventWaitHandle? ShowSignal;

    Drives drives = null!;
    MainWindow window = null!;
    TrayPanel? panel;
    long panelGone;
    bool refreshing, quitting;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var places = new Places();
            var job = OperatingSystem.IsWindows() ? new Job() : null;
            using (var packed = typeof(App).Assembly.GetManifestResourceStream("rclone.zip")!)
                drives = new Drives(Rclone.Unpack(packed, places.Tools), places, process => { if (OperatingSystem.IsWindows()) job!.Add(process); });
            window = new MainWindow(drives, places);
            drives.Changed += RefreshSoon;
            drives.StartAll();
            window.Rooms.Changed += RefreshSoon;
            window.Rooms.Offered += _ => Dispatcher.UIThread.Post(Call);
            _ = window.Rooms.ReturnAsync();
            // Back on a network, or on another one: servers that were away may answer now.
            NetworkChange.NetworkAddressChanged += (_, _) => { drives.TryNow(); window.Rooms.Room?.TryNow(); };

            window.Quit += () => { quitting = true; desktop.Shutdown(); };
            // Closing the window leaves the drives running, with an icon in the tray.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            window.Closing += (_, e) =>
            {
                if (quitting || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) return;
                e.Cancel = true;
                window.Hide();
            };
            // Windows gives a few seconds when it shuts down. What is not uploaded by then goes on next time.
            desktop.Exit += (_, _) => Task.Run(() => Task.WhenAll(drives.StopAllAsync(), window.Rooms.DisposeAsync().AsTask())).Wait(TimeSpan.FromSeconds(quitting ? 12 : 4));
            AddTray();
            window.WatchForUpdates();
            // Started with Windows, nobody is there to answer the administrator's question: then the window's button waits.
            if (desktop.Args?.Contains(TrayArgument) != true)
            {
                window.Show();
                _ = window.PrepareAsync();
            }
            if (ShowSignal is { } signal)
                new Thread(() => { while (signal.WaitOne()) Dispatcher.UIThread.Post(Bring); }) { IsBackground = true }.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }

    void AddTray()
    {
        // Quitting takes all drives away, so it is not here, where a click goes wrong easily, but in the window's settings.
        var open = new NativeMenuItem("Parcel 열기");
        open.Click += (_, _) => Bring();
        var tray = new TrayIcon
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Parcel/Assets/icon.ico"))),
            ToolTipText = "Parcel",
            Menu = [open],
        };
        tray.Clicked += (_, _) => ShowPanel();
        TrayIcon.SetIcons(this, [tray]);
    }

    void ShowPanel()
    {
        // Pressing the icon while the panel is open has closed it already, as it does with everything outside.
        if (panel is not null || Environment.TickCount64 - panelGone < 300) return;
        panel = new TrayPanel(drives, TrayPanel.Pointer());
        panel.OpenWindow += Bring;
        panel.Closed += (_, _) => (panel, panelGone) = (null, Environment.TickCount64);
        panel.Show();
        panel.Activate();
    }

    void Bring()
    {
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>Somebody wants to send something. The window appears, but what the user is typing elsewhere goes on.</summary>
    void Call()
    {
        if (window.IsActive) return;
        window.GoRoom();
        if (!window.IsVisible) { window.ShowActivated = false; window.Show(); window.ShowActivated = true; }
        if (OperatingSystem.IsWindows() && window.TryGetPlatformHandle() is { } handle) Flash.Call(handle.Handle);
    }

    /// <summary>Changes come from many threads: draw once for all of them.</summary>
    void RefreshSoon()
    {
        if (Interlocked.Exchange(ref refreshing, true)) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref refreshing, false);
            window.Refresh();
            panel?.Refresh();
        });
    }
}

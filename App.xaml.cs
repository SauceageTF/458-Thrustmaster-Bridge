using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using Application = System.Windows.Application;

namespace WheelBridge;

public partial class App : Application
{
    // Fixed GUID so the mutex name is stable across rebuilds/versions.
    private const string SingleInstanceMutexName = "WheelBridge-458Spider-9F3B2C7E-SingleInstance";

    private WheelBridgeService? _service;
    private NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private Mutex? _singleInstanceMutex;
    private ForegroundWatcher? _foregroundWatcher;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Run by the uninstaller (or by hand) to give the wheel back to Windows' Xbox
        // driver. A one-shot job, so it skips the single-instance check and the UI.
        if (e.Args.Contains(WheelDriver.RemoveDriverSwitch, StringComparer.OrdinalIgnoreCase))
        {
            Shutdown(WheelDriver.RemoveDriverPackages());
            return;
        }

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            // We don't own the mutex in this case (someone else does) -- just close our
            // handle to it, don't ReleaseMutex (that would throw: we never acquired it).
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;

            System.Windows.MessageBox.Show(
                "458 Spider Bridge is already running -- check the system tray.",
                "Already running", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _service = new WheelBridgeService();
        var settings = WheelSettings.Load();
        _service.Settings = settings;
        WindowsStartup.SetEnabled(settings.LaunchAtWindowsStartup);

        var exePath = Environment.ProcessPath;
        var appIcon = !string.IsNullOrEmpty(exePath) ? Icon.ExtractAssociatedIcon(exePath) : SystemIcons.Application;

        _trayIcon = new NotifyIcon
        {
            Icon = appIcon,
            Visible = true,
            Text = "458 Spider Bridge",
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
        // The only notification is "update available"; its banner (with Update now) is in the window.
        _trayIcon.BalloonTipClicked += (_, _) => ShowMainWindow();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Show status", null, (_, _) => ShowMainWindow());
        var profilesMenu = new ToolStripMenuItem("Profile");
        menu.Items.Add(profilesMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());
        // Rebuilt on every open, so it reflects profiles added/renamed since.
        menu.Opening += (_, _) => FillProfilesMenu(profilesMenu, settings);
        _trayIcon.ContextMenuStrip = menu;

        _mainWindow = new MainWindow(_service);
        _mainWindow.UpdateInstallerStarted += ExitApplication; // setup replaces our files, then restarts us
        _mainWindow.Closing += (_, args) =>
        {
            // Closing the window just hides it -- the bridge keeps running in
            // the tray so the virtual controller stays connected while gaming.
            args.Cancel = true;
            _mainWindow.Hide();
        };
        if (!settings.StartMinimized)
            _mainWindow.Show();

        _service.Start();

        _foregroundWatcher = new ForegroundWatcher();
        _foregroundWatcher.ForegroundChanged += exe => AutoSwitchProfile(settings, exe);
        _mainWindow.ProfileSwitched += () => UpdateTrayText(settings);
        _service.AppActionTriggered += action => Dispatcher.BeginInvoke(() => OnWheelShortcut(action, settings));
        AutoSwitchProfile(settings, ForegroundWatcher.CurrentExe()); // a linked game may already be running
        UpdateTrayText(settings);

        if (settings.CheckForUpdatesAtStartup)
            _ = CheckForUpdatesAsync();
    }

    /// <summary>
    /// One background check against GitHub releases. Silent unless there's an
    /// update: a banner in the window, plus a tray notification if the window is
    /// hidden (started minimized), since that's the only place the user would see it.
    /// </summary>
    private async Task CheckForUpdatesAsync()
    {
        var result = await UpdateChecker.CheckAsync();
        if (!result.UpdateAvailable || _mainWindow is null || _trayIcon is null)
            return;

        _mainWindow.ShowUpdateAvailable(result);
        if (!_mainWindow.IsVisible)
        {
            _trayIcon.ShowBalloonTip(10000, "Update available",
                $"458 Spider Bridge v{result.LatestVersion?.ToString(3)} is out (you have {UpdateChecker.CurrentVersionText}). Click to update.",
                ToolTipIcon.Info);
        }
    }

    /// <summary>Switches to the profile linked to the game that just came to the front, if there is one.</summary>
    private void AutoSwitchProfile(WheelSettings settings, string? exe)
    {
        if (!settings.AutoSwitchProfiles || _mainWindow is null)
            return;
        if (settings.ProfileForGame(exe) is { } profile && profile != settings.Active)
            _mainWindow.SwitchProfile(profile, reason: exe);
    }

    /// <summary>
    /// A wheel button mapped to an app action was pressed (see ButtonMapping.AppActions).
    /// Mid-race the window is usually hidden, so a short buzz from the rumble output
    /// confirms it; the STATUS tab notes it too.
    /// </summary>
    private void OnWheelShortcut(PadButton action, WheelSettings settings)
    {
        if (_mainWindow is null || _service is null)
            return;

        var haptics = _service.Haptics;
        var confirm = true;
        string note;
        switch (action)
        {
            case PadButton.NextProfile:
            case PadButton.PreviousProfile:
                var profiles = settings.Profiles;
                if (profiles.Count < 2)
                {
                    note = "Only one profile, so there's nothing to switch to.";
                    confirm = false;
                    break;
                }
                var step = action == PadButton.NextProfile ? 1 : -1;
                var index = (profiles.IndexOf(settings.Active) + step + profiles.Count) % profiles.Count;
                _mainWindow.SwitchProfile(profiles[index]);
                note = $"Switched to \"{profiles[index].Name}\" from the wheel.";
                break;
            case PadButton.RecenterSteering:
                // The bridge already moved the center; keep it.
                settings.Save();
                note = "Steering recentered from the wheel.";
                break;
            case PadButton.ToggleRumble:
                haptics.Muted = !haptics.Muted;
                confirm = !haptics.Muted; // a buzz to say "rumble off" would be odd
                note = haptics.Muted ? "Rumble off (from the wheel)." : "Rumble on (from the wheel).";
                break;
            default:
                return;
        }

        if (confirm)
            haptics.Pulse(TimeSpan.FromMilliseconds(150));
        _mainWindow.ShowNote($"{note} {DateTime.Now:t}");
    }

    /// <summary>The tray tooltip names the active profile, so an automatic switch can be checked at a glance.</summary>
    private void UpdateTrayText(WheelSettings settings)
    {
        if (_trayIcon is null)
            return;
        var text = $"458 Spider Bridge - {settings.Active.Name}";
        _trayIcon.Text = text.Length > 63 ? text[..63] : text; // NotifyIcon rejects long tooltips
    }

    /// <summary>One checkable entry per profile, so switching between games doesn't need the window.</summary>
    private void FillProfilesMenu(ToolStripMenuItem profilesMenu, WheelSettings settings)
    {
        profilesMenu.DropDownItems.Clear();
        foreach (var profile in settings.Profiles)
        {
            var item = new ToolStripMenuItem(profile.Name) { Checked = profile == settings.Active };
            item.Click += (_, _) => _mainWindow?.SwitchProfile(profile);
            profilesMenu.DropDownItems.Add(item);
        }
    }

    private void ShowMainWindow()
    {
        _mainWindow!.Show();
        _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void ExitApplication()
    {
        _mainWindow?.FlushPendingSave(); // a slider change from the last moment
        _trayIcon!.Visible = false;
        _service?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _foregroundWatcher?.Dispose();
        _trayIcon?.Dispose();
        _service?.Dispose();
        if (_singleInstanceMutex is not null)
        {
            _singleInstanceMutex.ReleaseMutex();
            _singleInstanceMutex.Dispose();
        }
        base.OnExit(e);
    }
}

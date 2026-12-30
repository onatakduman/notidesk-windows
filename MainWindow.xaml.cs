using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using NtfyDesktop.Models;
using NtfyDesktop.Services;
using NtfyDesktop.ViewModels;
using NtfyDesktop.Views;
using Windows.Graphics;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace NtfyDesktop;

/// <summary>
/// The application window. Mirrors the ntfy web app: a sidebar listing
/// "All notifications" plus each subscribed topic, and a content pane showing
/// the selected topic's notifications. A "Subscribe to topic" button sits at the
/// top of the pane and Settings at the bottom; a system-tray icon keeps the app
/// streaming in the background when the window is closed.
/// </summary>
public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    // --- Minimum window size (WinUI 3 has no built-in min size; hook WM_GETMINMAXINFO) ---
    private const uint WM_GETMINMAXINFO = 0x0024;

    // Windows asks the app to close: update being installed, sign-out, shutdown.
    private const uint WM_QUERYENDSESSION = 0x0011;
    private const uint WM_ENDSESSION = 0x0016;
    private const int MinLogicalWidth = 720;
    private const int MinLogicalHeight = 480;

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, IntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    // Held as a field so the delegate isn't garbage-collected while subclassed.
    private SubclassProc? _subclassProc;

    private bool _forceClose;

    private bool _active;

    public MainViewModel ViewModel => App.Main;

    /// <summary>Command backing the tray icon's left-click (show the window).</summary>
    public ICommand ShowCommand { get; }

    public MainWindow()
    {
        InitializeComponent();

        ShowCommand = new RelayCommand(ShowAndActivate);
        SetUpTrayIcon();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        try
        {
            // Absolute path: a packaged app's working directory is System32, so the
            // old relative "Assets/AppIcon.ico" didn't resolve when started from Start.
            AppWindow.SetIcon(AppIcon.FilePath);
        }
        catch (Exception ex)
        {
            Log.Error("Setting the window icon failed", ex);
        }

        ApplyTheme(App.Settings.Theme);

        var hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        PlaceWindow(GetDpiForWindow(hwnd) / 96.0);

        // Enforce a minimum window size.
        _subclassProc = WindowSubclass;
        SetWindowSubclass(hwnd, _subclassProc, 1, IntPtr.Zero);

        AppWindow.Closing += AppWindow_Closing;

        // Messages for the selected topic count as unread while the window is hidden or
        // behind another one; coming back to it marks them read.
        AppWindow.Changed += (sender, args) =>
        {
            if (args.DidVisibilityChange)
            {
                _active &= sender.IsVisible;
                ViewModel.SetWindowState(sender.IsVisible, _active);
            }
            if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
            {
                RememberPlacement();
            }
        };
        Activated += (_, args) =>
        {
            _active = args.WindowActivationState != WindowActivationState.Deactivated;
            if (_active && _maximizeWhenShown)
            {
                _maximizeWhenShown = false;
                (AppWindow.Presenter as OverlappedPresenter)?.Maximize();
            }
            ViewModel.SetWindowState(AppWindow.IsVisible, _active);
        };
        ViewModel.SetWindowState(AppWindow.IsVisible, false);
        AddShortcuts();

        // Clicking the topic that is already selected doesn't change the selection,
        // so it never left the Settings pane. Listen for taps (handled ones too, since
        // the list item handles them) and leave Settings explicitly.
        TopicList.AddHandler(UIElement.TappedEvent, new Microsoft.UI.Xaml.Input.TappedEventHandler(TopicList_Tapped), handledEventsToo: true);

        // Reflect the selected topic in the window/title-bar title.
        ViewModel.WindowTitleChanged += t =>
        {
            Title = t;
            AppTitleBar.Title = t;
        };
        // The sidebar ListView's SelectedItem is bound TwoWay to ViewModel.SelectedEntry,
        // so programmatic selection changes flow automatically — no manual sync needed.
    }

    // --- Window position ---

    /// <summary>Maximizing shows a window, which a start in the tray must not do: wait until it is shown.</summary>
    private bool _maximizeWhenShown;

    /// <summary>
    /// Puts the window where it was last, or at its default size. Always inside the screen's
    /// work area: the default didn't fit small or strongly scaled screens, and the screen of
    /// the last run may be gone.
    /// </summary>
    private void PlaceWindow(double scale)
    {
        try
        {
            var saved = App.Settings.Window is { Width: > 0, Height: > 0 } w ? w : null;
            var bounds = saved is not null
                ? new RectInt32(saved.X, saved.Y, saved.Width, saved.Height)
                : new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, (int)(1180 * scale), (int)(800 * scale));
            var work = DisplayArea.GetFromRect(bounds, DisplayAreaFallback.Nearest).WorkArea;
            var width = Math.Min(bounds.Width, work.Width);
            var height = Math.Min(bounds.Height, work.Height);
            AppWindow.MoveAndResize(new RectInt32(
                Math.Clamp(bounds.X, work.X, work.X + work.Width - width),
                Math.Clamp(bounds.Y, work.Y, work.Y + work.Height - height),
                width,
                height));
            _maximizeWhenShown = saved?.Maximized == true;
        }
        catch (Exception ex)
        {
            Log.Error("Placing the window failed", ex);
        }
    }

    /// <summary>Keeps the settings' copy current; it is written when the window closes or the app exits.</summary>
    private void RememberPlacement()
    {
        if (_maximizeWhenShown || !AppWindow.IsVisible || AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }
        if (presenter.State == OverlappedPresenterState.Maximized)
        {
            if (App.Settings.Window is { Maximized: false } normal)
            {
                App.Settings.Window = normal with { Maximized = true };
            }
        }
        else if (presenter.State == OverlappedPresenterState.Restored)
        {
            var (position, size) = (AppWindow.Position, AppWindow.Size);
            App.Settings.Window = new WindowPlacement(position.X, position.Y, size.Width, size.Height, Maximized: false);
        }
    }

    /// <summary>Applies the persisted theme to the window's root element.</summary>
    public void ApplyTheme(string theme)
    {
        RootGrid.RequestedTheme = theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }

    /// <summary>
    /// Clamps the window's minimum track size (DPI-aware) and lets Windows close the app.
    /// </summary>
    private IntPtr WindowSubclass(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, IntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == WM_GETMINMAXINFO)
        {
            var dpi = GetDpiForWindow(hWnd) / 96.0;
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            mmi.ptMinTrackSize.X = (int)(MinLogicalWidth * dpi);
            mmi.ptMinTrackSize.Y = (int)(MinLogicalHeight * dpi);
            Marshal.StructureToPtr(mmi, lParam, false);
            return IntPtr.Zero;
        }
        if (uMsg == WM_QUERYENDSESSION)
        {
            return 1; // fine to close; WM_ENDSESSION says whether it really happens
        }
        if (uMsg == WM_ENDSESSION)
        {
            if (wParam != IntPtr.Zero)
            {
                _forceClose = true; // Windows may also send WM_CLOSE, which must not hide to the tray
                App.OnSessionEnding();
            }
            return IntPtr.Zero;
        }
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    // --- Commands (sidebar buttons and keyboard shortcuts) ---

    private void AddShortcuts()
    {
        void Add(Windows.System.VirtualKey key, Windows.System.VirtualKeyModifiers modifiers, Action action)
        {
            var shortcut = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = key, Modifiers = modifiers };
            shortcut.Invoked += (_, args) =>
            {
                args.Handled = true;
                action();
            };
            RootGrid.KeyboardAccelerators.Add(shortcut);
        }

        const Windows.System.VirtualKey comma = (Windows.System.VirtualKey)188; // VK_OEM_COMMA
        const Windows.System.VirtualKeyModifiers ctrl = Windows.System.VirtualKeyModifiers.Control;
        // Without this a "Ctrl+N" tooltip pops up over the whole window.
        RootGrid.KeyboardAcceleratorPlacementMode = Microsoft.UI.Xaml.Input.KeyboardAcceleratorPlacementMode.Hidden;
        Add(Windows.System.VirtualKey.N, ctrl, Subscribe);
        Add(Windows.System.VirtualKey.N, ctrl | Windows.System.VirtualKeyModifiers.Shift, Publish);
        Add(comma, ctrl, () => ViewModel.ShowSettings = true);
        Add(Windows.System.VirtualKey.F, ctrl, () =>
        {
            ViewModel.ShowSettings = false;
            Feed.FocusSearch();
        });
    }

    private static void Subscribe() => _ = Dialogs.ShowAsync(new SubscribeDialog());

    private void Publish() => Publish(null);

    /// <summary>Opens the publish dialog, with a file already attached if one was dropped or chosen.</summary>
    private void Publish(string? filePath)
    {
        var sub = ViewModel.SelectedSubscription;
        _ = Dialogs.ShowAsync(new SendDialog(sub?.ServerUrl ?? App.Settings.DefaultServerUrl, sub?.Topic, filePath));
    }

    private void Subscribe_Click(object sender, RoutedEventArgs e) => Subscribe();

    private void Publish_Click(object sender, RoutedEventArgs e) => Publish();

    private void ConnectAgent_Click(object sender, RoutedEventArgs e) =>
        _ = Dialogs.ShowAsync(new AgentDialog());

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ShowSettings = true;
    }

    private void TopicList_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (!ViewModel.ShowSettings)
        {
            return;
        }

        for (var element = e.OriginalSource as DependencyObject;
             element is not null && element != TopicList;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase)
            {
                return; // the row's "More" menu button
            }
            if (element is ListViewItem { Content: NavEntry { IsHeader: false } })
            {
                ViewModel.ShowSettings = false;
                return;
            }
        }
    }

    // --- Per-topic menu ("…" and right-click in the sidebar, "…" above the feed) ---

    private void TopicMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NavEntry { Subscription: { } sub } } button)
        {
            TopicMenu.ShowAt(sub, button);
        }
    }

    private void TopicList_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        for (var element = args.OriginalSource as DependencyObject;
             element is not null && element != TopicList;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is ListViewItem { Content: NavEntry { Subscription: { } sub } } row)
            {
                // No position when it came from the keyboard's menu key.
                TopicMenu.ShowAt(sub, row, args.TryGetPosition(row, out var point) ? point : null);
                args.Handled = true;
                return;
            }
        }
    }

    private void Feed_TopicMenuRequested(object? sender, FrameworkElement button)
    {
        if (ViewModel.SelectedSubscription is { } sub)
        {
            TopicMenu.ShowAt(sub, button);
        }
    }

    private void Feed_PublishRequested(object? sender, EventArgs e) => Publish();

    private void Feed_PublishFileRequested(object? sender, string filePath) => Publish(filePath);

    /// <summary>
    /// Enter on the topic that is already selected leaves Settings, like a click does.
    /// </summary>
    private void TopicList_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && ViewModel.ShowSettings &&
            e.OriginalSource is ListViewItem { Content: NavEntry { IsHeader: false } })
        {
            ViewModel.ShowSettings = false;
        }
    }

    // --- Tray / window visibility ---

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_forceClose)
        {
            return;
        }

        args.Cancel = true;

        if (App.Settings.MinimizeToTrayOnClose)
        {
            // Hide to tray instead of exiting; background streaming keeps running.
            AppWindow.Hide();
            _ = App.Persistence.SaveSettingsAsync(App.Settings); // the window's position
            return;
        }

        // Tray mode off: closing the window quits the app. Just letting the window
        // close left the process running (the tray menu's hidden helper window keeps
        // it alive) with a tray icon whose "Open" no longer worked.
        App.ExitApplication();
    }

    /// <summary>Shows the window and brings it to the foreground.</summary>
    public void ShowAndActivate()
    {
        AppWindow.Show();
        // Only out of the taskbar: this also turned a maximized window back to normal.
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        Activate();

        var hwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        SetForegroundWindow(hwnd);
    }

    /// <summary>
    /// Sets the tray icon's image and click command in code and creates it right
    /// away. The XAML <c>IconSource</c> left the icon blank (see <see cref="AppIcon"/>),
    /// and the default creation on <c>Loaded</c> never happens when the app starts
    /// hidden in the tray, because the window content isn't loaded until first shown.
    /// </summary>
    private void SetUpTrayIcon()
    {
        TrayIcon.LeftClickCommand = ShowCommand;

        _trayIcon = AppIcon.LoadTrayIcon();
        if (_trayIcon is not null)
        {
            TrayIcon.Icon = (System.Drawing.Icon)_trayIcon.Clone(); // see SetTrayUnread
        }
        ViewModel.UnreadTotalChanged += total =>
        {
            SetTrayUnread(total > 0);
            SetTaskbarBadge(total);
        };

        // The badge of the last run stays on the taskbar button until it is cleared.
        SetTaskbarBadge(0);

        // The menu is a plain Windows menu, built when it opens. The library's XAML menu
        // keeps a second hidden window alive and can crash the app at sign-in while
        // Explorer isn't ready yet.
        TrayIcon.ContextFlyout = new MenuFlyout();
        BuildTrayMenu();
        TrayIcon.RightClickCommand = new RelayCommand(BuildTrayMenu); // runs before the menu opens

        try
        {
            TrayIcon.ForceCreate(enablesEfficiencyMode: false);
        }
        catch (Exception ex)
        {
            // Not fatal: the control retries when the window content loads.
            Log.Error("Creating the tray icon failed", ex);
        }
    }

    /// <summary>The five newest messages, then the app's commands, like the Mac menu bar menu.</summary>
    private void BuildTrayMenu()
    {
        if (TrayIcon.ContextFlyout is not MenuFlyout menu)
        {
            return;
        }
        try
        {
            menu.Items.Clear();

            void Add(MenuFlyoutItem item, Action action)
            {
                // Post: the menu's own message loop must be done before anything runs.
                item.Command = new RelayCommand(() => App.DispatcherQueue.Post(action));
                menu.Items.Add(item);
            }

            var recent = App.Subscriptions.Messages.Take(5).ToList();
            foreach (var message in recent)
            {
                var body = PlainText.Body(message);
                var text = message.GetEmojiPrefix() + message.DisplayTitle +
                    (string.IsNullOrWhiteSpace(body) ? string.Empty : " — " + body);
                // "&" marks a shortcut letter in Windows menus.
                Add(new MenuFlyoutItem { Text = PlainText.OneLine(text, 60).Replace("&", "&&") },
                    () => App.OpenTopic(message.ServerUrl, message.Topic));
            }
            if (recent.Count == 0)
            {
                menu.Items.Add(new MenuFlyoutItem { Text = Loc.S("Tray_NoMessages"), IsEnabled = false });
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            Add(new MenuFlyoutItem { Text = Loc.S("MainWindow_Open/Text") }, ShowAndActivate);
            Add(new ToggleMenuFlyoutItem
            {
                Text = Loc.S("Tray_ShowNotifications"),
                IsChecked = App.Settings.NotificationsEnabled,
            }, () => SettingsPane.ViewModel.NotificationsEnabled = !App.Settings.NotificationsEnabled);
            Add(new MenuFlyoutItem { Text = Loc.S("MainWindow_Settings/Text") }, () =>
            {
                ViewModel.ShowSettings = true;
                ShowAndActivate();
            });
            menu.Items.Add(new MenuFlyoutSeparator());
            Add(new MenuFlyoutItem { Text = Loc.S("MainWindow_Exit/Text") }, App.ExitApplication);
        }
        catch (Exception ex)
        {
            Log.Error("Building the tray menu failed", ex);
        }
    }

    /// <summary>The number of unread messages on the taskbar button.</summary>
    private static void SetTaskbarBadge(int unread)
    {
        try
        {
            var badges = Microsoft.Windows.BadgeNotifications.BadgeNotificationManager.Current;
            if (unread > 0)
            {
                badges.SetBadgeAsCount((uint)unread);
            }
            else
            {
                badges.ClearBadge();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Updating the taskbar badge failed", ex);
        }
    }

    private System.Drawing.Icon? _trayIcon;
    private System.Drawing.Icon? _trayIconUnread;
    private bool _trayShowsUnread;

    /// <summary>Puts a red dot on the tray icon while any topic has unread messages.</summary>
    private void SetTrayUnread(bool unread)
    {
        if (unread == _trayShowsUnread || _trayIcon is null)
        {
            return;
        }
        if (unread)
        {
            _trayIconUnread ??= AppIcon.WithUnreadDot(_trayIcon);
            if (_trayIconUnread is null)
            {
                return;
            }
        }
        try
        {
            // Always a copy: H.NotifyIcon disposes the icon it replaces, so the normal icon
            // couldn't come back after the first unread message.
            TrayIcon.Icon = (System.Drawing.Icon)(unread ? _trayIconUnread! : _trayIcon).Clone();
            _trayShowsUnread = unread;
        }
        catch (Exception ex)
        {
            Log.Error("Updating the tray icon failed", ex);
        }
    }

    /// <summary>Allows the next close to actually close the window (used by tray "Exit").</summary>
    public void ForceClose()
    {
        _forceClose = true;
        TrayIcon?.Dispose();
        Close();
    }
}

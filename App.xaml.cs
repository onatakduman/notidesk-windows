using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using NtfyDesktop.Models;
using NtfyDesktop.Services;
using NtfyDesktop.ViewModels;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace NtfyDesktop;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// The main application window. Use <c>App.Window</c> from any class that needs
    /// the window reference (for dialogs, pickers, interop, etc.).
    /// </summary>
    public static Window Window { get; private set; } = null!;

    /// <summary>
    /// The UI thread dispatcher. Use <c>App.DispatcherQueue</c> to marshal calls
    /// to the UI thread. Fully qualified to avoid CS0104 ambiguity with
    /// <see cref="Windows.System.DispatcherQueue"/>.
    /// </summary>
    public static Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; private set; } = null!;

    /// <summary>
    /// The native window handle (HWND). Use for file pickers,
    /// <c>DataTransferManager</c>, and any WinRT interop that requires
    /// <c>InitializeWithWindow</c>.
    /// </summary>
    public static nint WindowHandle =>
        WinRT.Interop.WindowNative.GetWindowHandle(Window);

    // --- Application services (simple singletons; the app is small enough that
    //     a full DI container would be overkill). ---

    public static PersistenceService Persistence { get; private set; } = null!;

    public static SubscriptionManager Subscriptions { get; private set; } = null!;

    public static NotificationService Notifications { get; private set; } = null!;

    public static AppSettings Settings { get; private set; } = null!;

    /// <summary>The optional Supporter add-on (Microsoft Store).</summary>
    public static SupporterService Supporter { get; } = new();

    /// <summary>The shared shell view model (sidebar topics + current message pane).</summary>
    public static MainViewModel Main { get; private set; } = null!;

    /// <summary>
    /// Initializes the singleton application object.
    /// </summary>
    public App()
    {
        InitializeComponent();

        // Last-resort guard: keep a stray exception on the UI thread (e.g. from an
        // async event handler or a transient network/IO failure) from tearing down
        // the whole app. Native faults (e.g. the GPU-less software rasterizer) can't
        // be caught here, but managed exceptions can.
        UnhandledException += (_, e) =>
        {
            Log.Error("Unhandled exception", e.Exception);
            e.Handled = true;
        };
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        try
        {
            Launch();
        }
        catch (Exception ex)
        {
            // UnhandledException would swallow this and leave a process with no window
            // and no tray icon, which every later launch is then handed to. End it, with
            // the exception in Windows' crash report.
            Log.Error("Startup failed", ex);
            Environment.FailFast("Notidesk could not start.", ex);
        }
    }

    private static void Launch()
    {
        DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        // How we were started: a normal launch, Windows sign-in (startup task) or a
        // click on one of our toasts while the app wasn't running.
        AppActivationArguments? activation = null;
        try
        {
            activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        }
        catch (Exception ex)
        {
            Log.Error("GetActivatedEventArgs failed", ex);
        }

        Persistence = new PersistenceService();
        Settings = Persistence.LoadSettings();

        Notifications = new NotificationService();
        Notifications.Register();

        Subscriptions = new SubscriptionManager(Persistence, DispatcherQueue);
        Subscriptions.MessageReceived += OnMessageReceived;
        Subscriptions.Initialize(Settings.MaxHistory);

        Main = new MainViewModel();

        Window = new MainWindow();

        var toastArgs = activation?.Kind == ExtendedActivationKind.AppNotification
            ? activation!.Data as AppNotificationActivatedEventArgs
            : null;

        if (activation?.Kind == ExtendedActivationKind.StartupTask ||
            Program.StartedInBackground ||
            (toastArgs is not null && !NotificationService.OpensWindow(toastArgs)))
        {
            // Started at sign-in ("Start with Windows"), by Windows after an update or a
            // crash, or by a toast that runs an action or opens a link: stay in the tray.
            // The tray icon exists already (MainWindow
            // creates it up front) and streaming runs; the window appears on a tray
            // click, a toast click or "Open".
        }
        else
        {
            Window.Activate();
        }

        // A toast click that launched the app isn't raised as NotificationInvoked;
        // handle it here so its click URL still opens.
        if (toastArgs is not null)
        {
            Notifications.HandleActivation(toastArgs);
        }

        Lifecycle.RegisterRestart();
    }

    /// <summary>
    /// Called (on a background thread) when another launch of the app was redirected
    /// to this instance, e.g. the user opened Notidesk from Start while it was
    /// running in the tray: show the existing window.
    /// </summary>
    public static void OnRedirectedActivation(AppActivationArguments args)
    {
        if (args.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch &&
            launch.Arguments?.Contains(Lifecycle.BackgroundArgument, StringComparison.Ordinal) == true)
        {
            return; // Windows restarting us, but we are running: nothing to show
        }

        if (args.Kind == ExtendedActivationKind.StartupTask)
        {
            return; // already running; nothing to show at sign-in
        }
        DispatcherQueue?.Post(ShowMainWindow);
    }

    private static void OnMessageReceived(NtfyMessage message)
    {
        // Messages published from this app are kept in history but not announced.
        if (message.IsOwn || !Settings.NotificationsEnabled)
        {
            return;
        }

        // Minimum-priority filter.
        if (message.Priority < Settings.MinNotificationPriority)
        {
            return;
        }

        // Per-topic mute: history is still recorded by the manager, but no toast.
        foreach (var sub in Subscriptions.Subscriptions)
        {
            if (sub.Topic == message.Topic &&
                ServerCredential.SameServer(sub.ServerUrl, message.ServerUrl) &&
                sub.IsMuted)
            {
                return;
            }
        }

        _ = Notifications.ShowAsync(message);
    }

    /// <summary>Brings the main window to the foreground (from a tray click or toast).</summary>
    public static void ShowMainWindow()
    {
        (Window as MainWindow)?.ShowAndActivate();
    }

    /// <summary>Shows the window on a topic (toast click, tray menu).</summary>
    public static void OpenTopic(string? serverUrl, string? topic)
    {
        Main.OpenTopic(serverUrl, topic);
        ShowMainWindow();
    }

    private static bool _exiting;

    /// <summary>Stops streaming and saves topics, history and settings. UI thread.</summary>
    private static async Task SaveStateAsync()
    {
        Subscriptions.StopAll();
        await Subscriptions.FlushMessagesAsync().ConfigureAwait(false);
        await Persistence.SaveSettingsAsync(Settings).ConfigureAwait(false);
    }

    /// <summary>
    /// Windows is closing the app: an update is being installed, the user signs out, or
    /// the PC shuts down (WM_ENDSESSION). The app used to ignore this, since closing the
    /// window only hides it, and Windows reported a hang (HANG_QUIESCE) and killed it.
    /// After an update Windows starts it again (see <see cref="Lifecycle"/>).
    /// </summary>
    public static void OnSessionEnding()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        Lifecycle.ExitWithin(TimeSpan.FromSeconds(4));
        try
        {
            // The process may be killed as soon as this message returns, so save now.
            SaveStateAsync().Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            Log.Error("Saving at session end failed", ex);
        }
        Log.Stop("Windows asked the app to close");
        DispatcherQueue.Post(Shutdown);
    }

    private static void Shutdown()
    {
        try
        {
            Microsoft.Windows.BadgeNotifications.BadgeNotificationManager.Current.ClearBadge();
        }
        catch (Exception ex)
        {
            Log.Error("Clearing the taskbar badge failed", ex);
        }
        try
        {
            Notifications.Unregister();
            // A launch from here on must start a new instance, not be handed to this one.
            AppInstance.GetCurrent().UnregisterKey();
        }
        catch (Exception ex)
        {
            Log.Error("Shutting down failed", ex);
        }
        (Window as MainWindow)?.ForceClose();
        Current.Exit();
    }

    /// <summary>
    /// Saves state and starts Notidesk again (used to apply a new UI language).
    /// </summary>
    public static async void RestartApplication()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        try
        {
            await SaveStateAsync();
            Log.Stop("restart");
            Notifications.Unregister();
            // Let the new process become the main instance right away.
            AppInstance.GetCurrent().UnregisterKey();
        }
        catch (Exception ex)
        {
            Log.Error("Preparing the restart failed", ex);
        }

        (Window as MainWindow)?.ForceClose();
        var reason = AppInstance.Restart(string.Empty);

        // Restart only returns if it failed. Streaming is already stopped, so exit;
        // the next launch uses the new language.
        Log.Info($"Restart failed: {reason}");
        Current.Exit();
    }

    /// <summary>Persists state and exits the process for real (tray "Exit").</summary>
    public static async void ExitApplication()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        Lifecycle.ExitWithin(TimeSpan.FromSeconds(10));
        try
        {
            await SaveStateAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Saving at exit failed", ex);
        }
        Log.Stop("exit");
        Shutdown();
    }
}

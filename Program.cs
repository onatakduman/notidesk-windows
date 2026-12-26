using System;
using System.Linq;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace NtfyDesktop;

/// <summary>
/// Custom entry point (the XAML-generated Main is disabled with
/// DISABLE_XAML_GENERATED_MAIN) that makes Notidesk single-instance.
/// </summary>
/// <remarks>
/// WinUI apps are multi-instance by default, and Notidesk keeps running in the tray
/// after its window is closed. Opening it again from Start (or being started at
/// sign-in while already running) used to create a second process: a second tray
/// icon, every subscription streamed twice, a duplicate toast for every message, and
/// two processes writing the same history files. Now any later launch hands its
/// activation to the running instance, which shows its window, and exits.
/// </remarks>
public static class Program
{
    private const string InstanceKey = "Notidesk.Main";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEvent(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll")]
    private static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("ole32.dll")]
    private static extern uint CoWaitForMultipleObjects(uint dwFlags, uint dwMilliseconds, uint nHandles, IntPtr[] pHandles, out uint dwIndex);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    private const uint CWMO_DEFAULT = 0;

    /// <summary>
    /// Longest a second launch waits for the running instance. It used to wait forever, so
    /// every launch hung too when the running one was stuck.
    /// </summary>
    private const uint RedirectTimeoutMs = 8_000;

    /// <summary>True when Windows restarted the app after an update or crash (no window).</summary>
    public static bool StartedInBackground { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();

        StartedInBackground = Array.IndexOf(args, Services.Lifecycle.BackgroundArgument) >= 0;

        if (RedirectToRunningInstance())
        {
            return 0;
        }

        // Exceptions outside the UI thread end the process: leave a trace first.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                Services.Log.Error("Fatal exception", ex);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Services.Log.Error("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
        Services.Log.Start();

        ApplyLanguageOverride();

        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });

        return 0;
    }

    /// <summary>
    /// Applies the language chosen in Settings before any UI or string loads, so
    /// x:Uid lookups and <see cref="Services.Loc"/> use it. Empty follows Windows.
    /// </summary>
    private static void ApplyLanguageOverride()
    {
        try
        {
            var language = new Services.PersistenceService().LoadSettings().Language;
            if (string.IsNullOrEmpty(language))
            {
                // The Windows App SDK version rejects an empty value, so going back to
                // "follow Windows" needs the system one.
                Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = string.Empty;
                return;
            }
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = language;
        }
        catch (Exception ex)
        {
            Services.Log.Error("Applying the language override failed", ex);
        }
    }

    /// <summary>
    /// Registers this process as the main instance, or, if another instance already
    /// is, redirects this activation to it. Returns true if this process should exit.
    /// </summary>
    /// <remarks>
    /// After a crash Windows can keep a copy of the process for minutes while it reports
    /// it. The copy still holds the instance key and accepts redirects without acting on
    /// them, so Notidesk could not be opened. Such a holder is skipped by using the next key.
    /// </remarks>
    private static bool RedirectToRunningInstance()
    {
        try
        {
            var current = AppInstance.GetCurrent();
            var activation = current.GetActivatedEventArgs();
            for (var n = 0; n < 4; n++)
            {
                var holder = AppInstance.FindOrRegisterForKey(n == 0 ? InstanceKey : $"{InstanceKey}-{n}");
                if (holder.IsCurrent)
                {
                    // An instance started while this key was stuck runs under a later one.
                    var other = AppInstance.GetInstances().FirstOrDefault(i =>
                        !i.IsCurrent && i.Key.StartsWith(InstanceKey, StringComparison.Ordinal) && IsRunning(i.ProcessId));
                    if (other is not null && Redirect(other, activation))
                    {
                        current.UnregisterKey();
                        return true;
                    }
                    // Raised on a background thread when a later launch redirects to us.
                    current.Activated += (_, e) => App.OnRedirectedActivation(e);
                    return false;
                }
                if (IsRunning(holder.ProcessId) && Redirect(holder, activation))
                {
                    return true;
                }
                Services.Log.Info("The running instance has crashed or does not answer; starting a new one.");
                EndStuckInstance(holder.ProcessId);
            }
        }
        catch (Exception ex)
        {
            Services.Log.Error("Single-instance check failed", ex);
        }
        // Better to run as a second instance than not at all.
        return false;
    }

    /// <summary>Our own process with this ID, or null if it has ended.</summary>
    private static Process? FindProcess(uint processId)
    {
        try
        {
            var process = Process.GetProcessById((int)processId);
            using var self = Process.GetCurrentProcess();
            if (process.ProcessName == self.ProcessName)
            {
                return process;
            }
            process.Dispose(); // the ID has been reused
        }
        catch (ArgumentException)
        {
            // Not running.
        }
        return null;
    }

    /// <summary>False for a process that has ended, or that Windows has frozen to report its crash.</summary>
    private static bool IsRunning(uint processId)
    {
        try
        {
            using var process = FindProcess(processId);
            if (process is null)
            {
                return false;
            }
            // While reporting, every thread but the one that crashed is suspended.
            var threads = process.Threads.Cast<ProcessThread>().ToList();
            var suspended = threads.Count(t =>
                t.ThreadState == System.Diagnostics.ThreadState.Wait && t.WaitReason == ThreadWaitReason.Suspended);
            return threads.Count > 0 && suspended < threads.Count - 1;
        }
        catch (Exception ex)
        {
            Services.Log.Error("Checking the running instance failed", ex);
            return true;
        }
    }

    /// <summary>Hands this activation to the running instance; false if it doesn't answer.</summary>
    private static bool Redirect(AppInstance mainInstance, AppActivationArguments activation)
    {
        // Let the running instance bring its window to the foreground (Windows only
        // allows that for the process the user just interacted with, i.e. this one).
        AllowSetForegroundWindow(mainInstance.ProcessId);

        // The redirect must not block this STA thread outright: run it on a worker
        // and pump COM messages while waiting for it to finish.
        var done = CreateEvent(IntPtr.Zero, true, false, null);
        var redirected = false;
        Task.Run(() =>
        {
            try
            {
                mainInstance.RedirectActivationToAsync(activation).AsTask().Wait();
                redirected = true;
            }
            catch (Exception ex)
            {
                Services.Log.Error("Redirecting activation failed", ex);
            }
            finally
            {
                SetEvent(done);
            }
        });
        var waited = CoWaitForMultipleObjects(CWMO_DEFAULT, RedirectTimeoutMs, 1, new[] { done }, out _);
        if (waited == 0)
        {
            CloseHandle(done);
        } // else the worker may still signal it: leave it to process exit
        return waited == 0 && redirected;
    }

    private static void EndStuckInstance(uint processId)
    {
        try
        {
            using var process = FindProcess(processId);
            process?.Kill();
        }
        catch (Exception ex)
        {
            Services.Log.Error("Ending the stuck instance failed", ex);
        }
    }
}

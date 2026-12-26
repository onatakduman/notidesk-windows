using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace NtfyDesktop.Services;

/// <summary>
/// Asks Windows to start Notidesk again, hidden in the tray, after it closed the app to
/// install an update or after a crash. Without it notifications stop until the user
/// opens the app.
/// </summary>
public static class Lifecycle
{
    /// <summary>Command-line argument for a start without a window.</summary>
    public const string BackgroundArgument = "--background";

    // After a reboot "Start with Windows" decides, not this.
    private const int RESTART_NO_REBOOT = 8;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string? commandLine, int flags);

    public static void RegisterRestart()
    {
        try
        {
            var result = RegisterApplicationRestart(BackgroundArgument, RESTART_NO_REBOOT);
            if (result != 0)
            {
                Log.Info($"RegisterApplicationRestart returned 0x{result:X8}");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Registering the restart failed", ex);
        }
    }

    /// <summary>
    /// Ends the process if a normal exit hasn't within <paramref name="limit"/>. A tray
    /// app that lingers blocks its own update and is reported as a hang.
    /// </summary>
    public static void ExitWithin(TimeSpan limit)
    {
        var watchdog = new Thread(() =>
        {
            Thread.Sleep(limit);
            Environment.Exit(0);
        })
        {
            IsBackground = true,
            Name = "Exit watchdog",
        };
        watchdog.Start();
    }
}

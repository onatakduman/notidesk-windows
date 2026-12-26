using System;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;

namespace NtfyDesktop.Services;

public static class DispatcherExtensions
{
    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread and logs anything it throws. An
    /// exception that leaves a plain <c>TryEnqueue</c> callback doesn't reach
    /// <c>Application.UnhandledException</c>; it can end the process.
    /// </summary>
    public static bool Post(
        this DispatcherQueue queue,
        Action action,
        DispatcherQueuePriority priority = DispatcherQueuePriority.Normal,
        [CallerMemberName] string caller = "") =>
        queue.TryEnqueue(priority, () =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Error($"UI callback from {caller} failed", ex);
            }
        });
}

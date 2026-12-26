using System;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Windows.Storage;

namespace NtfyDesktop.Services;

/// <summary>
/// A small log file on this PC (LocalState\Diagnostics\notidesk.log). Nothing is ever
/// sent anywhere: the user opens or copies it from Settings › Diagnostics when
/// reporting a problem. Never write topic names, message text or credentials here.
/// </summary>
/// <remarks>
/// Failures used to go to <see cref="Debug.WriteLine(string)"/>, which is compiled out
/// of Release builds, and the Store's crash reports often carry no detail. So a crash
/// left nothing to work with. The log also notes when the previous run didn't exit
/// normally, together with what Windows recorded about it (faulting module and code).
/// </remarks>
public static class Log
{
    private const long MaxBytes = 512 * 1024;
    private const string ProcessFile = "NtfyDesktop.exe";

    private static readonly object Gate = new();
    private static string? _folder;
    private static bool _folderFailed;

    /// <summary>The folder holding the log, or null if it can't be created.</summary>
    public static string? Folder
    {
        get
        {
            if (_folder is null && !_folderFailed)
            {
                try
                {
                    var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "Diagnostics");
                    Directory.CreateDirectory(path);
                    _folder = path;
                }
                catch (Exception ex)
                {
                    _folderFailed = true;
                    Debug.WriteLine($"No log folder: {ex.Message}");
                }
            }
            return _folder;
        }
    }

    private static string? PathOf(string file) => Folder is { } folder ? Path.Combine(folder, file) : null;

    private static string? CurrentFile => PathOf("notidesk.log");

    private static string? PreviousFile => PathOf("notidesk.old.log");

    /// <summary>Exists while the app runs; still there at the next start after a crash.</summary>
    private static string? RunningFile => PathOf("running");

    public static void Info(string text) => Write("INFO ", text);

    public static void Error(string context, Exception ex) => Write("ERROR", $"{context}: {ex}");

    private static void Write(string level, string text)
    {
        Debug.WriteLine($"{level} {text}");
        try
        {
            lock (Gate)
            {
                if (CurrentFile is not { } path)
                {
                    return;
                }
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    File.Move(path, PreviousFile!, overwrite: true);
                }
                var time = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
                File.AppendAllText(path, $"{time} {level} {text}{Environment.NewLine}");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Writing the log failed: {ex.Message}");
        }
    }

    /// <summary>Notes the start of this run and, after an unclean exit, what happened to the last one.</summary>
    public static void Start()
    {
        try
        {
            if (RunningFile is not { } marker)
            {
                return;
            }
            var crashedRun = File.Exists(marker) ? File.ReadAllText(marker) : null;
            File.WriteAllText(marker, DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            Info($"Started: {Summary()}");
            if (crashedRun is not null)
            {
                Info("The previous run did not exit normally (crash, forced close or power loss).");
                _ = Task.Run(() => LogWindowsRecord(crashedRun));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Starting the log failed: {ex.Message}");
        }
    }

    /// <summary>Marks a normal exit, so the next start doesn't report a crash.</summary>
    public static void Stop(string reason)
    {
        Info($"Exiting: {reason}");
        try
        {
            if (RunningFile is { } marker)
            {
                File.Delete(marker);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Removing the running marker failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Copies what Windows itself recorded about the crash or hang (Event Viewer ›
    /// Application). It names the faulting module, also for native crashes that no
    /// handler in the app can see.
    /// </summary>
    private static void LogWindowsRecord(string startedAt)
    {
        try
        {
            if (!DateTimeOffset.TryParse(startedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since))
            {
                since = DateTimeOffset.Now.AddDays(-1);
            }
            // 1000 = application error, 1002 = application hang, 1026 = .NET runtime error.
            var query = new EventLogQuery("Application", PathType.LogName,
                "*[System[(EventID=1000 or EventID=1002 or EventID=1026) and " +
                $"TimeCreated[@SystemTime>='{since.UtcDateTime:yyyy-MM-ddTHH:mm:ss.fffZ}']]]")
            {
                ReverseDirection = true,
            };
            using var reader = new EventLogReader(query);
            var found = 0;
            while (found < 3 && reader.ReadEvent() is { } record)
            {
                using (record)
                {
                    var details = string.Join(" | ", record.Properties.Select(p => p.Value?.ToString()?.Trim()));
                    if (details.Contains(ProcessFile, StringComparison.OrdinalIgnoreCase))
                    {
                        found++;
                        Info($"Windows recorded event {record.Id} at {record.TimeCreated:u}: {details}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Error("Reading Windows' crash record failed", ex);
        }
    }

    /// <summary>App, Windows and architecture, as shown at the top of a report.</summary>
    private static string Summary() =>
        $"Notidesk {AppVersion}, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, " +
        $"{RuntimeInformation.FrameworkDescription}, {CultureInfo.CurrentUICulture.Name}";

    public static string AppVersion
    {
        get
        {
            try
            {
                var v = Windows.ApplicationModel.Package.Current.Id.Version;
                return $"{v.Major}.{v.Minor}.{v.Build}";
            }
            catch (Exception)
            {
                return Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?";
            }
        }
    }

    /// <summary>The text the user copies into a problem report: the environment and the end of the log.</summary>
    public static string Report()
    {
        var text = new StringBuilder().AppendLine(Summary()).AppendLine();
        try
        {
            lock (Gate)
            {
                foreach (var path in new[] { PreviousFile, CurrentFile })
                {
                    if (path is not null && File.Exists(path))
                    {
                        text.Append(File.ReadAllText(path));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            text.AppendLine(ex.Message);
        }
        const int max = 60_000; // fits in a GitHub issue
        var all = text.ToString();
        return all.Length <= max ? all : all[..200] + Environment.NewLine + "…" + Environment.NewLine + all[^(max - 300)..];
    }
}

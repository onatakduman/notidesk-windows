using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NtfyDesktop.Models;
using Windows.Storage;

namespace NtfyDesktop.Services;

/// <summary>
/// Loads and saves subscriptions, message history, and app settings as JSON
/// files in the packaged app's <see cref="ApplicationData.LocalFolder"/>.
/// Writes are serialized through a lock so concurrent stream callbacks can't
/// corrupt a file.
/// </summary>
public sealed class PersistenceService
{
    private const string SubscriptionsFile = "subscriptions.json";
    private const string MessagesFile = "messages.json";
    private const string SettingsFile = "settings.json";
    private const string BackupSuffix = ".bak";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _folder;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // Which save of each file is on disk: a write that had to wait must not replace a newer one.
    private readonly Dictionary<string, long> _written = new();
    private long _lastTicket;

    public PersistenceService()
    {
        // ApplicationData requires package identity; the app always runs packaged
        // via `winapp run`, so this is available.
        _folder = ApplicationData.Current.LocalFolder.Path;
    }

    private string PathFor(string fileName) => Path.Combine(_folder, fileName);

    // --- Subscriptions ---

    public List<Subscription> LoadSubscriptions()
    {
        var list = ReadList<Subscription>(SubscriptionsFile);
        foreach (var sub in list)
        {
            // A hand-edited or damaged file can hold explicit nulls.
            sub.Id = string.IsNullOrEmpty(sub.Id) ? Guid.NewGuid().ToString("N") : sub.Id;
            sub.ServerUrl ??= "https://ntfy.sh";
            sub.Topic ??= string.Empty;
            sub.Token ??= string.Empty;
            sub.Username ??= string.Empty;
            sub.Password ??= string.Empty;
        }
        return list;
    }

    public Task SaveSubscriptionsAsync(IEnumerable<Subscription> subscriptions) =>
        WriteAsync(SubscriptionsFile, Serializer(new List<Subscription>(subscriptions)), keepBackup: true);

    // --- Messages ---

    public List<NtfyMessage> LoadMessages() =>
        ReadList<NtfyMessage>(MessagesFile);

    public Task SaveMessagesAsync(IEnumerable<NtfyMessage> messages) =>
        WriteAsync(MessagesFile, Serializer(new List<NtfyMessage>(messages)), keepBackup: false);

    // --- Settings ---

    public AppSettings LoadSettings()
    {
        var settings = Read<AppSettings>(SettingsFile) ?? new AppSettings();
        Normalize(settings);
        return settings;
    }

    /// <summary>UI thread: the settings are read here, before anything can change them.</summary>
    public Task SaveSettingsAsync(AppSettings settings)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(settings, Options);
        return WriteAsync(SettingsFile, () => json, keepBackup: true);
    }

    // --- Helpers ---

    private static void Normalize(AppSettings s)
    {
        s.Credentials ??= new();
        s.Credentials.RemoveAll(c => c is null);
        foreach (var c in s.Credentials)
        {
            c.ServerUrl ??= string.Empty;
            c.Token ??= string.Empty;
            c.Username ??= string.Empty;
            c.Password ??= string.Empty;
        }
        s.CustomSounds ??= new();
        s.CustomSounds.RemoveAll(c => c is null);
        s.DefaultServerUrl = string.IsNullOrWhiteSpace(s.DefaultServerUrl) ? "https://ntfy.sh" : s.DefaultServerUrl;
        s.Theme ??= "Default";
        s.NotificationSound ??= "Default";
    }

    /// <summary>
    /// The app goes on with empty data, and the next save replaces the file: keep a copy
    /// so the user's topics or history aren't lost for good.
    /// </summary>
    private void KeepUnreadableFile(string fileName)
    {
        try
        {
            File.Copy(PathFor(fileName), PathFor(fileName) + ".unreadable", overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error($"Keeping a copy of {fileName} failed", ex);
        }
    }

    private List<T> ReadList<T>(string fileName)
    {
        var list = Read<List<T>>(fileName) ?? new List<T>();
        list.RemoveAll(item => item is null);
        return list;
    }

    /// <summary>Reads a file, or its backup when it is missing or damaged; null if neither works.</summary>
    private T? Read<T>(string fileName)
        where T : class
    {
        var path = PathFor(fileName);
        foreach (var candidate in new[] { path, path + BackupSuffix })
        {
            try
            {
                if (File.Exists(candidate) &&
                    JsonSerializer.Deserialize<T>(ReadBytes(candidate), Options) is { } value)
                {
                    if (candidate != path)
                    {
                        Log.Info($"{fileName} was restored from its backup.");
                        // Now, or the next save would back up the damaged file over the good copy.
                        File.Copy(candidate, path, overwrite: true);
                    }
                    return value;
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Read {Path.GetFileName(candidate)} failed", ex);
                if (candidate == path)
                {
                    KeepUnreadableFile(fileName);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Antivirus or backup software can hold a file open for a moment. Going on with empty
    /// data because of that would replace the user's topics at the next save.
    /// </summary>
    private static byte[] ReadBytes(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(100 * attempt);
            }
        }
    }

    private static Func<byte[]> Serializer<T>(T value) =>
        () => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    private Task WriteAsync(string fileName, Func<byte[]> serialize, bool keepBackup)
    {
        var ticket = Interlocked.Increment(ref _lastTicket); // in the order of the calls
        return Task.Run(async () =>
        {
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_written.TryGetValue(fileName, out var newest) && newest > ticket)
                {
                    return;
                }
                var bytes = serialize();
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        Replace(PathFor(fileName), bytes, keepBackup);
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 4)
                    {
                        await Task.Delay(100 * attempt).ConfigureAwait(false); // held open by another program
                    }
                }
                _written[fileName] = ticket;
            }
            catch (Exception ex)
            {
                Log.Error($"Write {fileName} failed", ex);
            }
            finally
            {
                _writeLock.Release();
            }
        });
    }

    /// <summary>
    /// Writes a new file and swaps it in, so a crash can't leave half a file. It is flushed
    /// to the disk first: after a power cut the swap could survive without the contents.
    /// </summary>
    private static void Replace(string path, byte[] bytes, bool keepBackup)
    {
        var tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        if (keepBackup && File.Exists(path))
        {
            File.Copy(path, path + BackupSuffix, overwrite: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

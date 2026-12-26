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

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _folder;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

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
        WriteAsync(SubscriptionsFile, new List<Subscription>(subscriptions));

    // --- Messages ---

    public List<NtfyMessage> LoadMessages() =>
        ReadList<NtfyMessage>(MessagesFile);

    public Task SaveMessagesAsync(IEnumerable<NtfyMessage> messages) =>
        WriteAsync(MessagesFile, new List<NtfyMessage>(messages));

    // --- Settings ---

    public AppSettings LoadSettings()
    {
        try
        {
            var path = PathFor(SettingsFile);
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, Options);
                if (settings is not null)
                {
                    Normalize(settings);
                    return settings;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("LoadSettings failed", ex);
            KeepUnreadableFile(SettingsFile);
        }
        return new AppSettings();
    }

    public Task SaveSettingsAsync(AppSettings settings) =>
        WriteAsync(SettingsFile, settings);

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
        try
        {
            var path = PathFor(fileName);
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var list = JsonSerializer.Deserialize<List<T>>(json, Options);
                if (list is not null)
                {
                    list.RemoveAll(item => item is null);
                    return list;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Read {fileName} failed", ex);
            KeepUnreadableFile(fileName);
        }
        return new List<T>();
    }

    private async Task WriteAsync<T>(string fileName, T value)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Serialize(value, Options);
            var path = PathFor(fileName);
            var tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
            // Atomic-ish replace so a crash mid-write can't truncate the real file.
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error($"Write {fileName} failed", ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}

using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace NtfyDesktop.Services;

/// <summary>Saves a message's attachment to a file the user picked.</summary>
public static class AttachmentDownloader
{
    // Redirects are followed, but .NET drops the Authorization header when it does, so
    // credentials never reach a host the server redirects to (e.g. S3 attachment storage).
    // No overall timeout: large files take as long as they take. StallTimeout covers
    // servers that stop answering.
    private static readonly HttpClient Client = new() { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Downloads to a temporary file first, so a failed download never destroys the file
    /// being replaced. Throws with a message for the user on failure.
    /// </summary>
    public static async Task SaveAsync(Uri url, string? authorization, string path)
    {
        var temp = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            await DownloadAsync(url, authorization, temp).ConfigureAwait(false);
            await Task.Run(() => File.Copy(temp, path, overwrite: true)).ConfigureAwait(false);
            MarkAsDownloaded(path);
        }
        catch (Exception)
        {
            RemoveEmpty(path);
            throw;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static async Task DownloadAsync(Uri url, string? authorization, string temp)
    {
        using var stall = new CancellationTokenSource(StallTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (authorization is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
            }
            using var response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new IOException(Loc.F("Msg_SaveHttpError", (int)response.StatusCode));
            }

            await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var target = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
            var chunk = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(chunk, stall.Token).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(StallTimeout);
                await target.WriteAsync(chunk.AsMemory(0, read)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex)
        {
            throw new IOException(Loc.S("Msg_SaveTimeout"), ex);
        }
    }

    /// <summary>
    /// The mark browsers put on downloads: the file comes from whoever published the
    /// message, so Windows should warn before running it. Only NTFS drives keep it.
    /// </summary>
    private static void MarkAsDownloaded(string path)
    {
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        catch (Exception ex)
        {
            LogFailure("Marking a saved attachment as downloaded failed", ex);
        }
    }

    /// <summary>The save dialog creates the file up front; don't leave an empty one behind.</summary>
    private static void RemoveEmpty(string path)
    {
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: 0 })
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            LogFailure("Removing an empty attachment file failed", ex);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            LogFailure("Removing a temporary attachment file failed", ex);
        }
    }

    /// <summary>
    /// Logs only the kind of error: the messages of file and network exceptions name the
    /// file or the server, which don't belong in the log.
    /// </summary>
    public static void LogFailure(string context, Exception ex) =>
        Log.Info($"{context}: {ex.GetType().Name} 0x{ex.HResult:X8}");
}

using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NtfyDesktop.Services;

/// <summary>A server's refusal: what to tell the user, and how long to wait before retrying.</summary>
public sealed class ServerRefusedException : Exception
{
    public ServerRefusedException(string message, HttpStatusCode status, TimeSpan? retryAfter)
        : base(message)
    {
        Status = status;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode Status { get; }

    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// Asking again soon won't help: the sign-in is wrong, or the server already gets too
    /// many requests from here.
    /// </summary>
    public bool RetrySlowly =>
        Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests;

    /// <summary>Reads an unsuccessful response. ntfy answers with <c>{"http":401,"error":"unauthorized"}</c>.</summary>
    public static async Task<ServerRefusedException> FromAsync(HttpResponseMessage response, CancellationToken token)
    {
        var body = string.Empty;
        try
        {
            if ((response.Content.Headers.ContentLength ?? 0) <= 64 * 1024)
            {
                body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Log.Info($"The server's error text could not be read: {ex.Message}");
        }

        var retry = response.Headers.RetryAfter;
        return new ServerRefusedException(
            Describe(response.StatusCode, body),
            response.StatusCode,
            retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : null));
    }

    private static string Describe(HttpStatusCode status, string body)
    {
        var code = (int)status;
        switch (status)
        {
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                return Loc.F("Http_NoAccess", code);
            case HttpStatusCode.RequestEntityTooLarge:
                return Loc.F("Http_TooLarge", code);
            case HttpStatusCode.TooManyRequests:
                return Loc.F("Http_TooMany", code);
        }

        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
            {
                return $"HTTP {code}: {error.GetString()}";
            }
        }
        catch (JsonException)
        {
            // Not ntfy's own answer, e.g. a proxy's HTML page: the code says enough.
        }
        return $"HTTP {code}";
    }
}

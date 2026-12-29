using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;

namespace Jellyfin.Plugin.Mangarr.Mangarr;

/// <summary>Appels HTTP bruts vers Mangarr. Les redirections sont refusées pour ne jamais envoyer un secret ailleurs.</summary>
public sealed class MangarrClient : IDisposable
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Func<PluginConfiguration> _configuration;
    private readonly AccountStore _store;
    private readonly HttpClient _http;

    public MangarrClient(Func<PluginConfiguration> configuration, AccountStore store)
    {
        _configuration = configuration;
        _store = store;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        { Timeout = TimeSpan.FromSeconds(100) }; // une recherche dans toutes les sources peut dépasser 45 secondes
    }

    public static bool TryParseUrl(string? value, out Uri url)
    {
        url = null!;
        if (!Uri.TryCreate(value?.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || parsed.UserInfo.Length > 0 || parsed.Query.Length > 0 || parsed.Fragment.Length > 0)
        {
            return false;
        }

        url = parsed;
        return true;
    }

    /// <summary>Appel avec la clé API, donc avec les droits administrateur.</summary>
    public async Task<T> AdminAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct, string? url = null, string? apiKey = null)
    {
        var key = apiKey ?? _store.ApiKey;
        if (string.IsNullOrEmpty(key))
        {
            throw MangarrException.NotConfigured();
        }

        using var response = await SendAsync(method, path, body, r => r.Headers.TryAddWithoutValidation("X-Api-Key", key), ct, url).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new MangarrException(502, "bad_api_key", "Mangarr refuse la clé API.");
        }

        return await ReadAsync<T>(response, ct).ConfigureAwait(false);
    }

    public Task<HttpResponseMessage> SessionAsync(HttpMethod method, string path, object? body, string cookie, CancellationToken ct) =>
        SendAsync(method, path, body, r => r.Headers.TryAddWithoutValidation("Cookie", cookie), ct);

    /// <summary>Flux des événements de Mangarr. Avec la clé API, il contient la lecture de tous les comptes.</summary>
    public async Task<HttpResponseMessage> EventsAsync(CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Get, "api/v1/events", null, r => r.Headers.TryAddWithoutValidation("X-Api-Key", _store.ApiKey), ct, null, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                throw await ErrorAsync(response, ct).ConfigureAwait(false);
            }
        }

        return response;
    }

    public Task<HttpResponseMessage> LoginAsync(string username, string password, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "api/v1/auth/login", new { username, password }, null, ct);

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await ErrorAsync(response, ct).ConfigureAwait(false);
        }

        if (typeof(T) == typeof(NoContent))
        {
            return default!;
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct).ConfigureAwait(false)
                ?? throw new JsonException("réponse vide");
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new MangarrException(502, "not_mangarr", "La réponse reçue n'est pas celle de Mangarr. Vérifie l'adresse.", e);
        }
        catch (HttpRequestException e)
        {
            throw Unreachable(e);
        }
    }

    public static async Task<MangarrException> ErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? detail = null;
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<Problem>(Json, ct).ConfigureAwait(false);
            detail = problem?.Detail;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or HttpRequestException)
        {
            // Corps absent ou illisible : le statut suffit.
        }

        var status = (int)response.StatusCode;
        return status switch
        {
            400 or 422 => new MangarrException(400, "refused", detail ?? "Mangarr a refusé la demande."),
            403 => new MangarrException(403, "group_forbidden", "Ton groupe Mangarr n'autorise pas cette action."),
            404 => new MangarrException(404, "not_found", detail ?? "Introuvable dans Mangarr."),
            409 => new MangarrException(409, "conflict", detail ?? "Déjà présent dans Mangarr."),
            429 => new MangarrException(503, "busy", "Mangarr reçoit trop de demandes. Réessaie dans quelques minutes."),
            _ => new MangarrException(502, "mangarr_error", $"Mangarr a répondu avec une erreur ({status})." + (detail is null ? string.Empty : " " + detail))
        };
    }

    public void Dispose() => _http.Dispose();

    private static MangarrException Unreachable(Exception e) =>
        new(502, "unreachable", "Mangarr ne répond pas.", e);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, Action<HttpRequestMessage>? authenticate, CancellationToken ct, string? url = null, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        if (!TryParseUrl(url ?? _configuration().MangarrUrl, out var root))
        {
            throw MangarrException.NotConfigured();
        }

        using var request = new HttpRequestMessage(method, new Uri(root, path));
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        }

        authenticate?.Invoke(request);
        try
        {
            return await _http.SendAsync(request, completion, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw Unreachable(e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw Unreachable(e);
        }
    }

    private sealed record Problem(string? Detail);
}

/// <summary>Type de réponse des appels dont le corps est ignoré.</summary>
public sealed class NoContent;

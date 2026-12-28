using System.Globalization;
using Jellyfin.Plugin.Mangarr.Accounts;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mangarr.Mangarr;

public sealed record SearchResult(IReadOnlyList<MangaResult> Results, IReadOnlyList<string> Providers, IReadOnlyList<string> FailedProviders);

public sealed record RequestView(long Id, string Title, string? CoverUrl, int Year, string Status, string? Reason, DateTime CreatedAt, int Count, string? Url, bool CanConfirm = false);

/// <summary>Recherche et demandes, toujours avec le compte Mangarr de la personne.</summary>
public sealed class MangaService
{
    private readonly AccountService _accounts;
    private readonly ConfirmationService _confirmation;
    private readonly ILogger<MangaService> _logger;

    public MangaService(AccountService accounts, ConfirmationService confirmation, ILogger<MangaService> logger)
    {
        _accounts = accounts;
        _confirmation = confirmation;
        _logger = logger;
    }

    /// <summary>
    /// Interroge tous les fournisseurs actifs de Mangarr. Le premier appel laisse Mangarr choisir et renvoie
    /// la liste à jour des fournisseurs ; les autres sont ensuite interrogés en parallèle.
    /// </summary>
    public async Task<SearchResult> SearchAsync(JellyfinUser user, string query, CancellationToken ct)
    {
        var path = "api/v1/series/lookup?q=" + Uri.EscapeDataString(query);
        var first = await _accounts.CallAsync<LookupResponse>(user, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        var modules = first.Modules ?? [];
        var failed = new HashSet<string>();
        AddFailures(failed, modules, first.Errors);

        // Ceux que Mangarr a déjà essayés sans résultat ne sont pas redemandés.
        var remaining = modules.Where(m => m.Id != first.ModuleId && first.Skipped?.Contains(m.Name) != true);
        var others = await Task.WhenAll(remaining.Select(async module =>
        {
            try
            {
                var response = await _accounts.CallAsync<LookupResponse>(
                    user,
                    HttpMethod.Get,
                    path + "&moduleId=" + module.Id.ToString(CultureInfo.InvariantCulture),
                    null,
                    ct).ConfigureAwait(false);
                return (module, response, ok: true);
            }
            catch (MangarrException e)
            {
                _logger.LogWarning(e, "Le fournisseur {Provider} n'a pas répondu", module.Name);
                return (module, response: new LookupResponse(), ok: false);
            }
        })).ConfigureAwait(false);

        foreach (var (module, response, ok) in others)
        {
            if (!ok)
            {
                failed.Add(module.Name);
            }

            AddFailures(failed, modules, response.Errors);
        }

        var candidates = others.Select(o => o.response).Prepend(first).SelectMany(r => r.Results ?? []);
        var ordered = candidates.OrderBy(c => modules.FindIndex(m => m.Id == c.ModuleId)); // tri stable
        return new SearchResult(SearchMerger.Merge(ordered), modules.ConvertAll(m => m.Name), [.. failed]);
    }

    public async Task<IReadOnlyList<RequestView>> RequestsAsync(JellyfinUser user, CancellationToken ct)
    {
        var requests = await _accounts.CallAsync<List<MangarrRequest>>(user, HttpMethod.Get, "api/v1/requests", null, ct).ConfigureAwait(false);
        var canConfirm = requests.Exists(ConfirmationService.IsWaiting) && await _confirmation.CanConfirmAsync(user, ct).ConfigureAwait(false);
        return requests.Where(r => r.Kind != "import")
            .Select(r => ToView(r) with { CanConfirm = canConfirm && ConfirmationService.IsWaiting(r) })
            .ToList();
    }

    public async Task<RequestView> RequestAsync(JellyfinUser user, long moduleId, string id, string? note, CancellationToken ct)
    {
        try
        {
            var created = await _accounts.CallAsync<CreatedRequest>(user, HttpMethod.Post, "api/v1/requests", new { moduleId, id, note = note ?? string.Empty }, ct).ConfigureAwait(false);
            return ToView(created.Request);
        }
        catch (MangarrException e) when (e.Code == "conflict")
        {
            throw new MangarrException(409, "already_available", "Ce manga est déjà dans la bibliothèque.", e);
        }
    }

    public Task WithdrawAsync(JellyfinUser user, long requestId, CancellationToken ct) =>
        _accounts.CallAsync<NoContent>(user, HttpMethod.Delete, $"api/v1/requests/{requestId}/mine", null, ct);

    private static void AddFailures(HashSet<string> failed, List<MetadataModule> modules, List<string>? errors)
    {
        // Mangarr écrit « Nom : cause ». Seul le nom est montré, la cause peut contenir des détails internes.
        foreach (var error in errors ?? [])
        {
            if (modules.Find(m => error.StartsWith(m.Name + ":", StringComparison.Ordinal)) is { } module)
            {
                failed.Add(module.Name);
            }
        }
    }

    private static RequestView ToView(MangarrRequest r) => new(
        r.Id,
        r.Title,
        SearchMerger.SafeUrl(r.Metadata?.CoverUrl),
        r.Metadata?.Year ?? 0,
        r.Status,
        r.Reason,
        r.CreatedAt,
        r.Count,
        SearchMerger.SafeUrl(r.Metadata?.Url));
}

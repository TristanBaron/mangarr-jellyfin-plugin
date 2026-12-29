using System.Globalization;
using Jellyfin.Plugin.Mangarr.Accounts;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mangarr.Mangarr;

public sealed record SearchResult(IReadOnlyList<MangaResult> Results, IReadOnlyList<string> Providers, IReadOnlyList<string> FailedProviders);

public sealed record RequestView(long Id, string Title, string? CoverUrl, int Year, string Status, string? Reason, DateTime CreatedAt, int Count, string? Url, bool CanConfirm = false, DownloadProgress? Progress = null, bool Partial = false);

/// <summary>Recherche et demandes, toujours avec le compte Mangarr de la personne.</summary>
public sealed class MangaService
{
    private readonly AccountService _accounts;
    private readonly ProgressService _progress;
    private readonly ILogger<MangaService> _logger;

    public MangaService(AccountService accounts, ProgressService progress, ILogger<MangaService> logger)
    {
        _accounts = accounts;
        _progress = progress;
        _logger = logger;
    }

    /// <summary>
    /// Interroge tous les fournisseurs actifs de Mangarr. Le premier appel laisse Mangarr choisir et renvoie
    /// la liste à jour des fournisseurs ; les autres sont ensuite interrogés en parallèle.
    /// </summary>
    public async Task<SearchResult> SearchAsync(JellyfinUser user, string query, CancellationToken ct)
    {
        var (candidates, modules, failed) = await LookupAsync(user, query, ct).ConfigureAwait(false);
        return new SearchResult(SearchMerger.Merge(candidates), modules.ConvertAll(m => m.Name), [.. failed]);
    }

    /// <summary>Fiche d'un manga populaire dont une source n'a donné que le titre, si elle est identifiable sans doute.</summary>
    public async Task<MangaResult?> FindAsync(JellyfinUser user, string title, CancellationToken ct) =>
        SearchMerger.Find((await LookupAsync(user, title, ct).ConfigureAwait(false)).Candidates, title);

    private async Task<(IEnumerable<LookupCandidate> Candidates, List<MetadataModule> Modules, HashSet<string> Failed)> LookupAsync(JellyfinUser user, string query, CancellationToken ct)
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
        return (candidates.OrderBy(c => modules.FindIndex(m => m.Id == c.ModuleId)), modules, failed); // tri stable
    }

    public async Task<IReadOnlyList<RequestView>> RequestsAsync(JellyfinUser user, CancellationToken ct)
    {
        var requests = await _accounts.CallAsync<List<MangarrRequest>>(user, HttpMethod.Get, "api/v1/requests", null, ct).ConfigureAwait(false);
        var tracked = requests.Where(ProgressService.IsTracked).Select(r => r.SeriesId).ToHashSet();
        List<string> permissions = [];
        if (tracked.Count > 0 || requests.Exists(ConfirmationService.IsWaiting))
        {
            var status = await _accounts.CallAsync<AuthStatus>(user, HttpMethod.Get, "api/v1/auth/status", null, ct).ConfigureAwait(false);
            permissions = status.Account?.Permissions ?? [];
        }

        var canConfirm = ConfirmationService.IsAllowed(permissions);
        var progress = tracked.Count > 0 && ProgressService.IsAllowed(permissions)
            ? await _progress.ForSeriesAsync(user, tracked, ct).ConfigureAwait(false)
            : new Dictionary<long, DownloadProgress>();
        var available = requests.Where(r => ProgressService.IsTracked(r) && r.Status == "available").Select(r => r.SeriesId).ToHashSet();
        var partial = await _progress.PartialAsync(user, available, progress, ct).ConfigureAwait(false);
        return requests.Where(r => r.Kind != "import")
            .Select(r => ToView(r) with
            {
                CanConfirm = canConfirm && ConfirmationService.IsWaiting(r),
                Progress = ProgressService.IsTracked(r) ? progress.GetValueOrDefault(r.SeriesId) : null,
                Partial = r.Status == "available" && partial.Contains(r.SeriesId)
            })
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

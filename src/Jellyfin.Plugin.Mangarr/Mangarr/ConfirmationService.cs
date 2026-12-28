using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Mangarr.Accounts;

namespace Jellyfin.Plugin.Mangarr.Mangarr;

/// <summary>Une série telle qu'une source la propose. Ces valeurs reviennent de l'interface au moment de confirmer.</summary>
public sealed record SeriesChoice(
    [property: JsonPropertyName("moduleId")][Range(1, long.MaxValue)] long ModuleId,
    [property: JsonPropertyName("sourceId")][Required, StringLength(200)] string SourceId,
    [property: JsonPropertyName("url")][Required, StringLength(2000)] string Url,
    [property: JsonPropertyName("engineRef")][StringLength(2000)] string? EngineRef,
    [property: JsonPropertyName("title")][StringLength(500)] string? Title,
    [property: JsonPropertyName("sourceName")][StringLength(200)] string? SourceName,
    [property: JsonPropertyName("lang")][StringLength(20)] string? Lang);

/// <param name="Score">Ressemblance du titre en pourcentage, ou null si Mangarr ne l'a pas calculée.</param>
public sealed record SeriesCandidate(SeriesChoice Choice, string? Cover, int? Score, int? Chapters);

/// <param name="Incomplete">Mangarr n'a pas eu le temps d'interroger toutes les sources.</param>
public sealed record CandidateList(IReadOnlyList<SeriesCandidate> Items, IReadOnlyList<string> FailedSources, bool Incomplete);

/// <summary>Choix de la bonne série quand Mangarr n'a pas su l'associer tout seul à une demande.</summary>
public sealed class ConfirmationService
{
    private const int PerSource = 6;
    private const int Limit = 60;

    // Les droits que Mangarr exige pour chercher dans les sources et ajouter une série.
    private static readonly string[] Rights = ["requests.manage", "library.add"];

    // Mangarr essaie d'abord seul pendant trois minutes au plus : confirmer en même temps ferait deux ajouts.
    private static readonly TimeSpan AutomaticAttempt = TimeSpan.FromMinutes(3);

    private readonly AccountService _accounts;

    public ConfirmationService(AccountService accounts) => _accounts = accounts;

    /// <summary>La demande attend un choix. Le droit de la personne se vérifie à part.</summary>
    public static bool IsWaiting(MangarrRequest request) =>
        request is { Mine: true, Status: "pending" } && string.IsNullOrEmpty(request.Kind)
        && (request.WorkId > 0 || (request.Metadata is { ModuleId: > 0 } && !string.IsNullOrEmpty(request.Metadata.Id)))
        && (!string.IsNullOrEmpty(request.Reason) || DateTime.UtcNow - request.CreatedAt.ToUniversalTime() > AutomaticAttempt);

    public async Task<bool> CanConfirmAsync(JellyfinUser user, CancellationToken ct)
    {
        var status = await _accounts.CallAsync<AuthStatus>(user, HttpMethod.Get, "api/v1/auth/status", null, ct).ConfigureAwait(false);
        return status.Account?.Permissions?.Any(Rights.Contains) == true;
    }

    /// <param name="query">Titre à chercher à la place de celui de la demande.</param>
    public async Task<CandidateList> CandidatesAsync(JellyfinUser user, long requestId, string? query, CancellationToken ct)
    {
        var request = await WaitingAsync(user, requestId, ct).ConfigureAwait(false);
        var found = await _accounts.CallAsync<QuickSearchResponse>(
            user,
            HttpMethod.Post,
            "api/v1/sources/quick-search",
            new
            {
                query = string.IsNullOrWhiteSpace(query) ? request.Title : query.Trim(),
                titles = (request.Metadata?.AltTitles ?? []).Prepend(request.Title),
                lang = request.Language ?? string.Empty
            },
            ct).ConfigureAwait(false);

        var scored = (found.Top ?? []).Prepend(found.Match).OfType<QuickCandidate>()
            .Select(c => Candidate(c.ModuleId, c.SourceId, c.SourceName, c.Lang, c.Manga, c.Score, c.Chapters?.Count));
        var others = (found.Groups ?? []).SelectMany(g => (g.Results ?? []).Take(PerSource)
            .Select(m => Candidate(g.ModuleId, g.SourceId, g.SourceName, g.Lang, m, null, null)));
        return new CandidateList(
            scored.Concat(others).DistinctBy(c => (c.Choice.ModuleId, c.Choice.SourceId, c.Choice.Url)).Take(Limit).ToList(),
            (found.Searched ?? []).Where(s => !string.IsNullOrEmpty(s.Error)).Select(s => s.SourceName).Distinct().ToList(),
            found.Remaining is { Count: > 0 } && found.Match is null);
    }

    /// <summary>Ajoute la série depuis les sources choisies, la première étant la principale, et valide la demande.</summary>
    public async Task ConfirmAsync(JellyfinUser user, long requestId, IReadOnlyList<SeriesChoice> choices, CancellationToken ct)
    {
        var request = await WaitingAsync(user, requestId, ct).ConfigureAwait(false);
        var language = request.Language;
        if (string.IsNullOrEmpty(language) && choices.Any(c => IsMultilingual(c.Lang)))
        {
            var offered = await _accounts.CallAsync<OfferedLanguages>(user, HttpMethod.Get, "api/v1/languages", null, ct).ConfigureAwait(false);
            language = offered.Defaults?.FirstOrDefault() ?? offered.Languages?.FirstOrDefault();
        }

        var metadata = request.Metadata;
        var body = new Dictionary<string, object>
        {
            ["requestId"] = requestId,
            ["sources"] = choices.Select(c => c with { Lang = IsMultilingual(c.Lang) ? language : c.Lang }),
            // Les réglages qu'utilise Mangarr quand il ajoute une demande tout seul.
            ["monitor"] = "all",
            ["monitorNew"] = "all",
            ["searchMissing"] = true
        };
        if (request.WorkId > 0)
        {
            body["workId"] = request.WorkId;
        }
        else
        {
            body["metadata"] = new { moduleId = metadata!.ModuleId, provider = metadata.Provider ?? string.Empty, id = metadata.Id };
        }

        // Sans annulation : fermer la page ne doit pas laisser une série ajoutée sans valider la demande.
        await _accounts.CallAsync<NoContent>(user, HttpMethod.Post, "api/v1/series/editions", body, CancellationToken.None).ConfigureAwait(false);
    }

    public Task<CoverImage> ThumbnailAsync(JellyfinUser user, long moduleId, string sourceId, string url, string? engineRef, CancellationToken ct) =>
        sourceId is "." or ".."
            ? throw new MangarrException(400, "bad_source", "Source inconnue.")
            : _accounts.ImageAsync(
                user,
                $"api/v1/sources/{moduleId.ToString(CultureInfo.InvariantCulture)}/{Uri.EscapeDataString(sourceId)}/thumbnail?{Query(url, engineRef)}",
                ct);

    private static bool IsMultilingual(string? lang) => string.IsNullOrWhiteSpace(lang) || lang.Trim().ToLowerInvariant() is "all" or "multi";

    private static string Query(string url, string? engineRef) =>
        $"url={Uri.EscapeDataString(url)}&engineRef={Uri.EscapeDataString(engineRef ?? string.Empty)}";

    private static SeriesCandidate Candidate(long moduleId, string sourceId, string sourceName, string? lang, SourceManga manga, double? score, int? chapters) => new(
        new SeriesChoice(moduleId, sourceId, manga.Url, manga.EngineRef, manga.Title, sourceName, lang),
        string.IsNullOrEmpty(manga.ThumbnailUrl)
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"Mangarr/Sources/Thumbnail?moduleId={moduleId}&sourceId={Uri.EscapeDataString(sourceId)}&{Query(manga.Url, manga.EngineRef)}"),
        score is null ? null : (int)Math.Round(score.Value * 100),
        chapters ?? manga.ChapterCount);

    private async Task<MangarrRequest> WaitingAsync(JellyfinUser user, long requestId, CancellationToken ct)
    {
        var path = "api/v1/requests/" + requestId.ToString(CultureInfo.InvariantCulture);
        var request = await _accounts.CallAsync<MangarrRequest>(user, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        return IsWaiting(request)
            ? request
            : throw new MangarrException(409, "not_waiting", "Cette demande n'attend plus de confirmation.");
    }
}

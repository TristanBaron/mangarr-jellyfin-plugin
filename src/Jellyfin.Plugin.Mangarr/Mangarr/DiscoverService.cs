using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Mangarr.Accounts;

namespace Jellyfin.Plugin.Mangarr.Mangarr;

/// <param name="Cover">Adresse de la couverture dans le plugin, relative à Jellyfin.</param>
/// <param name="Local">Vrai pour une série de la bibliothèque, faux pour un titre d'une source.</param>
public sealed record DiscoverManga(
    string Title,
    string? Detail,
    string? Description,
    string? Status,
    IReadOnlyList<string> Genres,
    string? Cover,
    bool InLibrary,
    bool Local);

public sealed record DiscoverShelf(string Id, IReadOnlyList<DiscoverManga> Items);

public sealed record CoverImage(byte[] Data, string ContentType);

/// <summary>Contenu de la page Discover de Mangarr, tel que le voit le compte de la personne.</summary>
public sealed partial class DiscoverService
{
    public const string Popular = "popular";
    public const string Recommendations = "recommendations";
    public const string Updates = "updates";

    private const int Limit = 30;

    private readonly AccountService _accounts;

    public DiscoverService(AccountService accounts) => _accounts = accounts;

    /// <summary>Rangées connues, dans l'ordre d'affichage.</summary>
    public static IReadOnlyList<string> Shelves { get; } = [Popular, Recommendations, Updates];

    public static IReadOnlyDictionary<string, string> Titles { get; } = new Dictionary<string, string>
    {
        [Popular] = "Mangas populaires",
        [Recommendations] = "Mangas recommandés pour toi",
        [Updates] = "Mangas mis à jour récemment"
    };

    public async Task<IReadOnlyList<DiscoverShelf>> GetAsync(JellyfinUser user, IReadOnlyCollection<string> wanted, CancellationToken ct)
    {
        if (!Shelves.Any(wanted.Contains))
        {
            return [];
        }

        var path = "api/v1/discover?limit=" + Limit.ToString(CultureInfo.InvariantCulture);
        var found = await _accounts.CallAsync<DiscoverResponse>(user, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        return Shelves.Where(wanted.Contains)
            .Select(id => new DiscoverShelf(id, id switch
            {
                Popular => (found.Popular ?? []).ConvertAll(FromSource),
                Recommendations => (found.Recommendations ?? []).ConvertAll(i => FromLibrary(i, Genres(i.MatchingGenres, 2))),
                _ => (found.Updates ?? []).ConvertAll(i => FromLibrary(i, string.IsNullOrEmpty(i.LatestChapter) ? null : "Chapitre " + i.LatestChapter))
            }))
            .Where(shelf => shelf.Items.Count > 0)
            .ToList();
    }

    public Task<CoverImage> SeriesCoverAsync(JellyfinUser user, long seriesId, CancellationToken ct) =>
        _accounts.ImageAsync(user, $"api/v1/series/{seriesId.ToString(CultureInfo.InvariantCulture)}/cover", ct);

    /// <summary>Couverture d'une source. Mangarr signe le jeton : il ne peut désigner qu'une image qu'il a lui-même proposée.</summary>
    public Task<CoverImage> ThumbnailAsync(JellyfinUser user, string token, CancellationToken ct) =>
        Token().IsMatch(token)
            ? _accounts.ImageAsync(user, "api/v1/discover/thumbnail?token=" + token, ct)
            : throw new MangarrException(400, "bad_token", "Couverture inconnue.");

    [GeneratedRegex(@"^[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\z")]
    private static partial Regex Token();

    private static string? Genres(List<string>? genres, int count) =>
        genres is { Count: > 0 } ? string.Join(", ", genres.Take(count)) : null;

    private static DiscoverManga FromSource(DiscoverSourceItem item)
    {
        const string Marker = "?token=";
        var start = item.ThumbnailUrl?.IndexOf(Marker, StringComparison.Ordinal) ?? -1;
        var token = start < 0 ? string.Empty : item.ThumbnailUrl![(start + Marker.Length)..];
        return new DiscoverManga(
            item.Title,
            item.SourceName,
            null,
            null,
            [],
            Token().IsMatch(token) ? "Mangarr/Discover/Thumbnail?token=" + token : null,
            item.ExistingSeriesId > 0,
            false);
    }

    private static DiscoverManga FromLibrary(DiscoverLibraryItem item, string? detail) => new(
        item.Title,
        detail,
        item.Description,
        item.Status,
        item.Genres?.Take(6).ToList() ?? [],
        // La date change avec la couverture : le navigateur peut garder l'image entre-temps.
        string.Create(CultureInfo.InvariantCulture, $"Mangarr/Discover/Cover/{item.SeriesId}?v={item.ChangedAt.ToUnixTimeSeconds()}"),
        true,
        true);
}

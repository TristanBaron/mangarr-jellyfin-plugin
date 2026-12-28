namespace Jellyfin.Plugin.Mangarr.Mangarr;

public sealed record MangaResult(
    long ModuleId,
    string Id,
    string Title,
    IReadOnlyList<string> AltTitles,
    string? CoverUrl,
    string? Description,
    int Year,
    string? Format,
    string? Status,
    IReadOnlyList<string> Genres,
    string? Url,
    IReadOnlyList<string> Providers,
    bool InLibrary,
    string? RequestStatus,
    bool RequestedByMe);

/// <summary>Réunit les fiches d'une même œuvre trouvées chez plusieurs fournisseurs.</summary>
public static class SearchMerger
{
    /// <param name="candidates">Résultats dans l'ordre de priorité des fournisseurs.</param>
    public static List<MangaResult> Merge(IEnumerable<LookupCandidate> candidates)
    {
        var groups = new List<Group>();
        var order = new Dictionary<LookupCandidate, int>(ReferenceEqualityComparer.Instance);
        foreach (var candidate in candidates)
        {
            // Mangarr refuse les demandes de romans.
            if (candidate.Id.Length == 0 || candidate.Format?.Contains("novel", StringComparison.OrdinalIgnoreCase) == true)
            {
                continue;
            }

            order[candidate] = order.Count;
            var keys = Keys(candidate).ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (groups.Exists(g => g.Items.Exists(i => i.ModuleId == candidate.ModuleId && i.Id == candidate.Id)))
            {
                continue;
            }

            // Une fiche peut relier des groupes jusque-là séparés, par exemple MangaDex qui connaît
            // à la fois l'identifiant AniList et celui de MangaUpdates.
            Group? target = null;
            var added = new Group([candidate], keys);
            foreach (var group in groups.Where(g => g.Keys.Overlaps(keys)).ToList())
            {
                // Deux fiches d'un même fournisseur restent séparées : il les considère lui-même comme distinctes.
                if (group.Items.Exists(i => added.Items.Exists(a => a.ModuleId == i.ModuleId)))
                {
                    continue;
                }

                if (target is null)
                {
                    target = group;
                }
                else
                {
                    groups.Remove(group);
                }

                added = new Group([.. added.Items, .. group.Items], [.. added.Keys, .. group.Keys]);
            }

            if (target is null)
            {
                groups.Add(added);
            }
            else
            {
                target.Items.Clear();
                target.Items.AddRange(added.Items.OrderBy(i => order[i]));
                target.Keys.UnionWith(added.Keys);
            }
        }

        return groups.ConvertAll(ToResult);
    }

    internal static string? SafeUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;

    private static IEnumerable<string> Keys(LookupCandidate c)
    {
        foreach (var (provider, id) in c.ExternalIds ?? [])
        {
            // Comme Mangarr : les fournisseurs se contredisent sur les identifiants MyAnimeList.
            if (!string.IsNullOrEmpty(id) && !provider.Equals("mal", StringComparison.OrdinalIgnoreCase))
            {
                yield return $"{provider}:{id}";
            }
        }

        foreach (var other in c.Also ?? [])
        {
            if (!string.IsNullOrEmpty(other.Provider) && !string.IsNullOrEmpty(other.Id))
            {
                yield return $"{other.Provider}:{other.Id}";
            }
        }

        yield return $"{(string.IsNullOrEmpty(c.Provider) ? $"module{c.ModuleId}" : c.Provider)}:{c.Id}";
    }

    private static MangaResult ToResult(Group group)
    {
        var first = group.Items[0];
        var request = group.Items.Select(i => i.Request).OfType<OpenRequest>().OrderByDescending(r => r.Mine).FirstOrDefault();
        return new MangaResult(
            first.ModuleId,
            first.Id,
            first.Title,
            first.AltTitles?.Take(5).ToList() ?? [],
            group.Items.Select(i => SafeUrl(i.CoverUrl)).FirstOrDefault(u => u is not null),
            group.Items.Select(i => i.Description).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d)),
            first.Year,
            first.Format,
            first.Status,
            first.Genres?.Take(6).ToList() ?? [],
            SafeUrl(first.Url),
            group.Items.Select(i => i.ModuleName ?? i.Provider ?? "?").Distinct().ToList(),
            group.Items.Exists(i => i.ExistingSeriesId > 0),
            request?.Status,
            request?.Mine == true);
    }

    private sealed record Group(List<LookupCandidate> Items, HashSet<string> Keys);
}

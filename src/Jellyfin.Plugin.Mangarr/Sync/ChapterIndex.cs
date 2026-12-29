using System.Globalization;
using Jellyfin.Plugin.Mangarr.Mangarr;

namespace Jellyfin.Plugin.Mangarr.Sync;

/// <summary>Relie les chapitres de Mangarr aux fichiers de Jellyfin par la fin de leur chemin : chaque serveur voit le dossier commun à sa façon.</summary>
public sealed class ChapterIndex
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(1);

    private readonly MangarrClient _client;
    private readonly ILocalLibrary _library;
    private readonly TimeProvider _time;
    private readonly Dictionary<long, DateTimeOffset> _loaded = [];
    private readonly Dictionary<string, long> _chapterByPath = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _endByChapter = [];
    private List<SeriesFolder> _series = [];
    private DateTimeOffset _seriesLoaded = DateTimeOffset.MinValue;

    public ChapterIndex(MangarrClient client, ILocalLibrary library, TimeProvider time)
    {
        _client = client;
        _library = library;
        _time = time;
    }

    public void Clear()
    {
        _loaded.Clear();
        _chapterByPath.Clear();
        _endByChapter.Clear();
        _seriesLoaded = DateTimeOffset.MinValue;
    }

    public async Task<IReadOnlyList<SeriesFolder>> SeriesAsync(CancellationToken ct)
    {
        if (_time.GetUtcNow() - _seriesLoaded < Fresh)
        {
            return _series;
        }

        var listed = await _client.AdminAsync<List<SeriesFolder>>(HttpMethod.Get, "api/v1/series", null, ct).ConfigureAwait(false);
        var all = listed.ToDictionary(s => s.Id);
        // Un titre en plusieurs langues n'apparaît qu'une fois : le dossier des autres éditions se demande à part.
        foreach (var id in listed.SelectMany(s => s.Editions ?? []).Select(e => e.Id).Distinct().Where(id => !all.ContainsKey(id)).ToList())
        {
            all[id] = await _client.AdminAsync<SeriesFolder>(HttpMethod.Get, SeriesPath(id), null, ct).ConfigureAwait(false);
        }

        _series = all.Values.Where(s => !string.IsNullOrWhiteSpace(s.Path)).ToList();
        _seriesLoaded = _time.GetUtcNow();
        return _series;
    }

    /// <summary>Séries dont le dossier contient au moins un de ces livres.</summary>
    public async Task<IReadOnlyList<SeriesFolder>> SeriesOfAsync(IReadOnlyCollection<LocalBook> books, CancellationToken ct)
    {
        var folders = books.Select(b => b.Path[..(b.Path.LastIndexOf('/') + 1)]).Distinct().ToList();
        return (await SeriesAsync(ct).ConfigureAwait(false))
            .Where(s => folders.Exists(f => f.Contains("/" + Normalize(s.Path) + "/", StringComparison.Ordinal))).ToList();
    }

    /// <summary>Chapitres téléchargés d'une série, avec la lecture de tous les comptes et leurs fichiers dans Jellyfin.</summary>
    public async Task<IReadOnlyList<(ChapterDetails Chapter, IReadOnlyList<LocalBook> Books)>> ChaptersAsync(SeriesFolder series, CancellationToken ct)
    {
        var chapters = await _client.AdminAsync<List<ChapterDetails>>(HttpMethod.Get, SeriesPath(series.Id) + "/chapters", null, ct).ConfigureAwait(false);
        _loaded[series.Id] = _time.GetUtcNow();
        var books = _library.Books().ToLookup(b => Name(b.Path), StringComparer.Ordinal);
        var found = new List<(ChapterDetails, IReadOnlyList<LocalBook>)>();
        foreach (var chapter in chapters.Where(c => !string.IsNullOrEmpty(c.File?.RelativePath)))
        {
            var end = "/" + Normalize(series.Path) + "/" + Normalize(chapter.File!.RelativePath);
            var matches = books[Name(end)].Where(b => b.Path.EndsWith(end, StringComparison.Ordinal)).ToList();
            _endByChapter[chapter.Id] = end;
            foreach (var book in matches)
            {
                _chapterByPath[book.Path] = chapter.Id;
            }

            found.Add((chapter, matches));
        }

        return found;
    }

    public async Task<long?> ChapterOfAsync(LocalBook book, CancellationToken ct)
    {
        if (_chapterByPath.TryGetValue(book.Path, out var known))
        {
            return known;
        }

        foreach (var series in await SeriesOfAsync([book], ct).ConfigureAwait(false))
        {
            // Un fichier que Mangarr ne connaît pas ne doit pas relire toute la série à chaque page.
            if (_loaded.TryGetValue(series.Id, out var at) && _time.GetUtcNow() - at < Fresh)
            {
                continue;
            }

            await ChaptersAsync(series, ct).ConfigureAwait(false);
            if (_chapterByPath.TryGetValue(book.Path, out var found))
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Fichiers d'un chapitre déjà rencontré. Vide s'il est inconnu ou absent de Jellyfin.</summary>
    public IReadOnlyList<LocalBook> BooksOf(long chapterId) => _endByChapter.TryGetValue(chapterId, out var end)
        ? _library.Books().Where(b => b.Path.EndsWith(end, StringComparison.Ordinal)).ToList()
        : [];

    /// <summary>Oublie un chapitre que Mangarr ne reconnaît plus.</summary>
    public void Forget(LocalBook book)
    {
        if (_chapterByPath.Remove(book.Path, out var chapter))
        {
            _endByChapter.Remove(chapter);
        }

        _loaded.Clear();
    }

    private static string SeriesPath(long id) => "api/v1/series/" + id.ToString(CultureInfo.InvariantCulture);

    private static string Normalize(string path) => path.Replace('\\', '/').Trim('/');

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}

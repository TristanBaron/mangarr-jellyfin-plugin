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
    private readonly Dictionary<long, (DateTimeOffset At, HashSet<string> Files)> _loaded = [];
    private readonly Dictionary<string, long> _chapterByPath = new(StringComparer.Ordinal);
    private List<SeriesFolder> _series = [];
    private Dictionary<long, string> _roots = [];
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

        // Le dossier racine ne sert qu'à départager deux séries rangées sous le même nom.
        _roots = all.Values.Select(s => s.RootFolderId).Distinct().Count() > 1
            ? (await _client.AdminAsync<List<RootFolder>>(HttpMethod.Get, "api/v1/rootfolders", null, ct).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Path)
            : [];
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
        var chapters = await LoadAsync(series, ct).ConfigureAwait(false);
        var rivals = (await SeriesAsync(ct).ConfigureAwait(false)).Where(s => s.Id != series.Id && (Inside(s.Path, series.Path) || Inside(series.Path, s.Path))).ToList();
        var books = _library.Books().ToLookup(b => Name(b.Path), StringComparer.Ordinal);
        var found = new List<(ChapterDetails, IReadOnlyList<LocalBook>)>();
        foreach (var chapter in chapters)
        {
            var file = Normalize(chapter.File!.RelativePath);
            var end = "/" + Normalize(series.Path) + "/" + file;
            var matches = new List<LocalBook>();
            foreach (var book in books[Name(end)].Where(b => b.Path.EndsWith(end, StringComparison.Ordinal)))
            {
                if (await BelongsAsync(book, file, series, rivals, ct).ConfigureAwait(false))
                {
                    _chapterByPath[book.Path] = chapter.Id;
                    matches.Add(book);
                }
                else if (_chapterByPath.GetValueOrDefault(book.Path) == chapter.Id)
                {
                    _chapterByPath.Remove(book.Path);
                }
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
            if (_loaded.TryGetValue(series.Id, out var loaded) && _time.GetUtcNow() - loaded.At < Fresh)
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
    public IReadOnlyList<LocalBook> BooksOf(long chapterId) =>
        _library.Books().Where(b => _chapterByPath.TryGetValue(b.Path, out var chapter) && chapter == chapterId).ToList();

    /// <summary>Oublie un chapitre que Mangarr ne reconnaît plus.</summary>
    public void Forget(LocalBook book)
    {
        if (_chapterByPath.Remove(book.Path, out var chapter))
        {
            foreach (var path in _chapterByPath.Where(p => p.Value == chapter).Select(p => p.Key).ToList())
            {
                _chapterByPath.Remove(path);
            }
        }

        _loaded.Clear();
        _seriesLoaded = DateTimeOffset.MinValue;
    }

    private async Task<List<ChapterDetails>> LoadAsync(SeriesFolder series, CancellationToken ct)
    {
        var chapters = (await _client.AdminAsync<List<ChapterDetails>>(HttpMethod.Get, SeriesPath(series.Id) + "/chapters", null, ct).ConfigureAwait(false))
            .FindAll(c => !string.IsNullOrEmpty(c.File?.RelativePath));
        _loaded[series.Id] = (_time.GetUtcNow(), chapters.Select(c => Normalize(c.File!.RelativePath)).ToHashSet(StringComparer.Ordinal));
        return chapters;
    }

    /// <summary>
    /// Deux séries peuvent porter les mêmes noms dans deux dossiers racines. Le fichier va à celle dont le chemin complet
    /// ressemble le plus au sien ; à égalité, à la seule qui a ce fichier, sinon à aucune.
    /// </summary>
    private async Task<bool> BelongsAsync(LocalBook book, string file, SeriesFolder series, List<SeriesFolder> rivals, CancellationToken ct)
    {
        var folder = book.Path[..^(file.Length + 1)];
        var own = Common(folder, series);
        foreach (var rival in rivals.Where(r => Inside(folder, r.Path)))
        {
            var other = Common(folder, rival);
            if (other > own)
            {
                return false;
            }

            if (other == own)
            {
                if (!_loaded.TryGetValue(rival.Id, out var loaded) || _time.GetUtcNow() - loaded.At >= Fresh)
                {
                    await LoadAsync(rival, ct).ConfigureAwait(false);
                }

                if (_loaded[rival.Id].Files.Contains(file))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Nombre de dossiers identiques en partant de la fin.</summary>
    private int Common(string folder, SeriesFolder series)
    {
        var mine = Normalize(folder).Split('/').Reverse();
        var theirs = Normalize(_roots.GetValueOrDefault(series.RootFolderId, string.Empty) + "/" + Normalize(series.Path)).Split('/').Reverse();
        return mine.Zip(theirs).TakeWhile(p => p.First == p.Second).Count();
    }

    private static bool Inside(string folder, string end) => ("/" + Normalize(folder)).EndsWith("/" + Normalize(end), StringComparison.Ordinal);

    private static string SeriesPath(long id) => "api/v1/series/" + id.ToString(CultureInfo.InvariantCulture);

    private static string Normalize(string path) => path.Replace('\\', '/').Trim('/');

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}

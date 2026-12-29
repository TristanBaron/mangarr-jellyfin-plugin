using System.Globalization;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Microsoft.Extensions.Logging;

#pragma warning disable CA1031 // Une erreur imprévue est notée puis réessayée : elle ne doit faire perdre aucune lecture.

namespace Jellyfin.Plugin.Mangarr.Sync;

/// <summary>
/// Garde la même progression de lecture dans Jellyfin et dans Mangarr, où écrivent les applications Komga.
/// Mangarr fait référence : ce qui est lu dans Jellyfin lui est envoyé, puis son état est recopié dans Jellyfin.
/// Les méthodes <c>On…</c> notent un changement depuis n'importe quel fil ; <see cref="RunAsync"/> les traite un par un.
/// </summary>
public sealed class ReadingSync
{
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan UsersFresh = TimeSpan.FromMinutes(1);

    // Une application envoie chaque page : on attend une courte pause pour n'écrire que la dernière.
    private static readonly TimeSpan RemotePause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan AddedPause = TimeSpan.FromSeconds(15);

    // Le lecteur de Jellyfin se signale toutes les dix secondes tant qu'il est ouvert.
    private static readonly TimeSpan OpenFor = TimeSpan.FromSeconds(45);

    private readonly AccountService _accounts;
    private readonly AccountStore _store;
    private readonly Func<PluginConfiguration> _configuration;
    private readonly ILocalLibrary _library;
    private readonly ChapterIndex _index;
    private readonly TimeProvider _time;
    private readonly ILogger<ReadingSync> _logger;

    private readonly Lock _lock = new();
    private readonly Dictionary<(Guid User, Guid Book), Opened> _open = [];
    private readonly Dictionary<(Guid User, Guid Book), LocalChange> _local = [];
    private readonly Dictionary<(long User, long Series), RemoteChange> _remote = [];
    private readonly Dictionary<Guid, LocalBook> _added = [];

    // Dernière page connue de Mangarr, seulement pour les chapitres commencés. Lue et écrite par RunAsync seul.
    private readonly Dictionary<(Guid User, Guid Book), int> _pages = [];
    private bool _pagesKnown;
    private DateTimeOffset _addedDue;
    private DateTimeOffset? _fullDue;
    private int _fullTries;
    private (DateTimeOffset At, List<MangarrUser> Users)? _users;

    public ReadingSync(
        MangarrClient client,
        AccountService accounts,
        AccountStore store,
        Func<PluginConfiguration> configuration,
        ILocalLibrary library,
        TimeProvider time,
        ILogger<ReadingSync> logger)
    {
        _accounts = accounts;
        _store = store;
        _configuration = configuration;
        _library = library;
        _index = new ChapterIndex(client, library, time);
        _time = time;
        _logger = logger;
    }

    public bool Enabled => Server.Length > 0;

    /// <summary>Adresse de Mangarr, vide si la synchronisation est coupée ou pas encore réglée.</summary>
    public string Server
    {
        get
        {
            var configuration = _configuration();
            return configuration.SyncReading && MangarrClient.TryParseUrl(configuration.MangarrUrl, out _) && !string.IsNullOrEmpty(_store.ApiKey)
                ? configuration.MangarrUrl
                : string.Empty;
        }
    }

    /// <summary>Change quand le serveur ou les personnes à synchroniser changent.</summary>
    public string Signature() => Enabled
        ? Server + "|" + string.Join(',', Linked().Select(l => $"{l.Value.Id:N}={l.Key}").Order(StringComparer.Ordinal))
        : string.Empty;

    /// <param name="page">Page affichée par le lecteur de Jellyfin, à partir de 1.</param>
    public void OnPage(JellyfinUser user, LocalBook book, int page)
    {
        if (page < 1 || !IsFollowed(user))
        {
            return;
        }

        lock (_lock)
        {
            var key = (user.Id, book.Id);
            var before = _open.GetValueOrDefault(key);
            _open[key] = Turn(before, page) with { At = _time.GetUtcNow() };

            // Ouvrir un chapitre sans tourner de page ne dit rien, et ne doit pas faire perdre la page enregistrée.
            var turned = page > 1 || before is { Page: > 1 };
            if (before?.Page == page && turned)
            {
                return;
            }

            var waiting = _local.GetValueOrDefault(key);
            _local[key] = new LocalChange(user, book, turned ? page : waiting?.Page, turned ? null : waiting?.Read, _time.GetUtcNow(), Tries: turned ? 0 : waiting?.Tries ?? 0);
        }
    }

    /// <summary>
    /// Avec deux pages côte à côte, le lecteur avance de deux en deux. Seule la dernière vue d'un chapitre impair n'avance que d'une page :
    /// un premier pas d'une page est donc accepté, avec ses allers-retours, mais pas un second.
    /// </summary>
    private static Opened Turn(Opened? before, int page)
    {
        if (before is null || before.Page == page)
        {
            return before ?? new Opened(page, default, false);
        }

        if ((page - before.Page) % 2 == 0)
        {
            return new Opened(page, default, true);
        }

        var last = Math.Max(page, before.Page);
        return new Opened(page, default, before.Pair && last - Math.Min(page, before.Page) == 1 && (before.Last ?? last) == last, last);
    }

    /// <summary>Le lecteur s'est fermé. Jellyfin vient d'oublier la page, et parfois de marquer le chapitre « lu » : il faut rétablir l'état.</summary>
    public void OnClosed(JellyfinUser user, LocalBook book)
    {
        if (!IsFollowed(user))
        {
            return;
        }

        lock (_lock)
        {
            var key = (user.Id, book.Id);
            _open.Remove(key, out var opened);
            var waiting = _local.GetValueOrDefault(key);
            // La page déjà envoyée ne l'est pas une seconde fois : la personne a pu continuer ailleurs, lecteur resté ouvert.
            _local[key] = new LocalChange(user, book, waiting?.Page, waiting?.Read, _time.GetUtcNow(), opened is { Pair: true } ? opened.Page : 0, waiting?.Tries ?? 0);
        }
    }

    /// <summary>La personne a marqué elle-même un chapitre lu ou non lu.</summary>
    public void OnMarked(JellyfinUser user, LocalBook book, bool read)
    {
        if (!IsFollowed(user))
        {
            return;
        }

        lock (_lock)
        {
            _local[(user.Id, book.Id)] = new LocalChange(user, book, null, read, _time.GetUtcNow());
        }
    }

    public void OnRemote(long mangarrUserId, long seriesId, IReadOnlyCollection<long> chapterIds)
    {
        lock (_lock)
        {
            var key = (mangarrUserId, seriesId);
            var chapters = _remote.TryGetValue(key, out var waiting) ? waiting.Chapters : [];
            chapters.UnionWith(chapterIds);
            // L'échéance ne recule pas : une lecture continue finit quand même par s'afficher.
            _remote[key] = new RemoteChange(chapters, waiting?.Due ?? _time.GetUtcNow() + RemotePause);
        }
    }

    public void OnAdded(LocalBook book)
    {
        lock (_lock)
        {
            _added[book.Id] = book;
            _addedDue = _time.GetUtcNow() + AddedPause;
        }
    }

    /// <summary>Demande de recopier toute la progression connue de Mangarr.</summary>
    public void RequestFull()
    {
        lock (_lock)
        {
            _fullDue = _time.GetUtcNow();
            _fullTries = 0;
            _users = null;
            // Mangarr est revenu ou un compte a changé : ce qui attend n'a plus de raison d'attendre.
            foreach (var (key, change) in _local.ToList())
            {
                _local[key] = change with { Due = _time.GetUtcNow() };
            }
        }
    }

    /// <summary>Traite ce qui est arrivé à échéance.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        if (!Enabled)
        {
            lock (_lock)
            {
                _open.Clear();
                _local.Clear();
                _remote.Clear();
                _added.Clear();
            }

            return;
        }

        foreach (var change in Due(_local, c => c.Due))
        {
            await SendAsync(change, ct).ConfigureAwait(false);
        }

        foreach (var (key, change) in DuePairs(_remote, c => c.Due))
        {
            try
            {
                await ReceiveAsync(key.User, key.Series, change.Chapters, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Postponed(e);
                RequestFullLater();
            }
        }

        await AddedAsync(ct).ConfigureAwait(false);
        await FullAsync(ct).ConfigureAwait(false);
    }

    // Lire ne doit pas créer de compte. Un lien rompu reste suivi : ses lectures partiront une fois réparé.
    private bool IsFollowed(JellyfinUser user) => Enabled && _configuration().IsAllowed(user.Id) && HasAccount(user);

    private bool HasAccount(JellyfinUser user) => _store.Get(user.Id) is { State: not AccountState.Conflict };

    private Dictionary<long, JellyfinUser> Linked()
    {
        var linked = new Dictionary<long, JellyfinUser>();
        foreach (var user in _library.Users().Where(u => _configuration().IsAllowed(u.Id)))
        {
            if (_store.Get(user.Id) is { State: AccountState.Ready } account)
            {
                linked[account.MangarrUserId] = user;
            }
        }

        return linked;
    }

    /// <summary>Personnes liées dont le compte est toujours le leur : après une réinstallation, Mangarr redonne les mêmes numéros à d'autres.</summary>
    private async Task<Dictionary<long, JellyfinUser>> VerifiedAsync(CancellationToken ct)
    {
        var linked = Linked();
        if (linked.Count == 0)
        {
            return linked;
        }

        List<MangarrUser>? users;
        lock (_lock)
        {
            users = _users is { } known && _time.GetUtcNow() - known.At < UsersFresh ? known.Users : null;
        }

        if (users is null)
        {
            users = await _accounts.UsersAsync(ct).ConfigureAwait(false);
            lock (_lock)
            {
                _users = (_time.GetUtcNow(), users);
            }
        }

        return linked.Where(l => _store.Get(l.Value.Id) is { } account && users.Exists(u => AccountService.IsSame(u, account))).ToDictionary();
    }

    private async Task SendAsync(LocalChange change, CancellationToken ct)
    {
        if (!HasAccount(change.User))
        {
            return; // compte disparu depuis : en renvoyer la lecture en créerait un autre
        }

        try
        {
            if (await _index.ChapterOfAsync(change.Book, ct).ConfigureAwait(false) is not { } chapter)
            {
                return; // pas un manga de Mangarr : Jellyfin garde son fonctionnement habituel
            }

            var path = ChapterPath(chapter);
            if (change.Read is { } read)
            {
                await _accounts.CallAsync<NoContent>(change.User, HttpMethod.Put, path + "/mark", new { read, scope = "chapter" }, ct).ConfigureAwait(false);
                if (change.Closed is null)
                {
                    return; // Jellyfin a déjà le bon état
                }
            }

            var state = await StateAsync(change.User, chapter, ct).ConfigureAwait(false);
            // Avec deux pages côte à côte, le lecteur s'arrête à l'avant-dernière. Avec une seule en tout, il n'y a rien à tourner.
            var finished = change.Closed is { } last && (state.Pages == 1 || (state.Pages > 2 && last == state.Pages - 1));
            if ((finished ? state.Pages : change.Page) is { } page && page <= state.Pages && !IsOutdated(change, page, state))
            {
                var completed = page == state.Pages;
                await _accounts.CallAsync<NoContent>(change.User, HttpMethod.Put, path + "/progress", new { page, completed }, ct).ConfigureAwait(false);
                state = state with { State = state.State.Completed || completed ? new ReadState(true, 0) : new ReadState(false, page) };
            }

            Remember(change.User, change.Book, state.State);
            _library.Save(change.User, change.Book, state.State, change.Page is null && change.Read is null ? null : _time.GetUtcNow().UtcDateTime);
        }
        catch (MangarrException e) when (e.Status >= 500 || e.Status is 401 or 403 or 409)
        {
            // Panne ou compte refusé : tant que le changement attend, la copie ne remet pas l'ancien état dans Jellyfin.
            // Un compte à réparer se voit déjà dans les réglages : inutile de le répéter à chaque essai.
            if (!e.Code.StartsWith("account_", StringComparison.Ordinal))
            {
                Postponed(e);
            }

            SendLater(change);
        }
        catch (MangarrException e)
        {
            if (e.Status == 404)
            {
                _index.Forget(change.Book);
                if (!change.Renumbered)
                {
                    // Une série supprimée puis rajoutée garde ses fichiers, mais ses chapitres changent de numéro.
                    lock (_lock)
                    {
                        _local.TryAdd((change.User.Id, change.Book.Id), change with { Due = _time.GetUtcNow(), Renumbered = true });
                    }

                    return;
                }
            }

            _logger.LogWarning(e, "La lecture de {User} n'a pas pu être envoyée à Mangarr", change.User.Name);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Postponed(e);
            SendLater(change);
        }
    }

    /// <summary>Une page gardée pendant une panne ne remplace pas ce qui a été lu ailleurs depuis. Finir un chapitre compte toujours.</summary>
    private bool IsOutdated(LocalChange change, int page, (ReadState State, int Pages) current) =>
        change.Tries > 0 && _pagesKnown && page < current.Pages && current.State.Page != page
        && current.State.Page != _pages.GetValueOrDefault((change.User.Id, change.Book.Id));

    private void Remember(JellyfinUser user, LocalBook book, ReadState state)
    {
        if (state.Page > 0)
        {
            _pages[(user.Id, book.Id)] = state.Page;
        }
        else
        {
            _pages.Remove((user.Id, book.Id));
        }
    }

    private void SendLater(LocalChange change)
    {
        lock (_lock)
        {
            // Un changement plus récent du même chapitre remplace celui-ci.
            _local.TryAdd((change.User.Id, change.Book.Id), change with { Due = _time.GetUtcNow() + Delay(change.Tries), Tries = change.Tries + 1 });
        }
    }

    private async Task ReceiveAsync(long mangarrUserId, long seriesId, HashSet<long> chapters, CancellationToken ct)
    {
        if (!(await VerifiedAsync(ct).ConfigureAwait(false)).TryGetValue(mangarrUserId, out var user))
        {
            return;
        }

        // Le cas courant, une page tournée dans un chapitre connu, ne relit pas toute la série.
        if (chapters.Count <= 3 && chapters.All(c => _index.BooksOf(c).Count > 0))
        {
            foreach (var chapter in chapters)
            {
                var books = _index.BooksOf(chapter).Where(b => !IsOpen(user, b)).ToList();
                if (books.Count > 0)
                {
                    var state = await StateAsync(user, chapter, ct).ConfigureAwait(false);
                    books.ForEach(b =>
                    {
                        Remember(user, b, state.State);
                        _library.Save(user, b, state.State, _time.GetUtcNow().UtcDateTime);
                    });
                }
            }

            return;
        }

        if ((await _index.SeriesAsync(ct).ConfigureAwait(false)).FirstOrDefault(s => s.Id == seriesId) is { } series)
        {
            await CopyAsync(series, new Dictionary<long, JellyfinUser> { [mangarrUserId] = user }, chapters, ct).ConfigureAwait(false);
        }
    }

    private async Task AddedAsync(CancellationToken ct)
    {
        List<LocalBook> books;
        lock (_lock)
        {
            if (_added.Count == 0 || _addedDue > _time.GetUtcNow())
            {
                return;
            }

            books = [.. _added.Values];
            _added.Clear();
        }

        try
        {
            var linked = await VerifiedAsync(ct).ConfigureAwait(false);
            foreach (var series in linked.Count == 0 ? [] : await _index.SeriesOfAsync(books, ct).ConfigureAwait(false))
            {
                await CopyAsync(series, linked, null, ct).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Postponed(e);
            RequestFullLater();
        }
    }

    private async Task FullAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            // Ce qui attend d'être envoyé n'est pas recopié (voir IsOpen).
            if (_fullDue is null || _fullDue > _time.GetUtcNow())
            {
                return;
            }

            _fullDue = null;
        }

        try
        {
            var linked = await VerifiedAsync(ct).ConfigureAwait(false);
            if (linked.Count == 0)
            {
                return;
            }

            _index.Clear();
            _pagesKnown = false;
            var filled = linked.Values.Where(IsFresh).Select(u => u.Id).ToHashSet();
            var series = await _index.SeriesOfAsync(_library.Books(), ct).ConfigureAwait(false);
            foreach (var one in series)
            {
                filled.ExceptWith(await CopyAsync(one, linked, null, ct).ConfigureAwait(false));
            }

            foreach (var user in filled)
            {
                _store.SetFilled(user);
            }

            _fullTries = 0;
            _pagesKnown = true;
            _logger.LogInformation("Progression de lecture synchronisée avec Mangarr : {Series} séries, {Users} personnes", series.Count, linked.Count);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Postponed(e);
            RequestFullLater();
        }
    }

    private bool IsFresh(JellyfinUser user) => _store.Get(user.Id)?.Fresh == true;

    /// <summary>
    /// Recopie dans Jellyfin l'état des chapitres d'une série, ou de quelques-uns seulement.
    /// Un compte tout neuf reçoit d'abord ce que la personne a lu dans Jellyfin.
    /// </summary>
    /// <returns>Personnes dont une partie de la lecture n'a pas pu être envoyée à leur compte tout neuf.</returns>
    private async Task<HashSet<Guid>> CopyAsync(SeriesFolder series, Dictionary<long, JellyfinUser> users, HashSet<long>? only, CancellationToken ct)
    {
        var unsent = new HashSet<Guid>();
        var fresh = only is null ? users.Values.Where(IsFresh).Select(u => u.Id).ToHashSet() : [];
        foreach (var (chapter, books) in await _index.ChaptersAsync(series, ct).ConfigureAwait(false))
        {
            if (only?.Contains(chapter.Id) == false)
            {
                continue;
            }

            foreach (var (id, user) in books.Count == 0 ? [] : users)
            {
                var read = chapter.ReadBy?.Find(r => r.UserId == id);
                var state = read is null ? ReadState.Unread : new ReadState(read.Completed, read.Page);
                if (read is null && fresh.Contains(user.Id) && LocalState(user, books, chapter.File!.PageCount) is { } local)
                {
                    if (books.Any(b => IsOpen(user, b)) || !await FillAsync(user, chapter.Id, local, ct).ConfigureAwait(false))
                    {
                        unsent.Add(user.Id);
                        continue;
                    }

                    state = local;
                }

                foreach (var book in books.Where(b => !IsOpen(user, b)))
                {
                    Remember(user, book, state);
                    _library.Save(user, book, state, read?.ReadAt?.UtcDateTime ?? (only is null ? null : _time.GetUtcNow().UtcDateTime));
                }
            }
        }

        return unsent;
    }

    /// <summary>Ce que la personne a lu de ce chapitre dans Jellyfin, ou null. Une page hors du chapitre ne veut rien dire.</summary>
    private ReadState? LocalState(JellyfinUser user, IReadOnlyList<LocalBook> books, int pages) => books
        .Select(b => _library.State(user, b))
        .Where(s => s.Completed || (s.Page > 0 && s.Page < pages))
        .OrderByDescending(s => s.Completed).ThenByDescending(s => s.Page).FirstOrDefault();

    private async Task<bool> FillAsync(JellyfinUser user, long chapter, ReadState state, CancellationToken ct)
    {
        try
        {
            await (state.Completed
                ? _accounts.CallAsync<NoContent>(user, HttpMethod.Put, ChapterPath(chapter) + "/mark", new { read = true, scope = "chapter" }, ct)
                : _accounts.CallAsync<NoContent>(user, HttpMethod.Put, ChapterPath(chapter) + "/progress", new { page = state.Page, completed = false }, ct)).ConfigureAwait(false);
            return true;
        }
        catch (MangarrException e)
        {
            Postponed(e);
            return false;
        }
    }

    private async Task<(ReadState State, int Pages)> StateAsync(JellyfinUser user, long chapter, CancellationToken ct)
    {
        var read = await _accounts.CallAsync<ChapterReading>(user, HttpMethod.Get, ChapterPath(chapter), null, ct).ConfigureAwait(false);
        return (new ReadState(read.Progress?.Completed == true, read.Progress?.Page ?? 0), read.Pages?.Count ?? 0);
    }

    /// <summary>La personne lit ce chapitre dans Jellyfin, ou ce qu'elle y a lu attend d'être envoyé.</summary>
    private bool IsOpen(JellyfinUser user, LocalBook book)
    {
        lock (_lock)
        {
            var key = (user.Id, book.Id);
            return _local.ContainsKey(key) || (_open.TryGetValue(key, out var opened) && _time.GetUtcNow() - opened.At < OpenFor);
        }
    }

    // Une erreur imprévue, comme une base de Jellyfin verrouillée, garde son détail dans le journal.
    private void Postponed(Exception e) => _logger.LogWarning(e is MangarrException ? null : e, "Synchronisation de lecture reportée : {Reason}", e.Message);

    /// <summary>Attente avant un nouvel essai, de plus en plus longue.</summary>
    private static TimeSpan Delay(int tries) => TimeSpan.FromTicks(Math.Min(Retry.Ticks << Math.Min(tries, 10), LongestRetry.Ticks));

    private void RequestFullLater()
    {
        lock (_lock)
        {
            _fullDue ??= _time.GetUtcNow() + Delay(_fullTries++);
        }
    }

    private List<TValue> Due<TKey, TValue>(Dictionary<TKey, TValue> source, Func<TValue, DateTimeOffset> due)
        where TKey : notnull => DuePairs(source, due).ConvertAll(p => p.Value);

    private List<KeyValuePair<TKey, TValue>> DuePairs<TKey, TValue>(Dictionary<TKey, TValue> source, Func<TValue, DateTimeOffset> due)
        where TKey : notnull
    {
        lock (_lock)
        {
            var ready = source.Where(p => due(p.Value) <= _time.GetUtcNow()).ToList();
            ready.ForEach(p => source.Remove(p.Key));
            return ready;
        }
    }

    private static string ChapterPath(long chapter) => "api/v1/read/chapters/" + chapter.ToString(CultureInfo.InvariantCulture);

    /// <param name="Pair">Les pages défilent deux par deux : le lecteur en affiche deux côte à côte.</param>
    /// <param name="Last">Dernière vue, atteinte par un pas d'une seule page.</param>
    private sealed record Opened(int Page, DateTimeOffset At, bool Pair, int? Last = null);

    /// <param name="Page">Page à envoyer.</param>
    /// <param name="Read">Choix de la personne : lu ou non lu.</param>
    /// <param name="Closed">Le lecteur est fermé, sur cette page s'il en affichait deux côte à côte, sinon 0.</param>
    /// <param name="Tries">Nombre d'envois refusés.</param>
    /// <param name="Renumbered">Déjà renvoyé une fois après un chapitre introuvable.</param>
    private sealed record LocalChange(JellyfinUser User, LocalBook Book, int? Page, bool? Read, DateTimeOffset Due, int? Closed = null, int Tries = 0, bool Renumbered = false);

    private sealed record RemoteChange(HashSet<long> Chapters, DateTimeOffset Due);
}

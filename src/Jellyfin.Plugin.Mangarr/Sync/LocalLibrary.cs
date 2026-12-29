using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Mangarr.Accounts;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Mangarr.Sync;

/// <summary>Un chapitre dans une bibliothèque de Jellyfin. Le chemin utilise toujours « / ».</summary>
public sealed record LocalBook(Guid Id, string Path);

/// <param name="Page">Page où la personne s'est arrêtée, à partir de 1. 0 : pas commencé.</param>
public sealed record ReadState(bool Completed, int Page)
{
    public static readonly ReadState Unread = new(false, 0);
}

/// <summary>Ce que la synchronisation lit et écrit dans Jellyfin.</summary>
public interface ILocalLibrary
{
    IEnumerable<JellyfinUser> Users();

    IReadOnlyList<LocalBook> Books();

    ReadState State(JellyfinUser user, LocalBook book);

    /// <param name="readAt">Date de lecture, ou null si elle est inconnue.</param>
    void Save(JellyfinUser user, LocalBook book, ReadState state, DateTime? readAt);
}

public sealed class LocalLibrary : ILocalLibrary
{
    /// <summary>Le lecteur de Jellyfin donne la page, à partir de 0, à la place d'une durée en millisecondes.</summary>
    public const long TicksPerPage = 10_000;

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IUserDataManager _userData;
    private readonly Lock _lock = new();
    private IReadOnlyList<LocalBook>? _books;
    private int _version;

    public LocalLibrary(ILibraryManager library, IUserManager users, IUserDataManager userData)
    {
        _library = library;
        _users = users;
        _userData = userData;
    }

    /// <summary>Le livre, s'il s'agit d'un chapitre au format de Mangarr. Les EPUB et les PDF comptent autrement leur position.</summary>
    public static LocalBook? ToBook(BaseItem? item) =>
        item is Book { Path: { } path } && path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase)
            ? new LocalBook(item.Id, path.Replace('\\', '/'))
            : null;

    public void Forget()
    {
        lock (_lock)
        {
            _books = null;
            _version++;
        }
    }

    public IEnumerable<JellyfinUser> Users() => _users.GetUsers().Select(u => new JellyfinUser(u.Id, u.Username));

    public IReadOnlyList<LocalBook> Books()
    {
        int version;
        lock (_lock)
        {
            if (_books is { } known)
            {
                return known;
            }

            version = _version;
        }

        var books = _library
            .GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Book], Recursive = true })
            .Select(ToBook).OfType<LocalBook>().ToList();
        lock (_lock)
        {
            // Un livre ajouté pendant la requête peut manquer : la liste sert cette fois, sans être gardée.
            if (version == _version)
            {
                _books = books;
            }
        }

        return books;
    }

    public ReadState State(JellyfinUser user, LocalBook book)
    {
        if (_users.GetUserById(user.Id) is not { } target || _library.GetItemById(book.Id) is not { } item
            || _userData.GetUserData(target, item) is not { } data)
        {
            return ReadState.Unread;
        }

        return data.Played ? new ReadState(true, 0)
            : data.PlaybackPositionTicks > 0 ? new ReadState(false, (int)Math.Min(data.PlaybackPositionTicks / TicksPerPage + 1, int.MaxValue))
            : ReadState.Unread;
    }

    public void Save(JellyfinUser user, LocalBook book, ReadState state, DateTime? readAt)
    {
        if (_users.GetUserById(user.Id) is not { } target || _library.GetItemById(book.Id) is not { } item
            || _userData.GetUserData(target, item) is not { } data)
        {
            return;
        }

        var position = state.Completed ? 0 : Math.Max(state.Page - 1, 0) * TicksPerPage;
        if (data.Played == state.Completed && data.PlaybackPositionTicks == position)
        {
            return;
        }

        data.Played = state.Completed;
        data.PlaybackPositionTicks = position;
        if (state == ReadState.Unread)
        {
            data.PlayCount = 0;
            data.LastPlayedDate = null;
        }
        else
        {
            data.PlayCount = Math.Max(data.PlayCount, 1);
            data.LastPlayedDate = readAt ?? data.LastPlayedDate;
        }

        // « Import » distingue ces écritures des actions de la personne.
        _userData.SaveUserData(target, item, data, UserDataSaveReason.Import, CancellationToken.None);
    }
}

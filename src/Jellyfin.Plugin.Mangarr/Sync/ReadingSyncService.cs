using System.Text.Json;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Mangarr;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mangarr.Sync;

/// <summary>Écoute les deux serveurs et fait tourner <see cref="ReadingSync"/>.</summary>
public sealed class ReadingSyncService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan CheckAccounts = TimeSpan.FromSeconds(10);

    // Laisse Jellyfin finir de démarrer avant la première copie.
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Reconnect = TimeSpan.FromSeconds(15);

    // Mangarr envoie un signe de vie toutes les 25 secondes.
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(70);

    private readonly ReadingSync _sync;
    private readonly LocalLibrary _library;
    private readonly MangarrClient _client;
    private readonly ISessionManager _sessions;
    private readonly IUserDataManager _userData;
    private readonly ILibraryManager _items;
    private readonly IUserManager _users;
    private readonly ILogger<ReadingSyncService> _logger;

    public ReadingSyncService(
        ReadingSync sync,
        LocalLibrary library,
        MangarrClient client,
        ISessionManager sessions,
        IUserDataManager userData,
        ILibraryManager items,
        IUserManager users,
        ILogger<ReadingSyncService> logger)
    {
        _sync = sync;
        _library = library;
        _client = client;
        _sessions = sessions;
        _userData = userData;
        _items = items;
        _users = users;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _sessions.PlaybackProgress += OnProgress;
        _sessions.PlaybackStopped += OnStopped;
        _userData.UserDataSaved += OnUserData;
        _items.ItemAdded += OnItemAdded;
        _items.ItemRemoved += OnItemRemoved;
        try
        {
            await Task.Delay(StartDelay, stoppingToken).ConfigureAwait(false);
            await Task.WhenAll(WorkAsync(stoppingToken), ListenAsync(stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Arrêt de Jellyfin.
        }
        finally
        {
            _sessions.PlaybackProgress -= OnProgress;
            _sessions.PlaybackStopped -= OnStopped;
            _userData.UserDataSaved -= OnUserData;
            _items.ItemAdded -= OnItemAdded;
            _items.ItemRemoved -= OnItemRemoved;
        }
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        var signature = string.Empty;
        var next = DateTime.MinValue;
        while (true)
        {
            try
            {
                if (DateTime.UtcNow >= next)
                {
                    next = DateTime.UtcNow + CheckAccounts;
                    var current = _sync.Signature();
                    if (current != signature)
                    {
                        signature = current;
                        _sync.RequestFull();
                    }
                }

                await _sync.RunAsync(ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Une erreur imprévue ne doit arrêter ni la synchronisation ni Jellyfin.
            catch (Exception e) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                _logger.LogError(e, "Erreur pendant la synchronisation de lecture");
                await Task.Delay(Reconnect, ct).ConfigureAwait(false);
            }

            await Task.Delay(Tick, ct).ConfigureAwait(false);
        }
    }

    internal async Task ListenAsync(CancellationToken ct)
    {
        while (true)
        {
            try
            {
                if (_sync.Enabled)
                {
                    await ListenOnceAsync(ct).ConfigureAwait(false);
                }
            }
#pragma warning disable CA1031 // Une erreur imprévue ne doit pas arrêter l'écoute jusqu'au redémarrage de Jellyfin.
            catch (Exception e) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                var expected = e is MangarrException or HttpRequestException or OperationCanceledException or IOException;
                _logger.Log(expected ? LogLevel.Debug : LogLevel.Error, e, "Connexion aux événements de Mangarr interrompue");
            }

            await Task.Delay(Reconnect, ct).ConfigureAwait(false);
        }
    }

    private async Task ListenOnceAsync(CancellationToken ct)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watchdog.CancelAfter(Silence);
        var server = _sync.Server;
        using var response = await _client.EventsAsync(watchdog.Token).ConfigureAwait(false);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(watchdog.Token).ConfigureAwait(false));

        // Rattrape ce qui s'est passé pendant la coupure.
        _sync.RequestFull();
        while (await reader.ReadLineAsync(watchdog.Token).ConfigureAwait(false) is { } line)
        {
            watchdog.CancelAfter(Silence);
            if (_sync.Server != server)
            {
                return; // réglages changés : la prochaine connexion les utilisera
            }

            if (line.StartsWith("event: resync", StringComparison.Ordinal))
            {
                _sync.RequestFull();
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal) && Parse(line[6..]) is { Type: "reading.progress", Payload.ChapterIds: { } chapters } e)
            {
                _sync.OnRemote(e.Payload.UserId, e.SeriesId, chapters);
            }
        }
    }

    private static MangarrEvent? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<MangarrEvent>(json, MangarrClient.Json);
        }
        catch (JsonException)
        {
            return null; // un autre type d'événement
        }
    }

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        // Entre deux signes du lecteur, Jellyfin fait avancer seul la position comme pour une vidéo.
        if (e.IsAutomated || LocalLibrary.ToBook(e.Item) is not { } book || e.PlaybackPositionTicks is not { } ticks)
        {
            return;
        }

        var page = ticks / LocalLibrary.TicksPerPage + 1;
        foreach (var user in e.Users)
        {
            _sync.OnPage(new JellyfinUser(user.Id, user.Username), book, (int)Math.Min(page, int.MaxValue));
        }
    }

    private void OnStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (LocalLibrary.ToBook(e.Item) is not { } book)
        {
            return;
        }

        foreach (var user in e.Users)
        {
            _sync.OnClosed(new JellyfinUser(user.Id, user.Username), book);
        }
    }

    private void OnUserData(object? sender, UserDataSaveEventArgs e)
    {
        if (e.SaveReason == UserDataSaveReason.TogglePlayed && LocalLibrary.ToBook(e.Item) is { } book && _users.GetUserById(e.UserId) is { } user)
        {
            _sync.OnMarked(new JellyfinUser(user.Id, user.Username), book, e.UserData.Played);
        }
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        if (LocalLibrary.ToBook(e.Item) is { } book)
        {
            _library.Forget();
            _sync.OnAdded(book);
        }
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (LocalLibrary.ToBook(e.Item) is not null)
        {
            _library.Forget();
        }
    }
}

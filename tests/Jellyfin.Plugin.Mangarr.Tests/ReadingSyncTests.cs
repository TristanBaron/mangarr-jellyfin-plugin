using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Jellyfin.Plugin.Mangarr.Sync;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mangarr.Tests;

public sealed class ReadingSyncTests : IAsyncLifetime
{
    private static readonly JellyfinUser Tom = new(Guid.NewGuid(), "tom");
    private static readonly JellyfinUser Lea = new(Guid.NewGuid(), "lea");
    private static readonly LocalBook One = new(Guid.NewGuid(), "/media/mangas/Titre/Titre - 1.cbz");
    private static readonly LocalBook Two = new(Guid.NewGuid(), "/media/mangas/Titre/Titre - 2.cbz");
    private static readonly LocalBook Stranger = new(Guid.NewGuid(), "/media/mangas/Autre/Autre - 1.cbz");

    private readonly string _file = Path.Combine(Path.GetTempPath(), "mangarr-tests", Guid.NewGuid() + ".json");
    private readonly PluginConfiguration _configuration = new() { GroupId = 2, AllowedUserIds = [Tom.Id] };
    private readonly Clock _time = new();
    private readonly Library _library = new();
    private FakeMangarr _fake = null!;
    private MangarrClient _client = null!;
    private AccountStore _store = null!;
    private AccountService _accounts = null!;
    private ReadingSync _sync = null!;

    private long TomId => _fake.Users.Find(u => u.Name == "tom")!.Id;

    public async Task InitializeAsync()
    {
        _fake = await FakeMangarr.StartAsync();
        _configuration.MangarrUrl = _fake.Url;
        _store = new AccountStore(_file);
        _store.SetApiKey(FakeMangarr.ApiKey);
        _client = new MangarrClient(() => _configuration, _store);
        _accounts = new AccountService(_client, _store, () => _configuration, NullLogger<AccountService>.Instance);
        _sync = new ReadingSync(_client, _accounts, _store, () => _configuration, _library, _time, NullLogger<ReadingSync>.Instance);
        await LinkAsync(Tom);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _fake.DisposeAsync();
        File.Delete(_file);
    }

    [Fact]
    public async Task UnePageLueDansJellyfinArriveDansMangarrPuisEstRetablie()
    {
        _sync.OnPage(Tom, One, 1);
        _sync.OnPage(Tom, One, 4);
        await _sync.RunAsync(default);
        _library.States[(Tom.Id, One.Id)] = new ReadState(true, 0); // ce que fait Jellyfin à la fermeture
        _sync.OnClosed(Tom, One);
        await _sync.RunAsync(default);

        Assert.Equal((4, false), _fake.Reads[("tom", 1)]);
        Assert.Equal(new ReadState(false, 4), _library.States[(Tom.Id, One.Id)]);
        Assert.Single(_fake.ReadCalls, c => c.StartsWith("PUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OuvrirSansTournerDePageNeChangeRien()
    {
        _fake.Reads[("tom", 1)] = (6, false);

        _sync.OnPage(Tom, One, 1);
        _sync.OnClosed(Tom, One);
        await _sync.RunAsync(default);

        Assert.Equal((6, false), _fake.Reads[("tom", 1)]);
        Assert.Equal(new ReadState(false, 6), _library.States[(Tom.Id, One.Id)]);

        _sync.OnPage(Tom, Two, 1);
        _sync.OnClosed(Tom, Two);
        await _sync.RunAsync(default);

        Assert.Equal(ReadState.Unread, _library.States[(Tom.Id, Two.Id)]);
        Assert.False(_fake.Reads.ContainsKey(("tom", 2)));
    }

    [Fact]
    public async Task RevenirALaPremierePageEstEnvoye()
    {
        _sync.OnPage(Tom, One, 3);
        await _sync.RunAsync(default);
        _sync.OnPage(Tom, One, 1);
        await _sync.RunAsync(default);

        Assert.Equal((1, false), _fake.Reads[("tom", 1)]);
    }

    [Theory]
    [InlineData(9, 10, true)]
    [InlineData(7, 9, true)] // deux pages côte à côte
    [InlineData(8, 9, false)] // une seule page affichée
    [InlineData(9, 9, false)] // chapitre rouvert là où il en était
    [InlineData(6, 8, false)]
    public async Task LaFinDuChapitreLeTermine(int before, int last, bool completed)
    {
        _sync.OnPage(Tom, One, before);
        _sync.OnPage(Tom, One, last);
        _sync.OnPage(Tom, One, last); // signe régulier du lecteur
        _sync.OnClosed(Tom, One);
        await _sync.RunAsync(default);

        Assert.Equal(completed, _fake.Reads[("tom", 1)].Completed);
        Assert.Equal(completed ? new ReadState(true, 0) : new ReadState(false, last), _library.States[(Tom.Id, One.Id)]);
    }

    [Theory]
    [InlineData(true, 7, 9, 10)] // deux pages côte à côte : la dernière vue n'avance que d'une page
    [InlineData(true, 7, 9, 10, 9, 10)] // retour en arrière, puis de nouveau la fin
    [InlineData(false, 8, 9, 10)] // une seule page affichée
    [InlineData(false, 5, 7, 8, 9, 10)] // passage à une seule page affichée
    public async Task LaFinDUnChapitreImpairLeTermineAussiEnDoublePage(bool completed, params int[] turned)
    {
        _fake.Pages = 11;

        foreach (var page in turned)
        {
            _sync.OnPage(Tom, One, page);
            _sync.OnPage(Tom, One, page); // signe régulier du lecteur
        }

        _sync.OnClosed(Tom, One);
        await _sync.RunAsync(default);

        Assert.Equal(completed, _fake.Reads[("tom", 1)].Completed);
    }

    [Fact]
    public async Task UnChapitreDUneSeulePageEstTermineALaFermeture()
    {
        _fake.Pages = 1;

        _sync.OnPage(Tom, One, 1); // aucune page à tourner
        _sync.OnClosed(Tom, One);
        await _sync.RunAsync(default);

        Assert.Equal((1, true), _fake.Reads[("tom", 1)]);
        Assert.Equal(new ReadState(true, 0), _library.States[(Tom.Id, One.Id)]);
    }

    [Fact]
    public async Task UnChapitreTermineLeResteQuandOnLeRelit()
    {
        _fake.Reads[("tom", 1)] = (10, true);

        _sync.OnPage(Tom, One, 5);
        _sync.OnClosed(Tom, One);
        await _sync.RunAsync(default);

        Assert.True(_fake.Reads[("tom", 1)].Completed);
        Assert.Equal(new ReadState(true, 0), _library.States[(Tom.Id, One.Id)]);
    }

    [Fact]
    public async Task UneLectureDansUneApplicationArriveDansJellyfin()
    {
        _fake.Reads[("tom", 1)] = (7, false);
        _sync.OnRemote(TomId, 42, [1]);
        await _sync.RunAsync(default);
        Assert.Empty(_library.States); // courte attente, pour ne pas écrire chaque page

        await LaterAsync(3);
        Assert.Equal(new ReadState(false, 7), Assert.Single(_library.States).Value);

        // La page suivante ne relit pas toute la série.
        _fake.ReadCalls.Clear();
        _fake.Reads[("tom", 1)] = (8, false);
        _sync.OnRemote(TomId, 42, [1]);
        await LaterAsync(3);
        Assert.Equal(new ReadState(false, 8), _library.States[(Tom.Id, One.Id)]);
        Assert.Equal(["GET /api/v1/read/chapters/1"], _fake.ReadCalls);
    }

    [Fact]
    public async Task LApplicationNInterromptPasUneLectureOuverteDansJellyfin()
    {
        _sync.OnPage(Tom, One, 5);
        await _sync.RunAsync(default);
        _library.States.Clear();

        _fake.Reads[("tom", 1)] = (9, false);
        _sync.OnRemote(TomId, 42, [1]);
        await LaterAsync(3);
        Assert.Empty(_library.States);

        // À la fermeture, la lecture la plus récente gagne.
        _sync.OnClosed(Tom, One);
        await _sync.RunAsync(default);
        Assert.Equal((9, false), _fake.Reads[("tom", 1)]);
        Assert.Equal(new ReadState(false, 9), _library.States[(Tom.Id, One.Id)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MarquerLuOuNonLuEstEnvoye(bool read)
    {
        _fake.Reads[("tom", 1)] = (3, !read);

        _sync.OnMarked(Tom, One, read);
        await _sync.RunAsync(default);

        Assert.Equal(read, _fake.Reads.ContainsKey(("tom", 1)));
    }

    [Fact]
    public async Task LaPremiereCopiePartDeMangarr()
    {
        _library.States[(Tom.Id, Two.Id)] = new ReadState(true, 0); // seulement ouvert dans Jellyfin
        _library.States[(Tom.Id, Stranger.Id)] = new ReadState(true, 0);
        _library.States[(Lea.Id, Two.Id)] = new ReadState(true, 0);
        _fake.Reads[("tom", 1)] = (10, true);

        _sync.RequestFull();
        await _sync.RunAsync(default);

        Assert.Equal(new ReadState(true, 0), _library.States[(Tom.Id, One.Id)] with { Page = 0 });
        Assert.Equal(ReadState.Unread, _library.States[(Tom.Id, Two.Id)]);
        Assert.True(_library.States[(Tom.Id, Stranger.Id)].Completed); // inconnu de Mangarr
        Assert.True(_library.States[(Lea.Id, Two.Id)].Completed); // pas autorisée
        Assert.DoesNotContain("GET /api/v1/series/50/chapters", _fake.ReadCalls);
    }

    [Fact]
    public async Task UnePanneDeMangarrNePerdPasLaLecture()
    {
        _fake.Down = true;
        _sync.OnPage(Tom, One, 5);
        _sync.RequestFull();
        await _sync.RunAsync(default);
        Assert.Empty(_library.States); // la copie complète attend que la page soit envoyée

        _fake.Down = false;
        await LaterAsync(31);
        Assert.Equal((5, false), _fake.Reads[("tom", 1)]);
        Assert.Equal(new ReadState(false, 5), _library.States[(Tom.Id, One.Id)]);
    }

    [Fact]
    public async Task UnNouveauFichierPrendLEtatConnu()
    {
        _fake.Reads[("tom", 2)] = (0, true);

        _sync.OnAdded(Two);
        await LaterAsync(16);

        Assert.True(_library.States[(Tom.Id, Two.Id)].Completed);
    }

    [Fact]
    public async Task UnMangaInconnuOuUnePersonneNonAutoriseeNeSontPasTouches()
    {
        _sync.OnPage(Tom, Stranger, 5);
        _sync.OnClosed(Tom, Stranger);
        _sync.OnPage(Lea, One, 5);
        _sync.OnClosed(Lea, One);
        await _sync.RunAsync(default);

        Assert.Empty(_library.States);
        Assert.Empty(_fake.Reads);
        Assert.DoesNotContain(_fake.Users, u => u.Name == "lea");
    }

    [Fact]
    public async Task CoupeeElleNeFaitRien()
    {
        _configuration.SyncReading = false;
        _sync.OnPage(Tom, One, 5);
        _sync.RequestFull();
        await _sync.RunAsync(default);

        Assert.Empty(_library.States);
        Assert.Empty(_fake.ReadCalls);
        Assert.Equal(string.Empty, _sync.Signature());
    }

    [Fact]
    public async Task LireSansCompteMangarrNeCreePasDeCompte()
    {
        _configuration.AllowedUserIds = [Tom.Id, Lea.Id];
        _library.States[(Lea.Id, Two.Id)] = new ReadState(true, 0);
        var signature = _sync.Signature();

        _sync.OnPage(Lea, One, 5);
        _sync.OnClosed(Lea, One);
        _sync.OnMarked(Lea, Two, true);
        await _sync.RunAsync(default);

        Assert.DoesNotContain(_fake.Users, u => u.Name == "lea");
        Assert.Equal(signature, _sync.Signature());
        Assert.True(_library.States[(Lea.Id, Two.Id)].Completed);
    }

    [Fact]
    public async Task UnCompteToutNeufRecoitLaLectureDeJellyfin()
    {
        _configuration.AllowedUserIds = [Tom.Id, Lea.Id];
        _library.States[(Lea.Id, One.Id)] = new ReadState(false, 4);
        _library.States[(Lea.Id, Two.Id)] = new ReadState(true, 0);
        await _accounts.VerifiedAsync(Lea, default); // première visite de l'accueil

        _sync.RequestFull();
        await _sync.RunAsync(default);

        Assert.Equal((4, false), _fake.Reads[("lea", 1)]);
        Assert.True(_fake.Reads[("lea", 2)].Completed);
        Assert.Equal(new ReadState(false, 4), _library.States[(Lea.Id, One.Id)]);
        Assert.True(_library.States[(Lea.Id, Two.Id)].Completed);

        // Ensuite, Mangarr fait référence comme pour les autres comptes.
        _fake.Reads.Remove(("lea", 2));
        _sync.RequestFull();
        await _sync.RunAsync(default);
        Assert.Equal(ReadState.Unread, _library.States[(Lea.Id, Two.Id)]);
    }

    [Fact]
    public async Task UnCompteToutNeufGardeCeQuiNEstPasEncoreEnvoye()
    {
        _configuration.AllowedUserIds = [Tom.Id, Lea.Id];
        _library.States[(Lea.Id, One.Id)] = new ReadState(true, 0);
        _library.States[(Lea.Id, Two.Id)] = new ReadState(true, 0);
        await _accounts.VerifiedAsync(Lea, default);
        _fake.DamagedChapter = 1;

        _sync.RequestFull();
        await _sync.RunAsync(default);
        Assert.True(_library.States[(Lea.Id, One.Id)].Completed);
        Assert.True(_fake.Reads[("lea", 2)].Completed);

        _fake.DamagedChapter = 0;
        _sync.RequestFull();
        await _sync.RunAsync(default);
        Assert.True(_fake.Reads[("lea", 1)].Completed);
    }

    [Fact]
    public async Task LeCompteDeQuelquUnDAutreNEstPasRecopie()
    {
        _library.States[(Tom.Id, Two.Id)] = new ReadState(true, 0);
        var index = _fake.Users.FindIndex(u => u.Name == "tom");
        _fake.Users[index] = _fake.Users[index] with { Name = "inconnu" }; // Mangarr réinstallé, numéro réattribué
        _fake.Reads[("inconnu", 1)] = (0, true);

        _sync.RequestFull();
        _sync.OnRemote(_fake.Users[index].Id, 42, [1]);
        _sync.OnAdded(One);
        await LaterAsync(20);

        Assert.True(_library.States[(Tom.Id, Two.Id)].Completed);
        Assert.False(_library.States.ContainsKey((Tom.Id, One.Id)));
    }

    [Fact]
    public async Task UnLienRompuNePerdPasLaLecture()
    {
        var index = _fake.Users.FindIndex(u => u.Name == "tom");
        _fake.Users[index] = _fake.Users[index] with { Password = "change" };
        _library.States[(Tom.Id, One.Id)] = new ReadState(true, 0);
        _library.States[(Tom.Id, Two.Id)] = new ReadState(true, 0);
        _sync.OnMarked(Tom, One, true);
        await _sync.RunAsync(default);
        _sync.OnMarked(Tom, Two, true); // le lien est maintenant connu comme rompu
        await _sync.RunAsync(default);

        await _accounts.RepairAsync(Tom, default);
        _sync.RequestFull();
        await _sync.RunAsync(default);

        Assert.True(_fake.Reads[("tom", 1)].Completed);
        Assert.True(_fake.Reads[("tom", 2)].Completed);
        Assert.True(_library.States[(Tom.Id, One.Id)].Completed);
        Assert.True(_library.States[(Tom.Id, Two.Id)].Completed);
    }

    [Fact]
    public async Task UnCompteDesactiveNePerdPasLaLecture()
    {
        _fake.Disabled.Add("tom");
        _library.States[(Tom.Id, One.Id)] = new ReadState(true, 0);
        _sync.OnMarked(Tom, One, true);
        _sync.RequestFull();
        await _sync.RunAsync(default);
        Assert.True(_library.States[(Tom.Id, One.Id)].Completed);

        _fake.Disabled.Clear();
        await LaterAsync(31);
        Assert.True(_fake.Reads[("tom", 1)].Completed);
    }

    [Fact]
    public async Task UnChapitreAbimeNeBloquePasLesAutres()
    {
        _fake.DamagedChapter = 1;
        _fake.Reads[("tom", 2)] = (7, false);
        _library.States[(Tom.Id, One.Id)] = new ReadState(true, 0);
        _sync.OnMarked(Tom, One, true);
        _sync.RequestFull();
        await _sync.RunAsync(default);

        Assert.Equal(new ReadState(false, 7), _library.States[(Tom.Id, Two.Id)]);
        Assert.True(_library.States[(Tom.Id, One.Id)].Completed); // toujours en attente
    }

    [Fact]
    public async Task UnEnvoiEnEchecEstReessayeDeMoinsEnMoinsSouvent()
    {
        _fake.DamagedChapter = 1;
        _sync.OnMarked(Tom, One, true);
        for (var i = 0; i < 120; i++)
        {
            await LaterAsync(30); // une heure
        }

        Assert.InRange(_fake.ReadCalls.Count(c => c.Contains("/mark", StringComparison.Ordinal)), 5, 12);
    }

    [Fact]
    public async Task DeuxDossiersRacinesNeSontPasConfondus()
    {
        _fake.Roots = ("/data/fr", "/data/en");
        var fr = new LocalBook(Guid.NewGuid(), "/media/fr/Titre/Titre - 1.cbz");
        var en = new LocalBook(Guid.NewGuid(), "/media/en/Titre/Titre - 1.cbz");
        _library.Shelf = [fr, en];

        _sync.OnPage(Tom, fr, 3);
        _sync.OnPage(Tom, en, 6);
        await _sync.RunAsync(default);

        Assert.Equal((3, false), _fake.Reads[("tom", 1)]);
        Assert.Equal((6, false), _fake.Reads[("tom", 5)]);

        _fake.Reads[("tom", 1)] = (4, false);
        _sync.OnRemote(TomId, 42, [1]);
        await LaterAsync(60);
        Assert.Equal(new ReadState(false, 4), _library.States[(Tom.Id, fr.Id)]);
        Assert.Equal(new ReadState(false, 6), _library.States[(Tom.Id, en.Id)]);
    }

    [Fact]
    public async Task UnFichierImpossibleADepartagerNEstPasSynchronise()
    {
        _fake.Roots = ("/data/a", "/data/b");
        _library.Shelf = [One, Two];
        _library.States[(Tom.Id, One.Id)] = new ReadState(true, 0);
        _fake.Reads[("tom", 2)] = (7, false);

        _sync.OnMarked(Tom, One, true);
        _sync.RequestFull();
        await _sync.RunAsync(default);

        Assert.False(_fake.Reads.ContainsKey(("tom", 1)));
        Assert.False(_fake.Reads.ContainsKey(("tom", 5)));
        Assert.True(_library.States[(Tom.Id, One.Id)].Completed);
        Assert.Equal(new ReadState(false, 7), _library.States[(Tom.Id, Two.Id)]); // une seule édition a ce fichier
    }

    [Fact]
    public async Task UneErreurDeJellyfinNePerdAucunChangement()
    {
        _library.Failures = 1;
        _sync.OnPage(Tom, One, 4);
        _sync.OnPage(Tom, Two, 5);
        await _sync.RunAsync(default);
        await LaterAsync(31);

        Assert.Equal((5, false), _fake.Reads[("tom", 2)]);
        Assert.Equal(new ReadState(false, 4), _library.States[(Tom.Id, One.Id)]);
    }

    [Fact]
    public async Task UneErreurDeJellyfinPendantLaCopieLaReporte()
    {
        _fake.Reads[("tom", 1)] = (7, false);
        _library.Failures = 1;
        _sync.RequestFull();
        await _sync.RunAsync(default);
        await LaterAsync(31);

        Assert.Equal(new ReadState(false, 7), _library.States[(Tom.Id, One.Id)]);
    }

    [Fact]
    public async Task UnChapitreRenumeroteRecoitQuandMemeLeChangement()
    {
        _sync.OnPage(Tom, One, 3);
        await _sync.RunAsync(default);
        _fake.Renumbered = 100;

        _sync.OnMarked(Tom, One, true);
        await _sync.RunAsync(default);
        await LaterAsync(1);

        Assert.True(_fake.Reads[("tom", 101)].Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // lecteur fermé pendant la panne
    public async Task UnePageEnvoyeeEnRetardNEffacePasUneLecturePlusRecente(bool closed)
    {
        _fake.Reads[("tom", 1)] = (2, false);
        _sync.RequestFull();
        await _sync.RunAsync(default);

        _fake.Down = true;
        _sync.OnPage(Tom, One, 4);
        await _sync.RunAsync(default);
        _fake.Down = false;
        _fake.Reads[("tom", 1)] = (8, false); // lu sur le téléphone, qui joint encore Mangarr
        if (closed)
        {
            _sync.OnClosed(Tom, One);
        }

        await LaterAsync(31);
        Assert.Equal((8, false), _fake.Reads[("tom", 1)]);
        Assert.Equal(new ReadState(false, 8), _library.States[(Tom.Id, One.Id)]);
    }

    [Fact]
    public async Task UnePageEnvoyeeEnRetardRemplaceLAnciennePage()
    {
        _fake.Reads[("tom", 1)] = (8, false);
        _sync.RequestFull();
        await _sync.RunAsync(default);

        _fake.Down = true;
        _sync.OnPage(Tom, One, 4); // retour en arrière voulu
        await _sync.RunAsync(default);
        _fake.Down = false;
        await LaterAsync(31);

        Assert.Equal((4, false), _fake.Reads[("tom", 1)]);
    }

    [Fact]
    public async Task UnFichierDeComptesIllisibleNArretePasLEcoute()
    {
        var file = _file + ".illisible";
        await File.WriteAllTextAsync(file, "{");
        var store = new AccountStore(file);
        using var client = new MangarrClient(() => _configuration, store);
        var accounts = new AccountService(client, store, () => _configuration, NullLogger<AccountService>.Instance);
        var sync = new ReadingSync(client, accounts, store, () => _configuration, _library, _time, NullLogger<ReadingSync>.Instance);
        using var service = new ReadingSyncService(sync, null!, client, null!, null!, null!, null!, NullLogger<ReadingSyncService>.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        // Seul l'arrêt de Jellyfin met fin à l'écoute.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ListenAsync(stop.Token));
        File.Delete(file);
    }

    /// <summary>Lie un compte déjà utilisé, dont Mangarr connaît la lecture.</summary>
    private async Task LinkAsync(JellyfinUser user)
    {
        await _accounts.VerifiedAsync(user, default);
        var account = _store.Get(user.Id)!;
        _store.Set(user.Id, new MangarrAccount(account.State, account.Username, account.MangarrUserId, account.Password));
    }

    private Task LaterAsync(int seconds)
    {
        _time.Now += TimeSpan.FromSeconds(seconds);
        return _sync.RunAsync(default);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Library : ILocalLibrary
    {
        public Dictionary<(Guid User, Guid Book), ReadState> States { get; } = [];

        public IEnumerable<JellyfinUser> Users() => [Tom, Lea];

        public List<LocalBook> Shelf { get; set; } = [One, Two, Stranger];

        public IReadOnlyList<LocalBook> Books() => Shelf;

        public ReadState State(JellyfinUser user, LocalBook book) => States.GetValueOrDefault((user.Id, book.Id), ReadState.Unread);

        /// <summary>Nombre d'écritures qui vont échouer, comme quand la base de Jellyfin est verrouillée.</summary>
        public int Failures { get; set; }

        public void Save(JellyfinUser user, LocalBook book, ReadState state, DateTime? readAt)
        {
            if (Failures > 0)
            {
                Failures--;
                throw new InvalidOperationException("database is locked");
            }

            States[(user.Id, book.Id)] = state;
        }
    }
}

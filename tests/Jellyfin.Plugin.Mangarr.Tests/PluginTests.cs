using System.Text.Json.Nodes;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mangarr.Tests;

public sealed class PluginTests : IAsyncLifetime
{
    private static readonly JellyfinUser Lea = new(Guid.NewGuid(), "Léa Martin");
    private static readonly JellyfinUser Tom = new(Guid.NewGuid(), "tom");
    private static readonly JellyfinUser Patron = new(Guid.NewGuid(), "Patron");

    private readonly string _file = Path.Combine(Path.GetTempPath(), "mangarr-tests", Guid.NewGuid() + ".json");
    private readonly PluginConfiguration _configuration = new() { GroupId = 2 };
    private FakeMangarr _fake = null!;
    private AccountStore _store = null!;
    private static readonly HashSet<Guid> Known = [Tom.Id, Lea.Id, Patron.Id];

    private MangarrClient _client = null!;
    private AccountService _accounts = null!;
    private MangaService _mangas = null!;

    public async Task InitializeAsync()
    {
        _fake = await FakeMangarr.StartAsync();
        _configuration.MangarrUrl = _fake.Url;
        _store = new AccountStore(_file);
        _store.SetApiKey(FakeMangarr.ApiKey);
        _client = new MangarrClient(() => _configuration, _store);
        _accounts = new AccountService(_client, _store, () => _configuration, NullLogger<AccountService>.Instance);
        _mangas = new MangaService(_accounts, new ProgressService(_accounts, NullLogger<ProgressService>.Instance), NullLogger<MangaService>.Instance);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _fake.DisposeAsync();
        File.Delete(_file);
    }

    [Fact]
    public async Task ChaqueDemandePartDuCompteDeLaPersonne()
    {
        await _mangas.RequestAsync(Lea, 5, "a", null, default);
        await _mangas.RequestAsync(Tom, 5, "b", null, default);

        Assert.Equal([("Léa-Martin", 5, "a"), ("tom", 5, "b")], _fake.Requests);
        Assert.Single(await _mangas.RequestsAsync(Lea, default));
        Assert.All(_fake.Users.Skip(1), u => Assert.Equal(2, u.GroupId));
    }

    [Fact]
    public async Task UnSeulCompteMalgreDesAppelsSimultanes()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _mangas.RequestsAsync(Tom, default)));

        Assert.Equal(2, _fake.Users.Count);
        Assert.Equal(1, _fake.Logins);
    }

    [Fact]
    public async Task UneSessionExpireeEstRenouvelee()
    {
        await _mangas.RequestsAsync(Tom, default);
        _fake.ExpireSessions();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _mangas.RequestsAsync(Tom, default)));

        Assert.InRange(_fake.Logins, 2, 6);
    }

    [Fact]
    public async Task UnCompteExistantNEstJamaisLieToutSeul()
    {
        var error = await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestsAsync(Patron, default));

        Assert.Equal("account_conflict", error.Code);
        Assert.Equal("motdepasse-patron", _fake.Users[0].Password);
        Assert.Equal(0, _fake.Logins);
    }

    [Fact]
    public async Task UnGroupeDisparuDonneUnMessageClair()
    {
        _configuration.GroupId = 99;
        var error = await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestsAsync(Tom, default));

        Assert.Equal("account_refused", error.Code);
        Assert.DoesNotContain("constraint", error.Message, StringComparison.Ordinal);

        // Dès que le groupe est corrigé, le compte se crée normalement.
        _configuration.GroupId = 2;
        Assert.Empty(await _mangas.RequestsAsync(Tom, default));
    }

    [Fact]
    public async Task UnAdministrateurMangarrNePeutPasEtreLie()
    {
        await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestsAsync(Patron, default));
        var error = await Assert.ThrowsAsync<MangarrException>(() => _accounts.LinkExistingAsync(Patron, Known, default));

        Assert.Equal("admin_account", error.Code);
        Assert.Equal("motdepasse-patron", _fake.Users[0].Password);

        await _accounts.CreateSeparateAsync(Patron, default);
        await _mangas.RequestAsync(Patron, 5, "a", null, default);
        Assert.Equal("Patron-jellyfin", _fake.Requests.Single().User);
    }

    [Fact]
    public async Task UnCompteOrdinairePeutEtreLieApresConfirmation()
    {
        _fake.Users.Add(new(7, "TOM", "ancien-mot-de-passe", 2));
        await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestsAsync(Tom, default));
        await _accounts.LinkExistingAsync(Tom, Known, default);
        await _mangas.RequestAsync(Tom, 5, "a", null, default);

        Assert.Equal("TOM", _fake.Requests.Single().User);

        // Un second utilisateur Jellyfin dont le nom donne le même compte ne peut pas le prendre.
        var other = new JellyfinUser(Guid.NewGuid(), "Tom");
        await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestsAsync(other, default));
        var error = await Assert.ThrowsAsync<MangarrException>(() => _accounts.LinkExistingAsync(other, Known, default));
        Assert.Equal("already_linked", error.Code);
    }

    [Fact]
    public async Task UnePersonneRecreeeDansJellyfinRetrouveSonCompte()
    {
        await _mangas.RequestsAsync(Tom, default);
        var again = new JellyfinUser(Guid.NewGuid(), Tom.Name);
        await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestsAsync(again, default));

        await _accounts.LinkExistingAsync(again, new HashSet<Guid> { again.Id }, default);
        await _mangas.RequestsAsync(again, default);

        Assert.Equal(_fake.Users[1].Id, _store.Get(again.Id)!.MangarrUserId);
        Assert.Null(_store.Get(Tom.Id)); // l'ancien lien est retiré
    }

    [Fact]
    public async Task UnMotDePasseChangeNeProvoquePasDeBoucle()
    {
        await _mangas.RequestsAsync(Tom, default);
        _fake.Users[1] = _fake.Users[1] with { Password = "change-par-tom" };
        _fake.ExpireSessions();
        for (var i = 0; i < 3; i++)
        {
            var error = await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestsAsync(Tom, default));
            Assert.Equal("account_broken", error.Code);
        }

        Assert.Equal(2, _fake.Logins);
        await _accounts.RepairAsync(Tom, default);
        Assert.Empty(await _mangas.RequestsAsync(Tom, default));
    }

    [Fact]
    public async Task LaReparationNeTouchePasUnAutreCompteDuMemeNumero()
    {
        await _mangas.RequestsAsync(Tom, default);
        _fake.Users[1] = _fake.Users[1] with { Name = "quelquun", Password = "secret-autre" };
        await _accounts.RepairAsync(Tom, default);

        Assert.Equal("secret-autre", _fake.Users[1].Password);
        Assert.Null(_store.Get(Tom.Id));
    }

    [Fact]
    public async Task LaRechercheReunitTousLesFournisseurs()
    {
        _fake.Modules.Add((3, "MangaUpdates", [Manga(3, "MangaUpdates", "mu1", "Solo Leveling", ("anilist", "105398"))]));
        _fake.Modules.Add((1, "AniList", [Manga(1, "AniList", "105398", "Na Honjaman Level Up"), Manga(1, "AniList", "2", "Solo Leveling")]));
        _fake.Modules.Add((2, "MangaDex", null));

        var found = await _mangas.SearchAsync(Tom, "solo leveling", default);

        // La fiche du premier fournisseur est gardée ; le même titre sans identifiant commun reste séparé.
        Assert.Equal([(3, "mu1"), (1, "2")], found.Results.Select(r => (r.ModuleId, r.Id)));
        Assert.Equal(["MangaUpdates", "AniList"], found.Results[0].Providers);
        Assert.Equal(["MangaDex"], found.FailedProviders);
        Assert.Equal(["premier", "1", "2"], _fake.Lookups.Order(StringComparer.Ordinal).OrderBy(l => l != "premier"));
    }

    [Fact]
    public async Task LesFournisseursDejaEssayesNeSontPasRedemandes()
    {
        _fake.Modules.Add((3, "MangaUpdates", []));
        _fake.Modules.Add((1, "AniList", [Manga(1, "AniList", "2", "One Piece")]));

        Assert.Single((await _mangas.SearchAsync(Tom, "one piece", default)).Results);
        Assert.Equal(["premier"], _fake.Lookups);
    }

    [Fact]
    public async Task UnMangaDejaPresentEstSignale()
    {
        var error = await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestAsync(Tom, 5, "deja-la", null, default));
        Assert.Equal("already_available", error.Code);
    }

    [Fact]
    public async Task UneMauvaiseCleOuUneAdresseMuetteDonneUneErreurClaire()
    {
        _store.SetApiKey("fausse");
        Assert.Equal("bad_api_key", (await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestsAsync(Tom, default))).Code);
        _configuration.MangarrUrl = "http://127.0.0.1:1";
        Assert.Equal("unreachable", (await Assert.ThrowsAsync<MangarrException>(() => _mangas.RequestsAsync(Tom, default))).Code);
    }

    [Fact]
    public async Task LesComptesSurviventAuRedemarrage()
    {
        await _mangas.RequestsAsync(Tom, default);
        var reloaded = new AccountStore(_file);

        Assert.Equal(FakeMangarr.ApiKey, reloaded.ApiKey);
        Assert.Equal(_store.Get(Tom.Id), reloaded.Get(Tom.Id));
    }

    [Theory]
    [InlineData("http://192.168.1.10:8787", true)]
    [InlineData("https://exemple.fr/mangarr/", true)]
    [InlineData("192.168.1.10:8787", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("http://a:b@exemple.fr", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SeulesLesAdressesHttpSontAcceptees(string? url, bool valid) => Assert.Equal(valid, MangarrClient.TryParseUrl(url, out _));

    [Fact]
    public void LesRomansEtLesLiensNonHttpsSontEcartes()
    {
        var results = SearchMerger.Merge(
        [
            new() { ModuleId = 1, Id = "1", Title = "Roman", Format = "Light Novel" },
            new() { ModuleId = 1, Id = "2", Title = "Manga", Url = "javascript:alert(1)", CoverUrl = "http://exemple.fr/a.jpg" }
        ]);

        var manga = Assert.Single(results);
        Assert.Null(manga.Url);
        Assert.Null(manga.CoverUrl);
    }

    [Fact]
    public void UneFicheRelieLesAutresFournisseurs()
    {
        var results = SearchMerger.Merge(
        [
            new() { ModuleId = 1, Provider = "mangaupdates", Id = "mu", Title = "A" },
            new() { ModuleId = 2, Provider = "anilist", Id = "al", Title = "B", ExistingSeriesId = 4 },
            new() { ModuleId = 2, Provider = "anilist", Id = "al2", Title = "C" },
            new() { ModuleId = 3, Provider = "mangadex", Id = "md", Title = "D", ExternalIds = new() { ["mangaupdates"] = "mu", ["anilist"] = "al" } },
            new() { ModuleId = 3, Provider = "mangadex", Id = "md2", Title = "E", ExternalIds = new() { ["anilist"] = "al" } }
        ]);

        Assert.Equal(["A", "C", "E"], results.Select(r => r.Title));
        Assert.Equal(3, results[0].Providers.Count);
        Assert.True(results[0].InLibrary);
    }

    [Fact]
    public void LeScriptEstAjouteUneSeuleFois()
    {
        var once = Web.WebInjectionService.AddScript(new() { Contents = "<html><body>x</body></html>" });
        Assert.Matches("x<script id=\"mangarr-client\" defer src=\"../Mangarr/client.js\\?v=[0-9.]+\"></script></body>", once);
        Assert.Equal(once, Web.WebInjectionService.AddScript(new() { Contents = once }));
    }

    [Fact]
    public void LeMotifEstCeluiDesAutresPlugins() => Assert.Equal("index.html", Web.WebInjectionService.FilePattern);

    [Theory]
    [InlineData("(self.webpackChunk=self.webpackChunk||[]).push([[1],{}])")]
    [InlineData("const page = '<html><body></body></html>';")]
    [InlineData("")]
    public void UnScriptNEstPasModifie(string contents)
        => Assert.Equal(contents, Web.WebInjectionService.AddScript(new() { Contents = contents }));

    private static JsonObject Manga(long moduleId, string module, string id, string title, params (string Key, string Id)[] externalIds)
    {
        var ids = new JsonObject();
        foreach (var (key, value) in externalIds)
        {
            ids[key] = value;
        }

        return new JsonObject { ["moduleId"] = moduleId, ["moduleName"] = module, ["provider"] = module.ToLowerInvariant(), ["id"] = id, ["title"] = title, ["externalIds"] = ids };
    }
}

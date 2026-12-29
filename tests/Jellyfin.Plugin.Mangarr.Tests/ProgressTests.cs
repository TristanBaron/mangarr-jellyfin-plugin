using System.Text.Json.Nodes;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mangarr.Tests;

public sealed class ProgressTests : IAsyncLifetime
{
    private static readonly JellyfinUser Tom = new(Guid.NewGuid(), "tom");

    private readonly string _file = Path.Combine(Path.GetTempPath(), "mangarr-tests", Guid.NewGuid() + ".json");
    private readonly PluginConfiguration _configuration = new() { GroupId = 2 };
    private FakeMangarr _fake = null!;
    private MangarrClient _client = null!;
    private MangaService _mangas = null!;

    public async Task InitializeAsync()
    {
        _fake = await FakeMangarr.StartAsync();
        _fake.Permissions.Add("activity.view");
        _fake.RequestStatus = "available";
        _configuration.MangarrUrl = _fake.Url;
        var store = new AccountStore(_file);
        store.SetApiKey(FakeMangarr.ApiKey);
        _client = new MangarrClient(() => _configuration, store);
        var accounts = new AccountService(_client, store, () => _configuration, NullLogger<AccountService>.Instance);
        _mangas = new MangaService(accounts, new ProgressService(accounts, NullLogger<ProgressService>.Instance), NullLogger<MangaService>.Instance);
        await _mangas.RequestAsync(Tom, 5, "abc", null, default);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _fake.DisposeAsync();
        File.Delete(_file);
    }

    [Fact]
    public async Task LaProgressionCompteLesChapitresEtLaPageEnCours()
    {
        _fake.Queue = [Job(5, "downloading", pages: 20, live: 10), Job(6, "queued"), Job(7, "failed"), Job(6, "failed"), Job(1, "queued", series: 9)];

        Assert.Equal(new DownloadProgress("downloading", 4, 10, 44, 1, "5", 10, 20), await ProgressAsync());
    }

    [Theory]
    [InlineData("processing", false, "downloading")]
    [InlineData("queued", false, "waiting")]
    [InlineData("queued", true, "paused")]
    [InlineData("paused", false, "paused")]
    [InlineData("failed", false, "failed")]
    [InlineData("failed", true, "failed")]
    public async Task LEtatSuitLaFile(string status, bool queuePaused, string expected)
    {
        _fake.Queue = [Job(5, status)];
        _fake.QueuePaused = queuePaused;

        Assert.Equal(expected, (await ProgressAsync())!.State);
    }

    [Fact]
    public async Task UneLongueFileEstLueEnEntier()
    {
        _fake.Queue = [.. Enumerable.Range(1, 600).Select(i => (JsonNode)Job(i, "queued", series: 9)), Job(5, "queued")];

        Assert.NotNull(await ProgressAsync());
        Assert.Equal(2, _fake.QueueCalls.Count);
    }

    [Fact]
    public async Task SansTelechargementOuPourUneMeilleureVersionRienNEstAffiche()
    {
        Assert.Null(await ProgressAsync());

        var upgrade = Job(5, "downloading");
        upgrade["isUpgrade"] = true;
        _fake.Queue = [upgrade];

        Assert.Null(await ProgressAsync());
    }

    [Fact]
    public async Task SansLeDroitLaFileNEstPasLue()
    {
        _fake.Permissions.Remove("activity.view");
        _fake.Queue = [Job(5, "downloading")];

        Assert.Null(await ProgressAsync());
        Assert.Empty(_fake.QueueCalls);
    }

    [Fact]
    public async Task UnePanneDeLaFileLaisseLesDemandes()
    {
        _fake.Queue = null;

        Assert.Null(await ProgressAsync());
        Assert.Single(_fake.QueueCalls);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("declined")]
    public async Task UneDemandeSansSerieNEstPasSuivie(string status)
    {
        _fake.RequestStatus = status;
        _fake.Queue = [Job(5, "downloading")];

        Assert.Null(await ProgressAsync());
        Assert.Empty(_fake.QueueCalls);
    }

    [Theory]
    [InlineData("available", 6, true)]
    [InlineData("available", 0, false)]
    [InlineData("approved", 6, false)]
    public async Task UneSerieIncompleteEstPartiellementDisponible(string status, int missing, bool expected)
    {
        _fake.Permissions.Remove("activity.view"); // la mention ne dépend pas du droit de voir la file
        _fake.RequestStatus = status;
        _fake.MissingChapters = missing;

        Assert.Equal(expected, (await RequestAsync()).Partial);
    }

    [Fact]
    public async Task LaMentionPartielleDisparaitALaFinDuTelechargement()
    {
        Assert.True((await RequestAsync()).Partial);
        Assert.True((await RequestAsync()).Partial);
        Assert.Equal(1, _fake.SeriesCalls); // au repos, la série n'est pas relue à chaque fois

        _fake.Queue = [Job(5, "downloading")];
        Assert.True((await RequestAsync()).Partial);

        _fake.Queue = [];
        _fake.MissingChapters = 0;
        Assert.False((await RequestAsync()).Partial);
    }

    private static JsonObject Job(int chapter, string status, long series = 42, int pages = 0, int live = 0) => new()
    {
        ["seriesId"] = series,
        ["chapterId"] = chapter,
        ["chapter"] = chapter.ToString(),
        ["status"] = status,
        ["pagesTotal"] = pages,
        ["live"] = live > 0 ? new JsonObject { ["done"] = live, ["total"] = pages } : null
    };

    private async Task<RequestView> RequestAsync() => Assert.Single(await _mangas.RequestsAsync(Tom, default));

    private async Task<DownloadProgress?> ProgressAsync() => (await RequestAsync()).Progress;
}

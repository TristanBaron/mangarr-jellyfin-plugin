using System.Text;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mangarr.Tests;

public sealed class DiscoverTests : IAsyncLifetime
{
    private static readonly JellyfinUser Tom = new(Guid.NewGuid(), "tom");

    private readonly string _file = Path.Combine(Path.GetTempPath(), "mangarr-tests", Guid.NewGuid() + ".json");
    private readonly PluginConfiguration _configuration = new() { GroupId = 2 };
    private FakeMangarr _fake = null!;
    private MangarrClient _client = null!;
    private DiscoverService _discover = null!;

    public async Task InitializeAsync()
    {
        _fake = await FakeMangarr.StartAsync();
        _configuration.MangarrUrl = _fake.Url;
        var store = new AccountStore(_file);
        store.SetApiKey(FakeMangarr.ApiKey);
        _client = new MangarrClient(() => _configuration, store);
        _discover = new DiscoverService(new AccountService(_client, store, () => _configuration, NullLogger<AccountService>.Instance));
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _fake.DisposeAsync();
        File.Delete(_file);
    }

    [Fact]
    public async Task SeulesLesRangeesChoisiesEtNonVidesSontRenvoyees()
    {
        Assert.Equal(["popular", "recommendations"], (await _discover.GetAsync(Tom, ["updates", "recommendations", "popular"], default)).Select(s => s.Id));
        Assert.Equal(["recommendations"], (await _discover.GetAsync(Tom, ["recommendations"], default)).Select(s => s.Id));
    }

    [Fact]
    public async Task SansRangeeMangarrNEstPasAppele()
    {
        Assert.Empty(await _discover.GetAsync(Tom, ["inconnue"], default));
        Assert.Single(_fake.Users); // aucun compte créé
    }

    [Fact]
    public async Task LesCouverturesPassentParJellyfin()
    {
        var shelves = await _discover.GetAsync(Tom, DiscoverService.Shelves.ToList(), default);

        Assert.Equal(["Mangarr/Discover/Thumbnail?token=abc.def", null, null], shelves[0].Items.Select(i => i.Cover));
        Assert.Equal([false, false, true], shelves[0].Items.Select(i => i.InLibrary));
        Assert.StartsWith("Mangarr/Discover/Cover/7?v=", shelves[1].Items[0].Cover);
        Assert.Equal("Drame", shelves[1].Items[0].Detail);
    }

    [Fact]
    public async Task UneCouvertureEstLueAvecLeCompteDeLaPersonne()
    {
        Assert.Equal("tom", Encoding.UTF8.GetString((await _discover.SeriesCoverAsync(Tom, 7, default)).Data));
        Assert.Equal("tom?token=abc.def", Encoding.UTF8.GetString((await _discover.ThumbnailAsync(Tom, "abc.def", default)).Data));
        await Assert.ThrowsAsync<MangarrException>(() => _discover.SeriesCoverAsync(Tom, 8, default));
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("image/svg+xml")]
    public async Task SeulesDesImagesInertesSontRelayees(string type)
    {
        _fake.CoverType = type;
        Assert.Equal("not_image", (await Assert.ThrowsAsync<MangarrException>(() => _discover.SeriesCoverAsync(Tom, 7, default))).Code);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("abc.def&x=1")]
    [InlineData("../users.x")]
    [InlineData("abc.def\n")]
    public async Task UnJetonInattenduEstRefuse(string token) =>
        Assert.Equal("bad_token", (await Assert.ThrowsAsync<MangarrException>(() => _discover.ThumbnailAsync(Tom, token, default))).Code);

    [Fact]
    public void LAnciennePlaceSertJusquAuxNumerosPropresAChaqueRangee()
    {
        var configuration = new PluginConfiguration { HomePosition = 5 };
        Assert.Equal([5, 5, 5], DiscoverService.Shelves.Select(configuration.OrderOf));

        configuration.HomeOrders = [new() { Shelf = "updates", Order = 40 }, new() { Shelf = "popular", Order = 0 }];
        var xml = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
        using var stream = new MemoryStream();
        xml.Serialize(stream, configuration);
        stream.Position = 0;

        Assert.Equal([0, 5, 40], DiscoverService.Shelves.Select(((PluginConfiguration)xml.Deserialize(stream)!).OrderOf));
    }

    [Fact]
    public void UneAncienneConfigurationGardeLesReglagesParDefaut()
    {
        var old = Read("<PluginConfiguration><GroupId>2</GroupId></PluginConfiguration>");
        Assert.Equal(["popular"], old.HomeShelves);
        Assert.Equal([3, 3, 3], DiscoverService.Shelves.Select(old.OrderOf));
        Assert.Empty(Read("<PluginConfiguration><HomeShelves /></PluginConfiguration>").HomeShelves);

        static PluginConfiguration Read(string xml) =>
            (PluginConfiguration)new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration)).Deserialize(new StringReader(xml))!;
    }
}

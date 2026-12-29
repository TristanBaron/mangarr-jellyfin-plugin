using System.Text;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Api;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Mangarr.Tests;

public sealed class ConfirmationTests : IAsyncLifetime
{
    private static readonly JellyfinUser Tom = new(Guid.NewGuid(), "tom");
    private static readonly JellyfinUser Lea = new(Guid.NewGuid(), "lea");
    private static readonly SeriesChoice French = new(3, "99", "/m/1", "7", "Presque", "Source A", "fr");

    private readonly string _file = Path.Combine(Path.GetTempPath(), "mangarr-tests", Guid.NewGuid() + ".json");
    private readonly PluginConfiguration _configuration = new() { GroupId = 2 };
    private FakeMangarr _fake = null!;
    private MangarrClient _client = null!;
    private ConfirmationService _confirmation = null!;
    private MangaService _mangas = null!;

    public async Task InitializeAsync()
    {
        _fake = await FakeMangarr.StartAsync();
        _fake.Permissions.Add("requests.manage");
        _fake.RequestReason = "No confident source match was found; choose a source and retry Add.";
        _configuration.MangarrUrl = _fake.Url;
        var store = new AccountStore(_file);
        store.SetApiKey(FakeMangarr.ApiKey);
        _client = new MangarrClient(() => _configuration, store);
        var accounts = new AccountService(_client, store, () => _configuration, NullLogger<AccountService>.Instance);
        _confirmation = new ConfirmationService(accounts);
        _mangas = new MangaService(accounts, new ProgressService(accounts, NullLogger<ProgressService>.Instance), NullLogger<MangaService>.Instance);
        await _mangas.RequestAsync(Tom, 5, "abc", null, default);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _fake.DisposeAsync();
        File.Delete(_file);
    }

    [Theory]
    [InlineData("requests.manage", true)]
    [InlineData("library.add", true)]
    [InlineData("library.edit", false)]
    [InlineData("download", false)]
    public async Task SeulCeluiQuiALeDroitPeutConfirmer(string permission, bool expected)
    {
        _fake.Permissions.Remove("requests.manage");
        _fake.Permissions.Add(permission);

        Assert.Equal(expected, Assert.Single(await _mangas.RequestsAsync(Tom, default)).CanConfirm);
    }

    [Fact]
    public async Task OnAttendQueMangarrAitFiniDEssayerSeul()
    {
        _fake.RequestReason = "";

        Assert.False(Assert.Single(await _mangas.RequestsAsync(Tom, default)).CanConfirm);
        Assert.Equal("not_waiting", (await Assert.ThrowsAsync<MangarrException>(() => _confirmation.CandidatesAsync(Tom, 1, null, default))).Code);
    }

    [Fact]
    public async Task LesPropositionsSontTrieesSansDoublonNiDetailInterne()
    {
        var found = await _confirmation.CandidatesAsync(Tom, 1, null, default);

        Assert.Equal([("Presque", 81, 12), ("Autre", null, 4)], found.Items.Select(i => (i.Choice.Title, i.Score, i.Chapters)));
        Assert.Equal(["Source B"], found.FailedSources);
        Assert.True(found.Incomplete);
        Assert.Equal("Mangarr/Sources/Thumbnail?moduleId=3&sourceId=99&url=%2Fm%2F1%3Fa%3Db%26c&engineRef=7", found.Items[0].Cover);
        Assert.Null(found.Items[1].Cover);
        Assert.Equal("""{"query":"Titre","titles":["Titre","Autre titre"],"lang":""}""", _fake.SourceCalls[0].ToJsonString());
    }

    [Fact]
    public async Task UnAutreTitrePeutEtreCherche()
    {
        await _confirmation.CandidatesAsync(Tom, 1, " Mieux ", default);

        Assert.Equal("Mieux", (string?)_fake.SourceCalls[0]["query"]);
    }

    [Fact]
    public async Task LaConfirmationAjouteLesSourcesDansLOrdreEtValideLaDemande()
    {
        await _confirmation.ConfirmAsync(Tom, 1, [French, French with { SourceId = "5", Lang = "all" }], default);

        var sent = Assert.Single(_fake.SourceCalls);
        Assert.Equal(1, (long?)sent["requestId"]);
        Assert.Equal("""{"moduleId":5,"provider":"mangadex","id":"abc"}""", sent["metadata"]!.ToJsonString());
        Assert.Equal(["99 fr", "5 fr"], sent["sources"]!.AsArray().Select(s => $"{s!["sourceId"]} {s["lang"]}"));
        Assert.Equal("all", (string?)sent["monitor"]);
        Assert.True((bool?)sent["searchMissing"]);
    }

    [Fact]
    public async Task LaLangueDeLaDemandeEstRespectee()
    {
        _fake.RequestLanguage = "en";
        await _confirmation.ConfirmAsync(Tom, 1, [French with { Lang = "multi" }], default);

        Assert.Equal("en", (string?)_fake.SourceCalls[0]["sources"]![0]!["lang"]);
    }

    [Fact]
    public async Task LaDemandeDeQuelquUnDAutreNEstPasModifiable()
    {
        Assert.Equal("not_waiting", (await Assert.ThrowsAsync<MangarrException>(() => _confirmation.ConfirmAsync(Lea, 1, [French], default))).Code);
        Assert.Empty(_fake.SourceCalls);
    }

    [Fact]
    public async Task SansLeDroitMangarrRefuse()
    {
        _fake.Permissions.Remove("requests.manage");
        Assert.Equal("group_forbidden", (await Assert.ThrowsAsync<MangarrException>(() => _confirmation.ConfirmAsync(Tom, 1, [French], default))).Code);
    }

    [Fact]
    public async Task LaVignetteEstLueAvecSonAdresseExacte()
    {
        var image = await _confirmation.ThumbnailAsync(Tom, 3, "99", "/m/1?a=b&c", "7", default);
        Assert.Equal("/m/1?a=b&c|7", Encoding.UTF8.GetString(image.Data));
        await Assert.ThrowsAsync<MangarrException>(() => _confirmation.ThumbnailAsync(Tom, 3, "..", "/m/1", null, default));
        await Assert.ThrowsAsync<MangarrException>(() => _confirmation.ThumbnailAsync(Tom, 3, "../../users", "/m/1", null, default));
    }

    /// <summary>Passe par ASP.NET avec la casse stricte de Jellyfin, comme un vrai envoi de l'interface.</summary>
    [Theory]
    [InlineData("""{"choices":[{"moduleId":3,"sourceId":"99","url":"/m/1","engineRef":null,"title":"T","sourceName":"S","lang":"fr"}]}""", "3 99 /m/1")]
    [InlineData("""{"choices":[]}""", null)]
    [InlineData("""{"choices":[{"moduleId":0,"sourceId":"99","url":"/m/1"}]}""", null)]
    [InlineData("""{"choices":[{"moduleId":3,"sourceId":"99"}]}""", null)]
    public async Task LesChoixEnvoyesSontControles(string body, string? expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers()
            .ConfigureApplicationPartManager(m =>
            {
                m.ApplicationParts.Clear();
                m.ApplicationParts.Add(new AssemblyPart(typeof(EchoController).Assembly));
            })
            .AddJsonOptions(o =>
            {
                o.JsonSerializerOptions.PropertyNamingPolicy = null;
                o.JsonSerializerOptions.PropertyNameCaseInsensitive = false;
            });
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        using var http = new HttpClient();

        using var response = await http.PostAsync(app.Urls.First() + "/echo", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(expected is null ? 400 : 200, (int)response.StatusCode);
        if (expected is not null)
        {
            Assert.Equal(expected, await response.Content.ReadAsStringAsync());
        }
    }
}

[ApiController]
[Route("echo")]
public sealed class EchoController : ControllerBase
{
    [HttpPost]
    public ContentResult Post([FromBody] ConfirmInput input) =>
        Content(string.Join(',', input.Choices.Select(c => $"{c.ModuleId} {c.SourceId} {c.Url}")));
}

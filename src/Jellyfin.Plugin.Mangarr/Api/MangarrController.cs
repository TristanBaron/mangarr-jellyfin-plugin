using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Jellyfin.Plugin.Mangarr.Web;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Mangarr.Api;

public sealed class CreateRequestInput
{
    [JsonPropertyName("moduleId")]
    [Range(1, long.MaxValue)]
    public long ModuleId { get; set; }

    [JsonPropertyName("id")]
    [Required]
    [StringLength(200)]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("note")]
    [StringLength(500)]
    public string? Note { get; set; }
}

public sealed class ConfirmInput
{
    [JsonPropertyName("choices")]
    [Required]
    [MinLength(1)]
    [MaxLength(10)]
    public List<SeriesChoice> Choices { get; set; } = [];
}

public sealed class CreateKeyInput
{
    [JsonPropertyName("name")]
    [Required]
    [StringLength(60)]
    public string Name { get; set; } = string.Empty;
}

/// <summary>Points d'accès de la page Mangas, réservés aux utilisateurs choisis par l'administrateur.</summary>
[Authorize]
[Route("Mangarr")]
public class MangarrController : ApiBase
{
    private readonly MangaService _mangas;
    private readonly ReadingService _reading;
    private readonly DiscoverService _discover;
    private readonly ConfirmationService _confirmation;
    private readonly AccountStore _store;
    private readonly Func<PluginConfiguration> _configuration;

    public MangarrController(MangaService mangas, ReadingService reading, DiscoverService discover, ConfirmationService confirmation, AccountStore store, Func<PluginConfiguration> configuration, IUserManager users)
        : base(users)
    {
        _mangas = mangas;
        _reading = reading;
        _discover = discover;
        _confirmation = confirmation;
        _store = store;
        _configuration = configuration;
    }

    [HttpGet("Me")]
    public ActionResult Me()
    {
        var configuration = _configuration();
        var user = CurrentUser();
        return Json(new
        {
            name = user?.Name,
            allowed = user is not null && configuration.IsAllowed(user.Id),
            home = configuration.HomeShelves.ToDictionary(s => s, configuration.OrderOf),
            homeSections = HomeSectionsService.Managed,
            configured = MangarrClient.TryParseUrl(configuration.MangarrUrl, out _) && configuration.GroupId > 0 && !string.IsNullOrEmpty(_store.ApiKey)
        });
    }

    [HttpGet("Search")]
    public async Task<ActionResult> Search([FromQuery(Name = "q"), Required, StringLength(200, MinimumLength = 2)] string query, CancellationToken ct)
    {
        query = query.Trim();
        return query.Length < 2
            ? BadRequest()
            : Json(await _mangas.SearchAsync(AllowedUser(), query, ct).ConfigureAwait(false));
    }

    /// <summary>Rangées de Discover choisies pour l'accueil. Home Screen Sections peut afficher n'importe laquelle.</summary>
    [HttpGet("Discover")]
    public async Task<ActionResult> Discover(CancellationToken ct) =>
        Json(await _discover.GetAsync(AllowedUser(), HomeSectionsService.Managed ? DiscoverService.Shelves : _configuration().HomeShelves, ct).ConfigureAwait(false));

    /// <summary>Fiche à demander pour un manga populaire, ou rien s'il faut passer par la recherche.</summary>
    [HttpGet("Discover/Match")]
    public async Task<ActionResult> Match([FromQuery, Required, StringLength(200, MinimumLength = 1)] string title, CancellationToken ct) =>
        Json(new { manga = await _mangas.FindAsync(AllowedUser(), title, ct).ConfigureAwait(false) });

    [HttpGet("Discover/Cover/{seriesId:long}")]
    public async Task<ActionResult> Cover([FromRoute] long seriesId, CancellationToken ct) =>
        Image(await _discover.SeriesCoverAsync(AllowedUser(), seriesId, ct).ConfigureAwait(false));

    [HttpGet("Discover/Thumbnail")]
    public async Task<ActionResult> Thumbnail([FromQuery, Required, StringLength(4000)] string token, CancellationToken ct) =>
        Image(await _discover.ThumbnailAsync(AllowedUser(), token, ct).ConfigureAwait(false));

    [HttpGet("Requests")]
    public async Task<ActionResult> Requests(CancellationToken ct) =>
        Json(await _mangas.RequestsAsync(AllowedUser(), ct).ConfigureAwait(false));

    [HttpPost("Requests")]
    public async Task<ActionResult> CreateRequest([FromBody, Required] CreateRequestInput input, CancellationToken ct) =>
        Json(await _mangas.RequestAsync(AllowedUser(), input.ModuleId, input.Id, input.Note, ct).ConfigureAwait(false));

    [HttpDelete("Requests/{requestId:long}")]
    public async Task<ActionResult> Withdraw([FromRoute] long requestId, CancellationToken ct)
    {
        await _mangas.WithdrawAsync(AllowedUser(), requestId, ct).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>Séries proposées par les sources pour une demande que Mangarr n'a pas su associer.</summary>
    [HttpGet("Requests/{requestId:long}/Candidates")]
    public async Task<ActionResult> Candidates([FromRoute] long requestId, [FromQuery(Name = "q"), StringLength(200)] string? query, CancellationToken ct) =>
        Json(await _confirmation.CandidatesAsync(AllowedUser(), requestId, query, ct).ConfigureAwait(false));

    [HttpPost("Requests/{requestId:long}/Confirm")]
    public async Task<ActionResult> Confirm([FromRoute] long requestId, [FromBody, Required] ConfirmInput input, CancellationToken ct)
    {
        await _confirmation.ConfirmAsync(AllowedUser(), requestId, input.Choices, ct).ConfigureAwait(false);
        return NoContent();
    }

    [HttpGet("Sources/Thumbnail")]
    public async Task<ActionResult> SourceThumbnail(
        [FromQuery, Range(1, long.MaxValue)] long moduleId,
        [FromQuery, Required, StringLength(200)] string sourceId,
        [FromQuery, Required, StringLength(2000)] string url,
        [FromQuery, StringLength(2000)] string? engineRef,
        CancellationToken ct) =>
        Image(await _confirmation.ThumbnailAsync(AllowedUser(), moduleId, sourceId, url, engineRef, ct).ConfigureAwait(false));

    /// <summary>Adresse à donner aux applications de lecture et clés de la personne.</summary>
    [HttpGet("Reading")]
    public async Task<ActionResult> Reading(CancellationToken ct) =>
        Json(await _reading.GetAsync(AllowedUser(), ct).ConfigureAwait(false));

    [HttpPost("ReadingKeys")]
    public async Task<ActionResult> CreateReadingKey([FromBody, Required] CreateKeyInput input, CancellationToken ct) =>
        Json(await _reading.CreateKeyAsync(AllowedUser(), input.Name.Trim(), ct).ConfigureAwait(false));

    [HttpDelete("ReadingKeys/{keyId:long}")]
    public async Task<ActionResult> DeleteReadingKey([FromRoute] long keyId, CancellationToken ct)
    {
        await _reading.DeleteKeyAsync(AllowedUser(), keyId, ct).ConfigureAwait(false);
        return NoContent();
    }

    [AllowAnonymous]
    [HttpGet("client.js")]
    public ActionResult ClientScript() => Resource("client.js", "text/javascript; charset=utf-8");

    [AllowAnonymous]
    [HttpGet("client.css")]
    public ActionResult ClientStyle() => Resource("client.css", "text/css; charset=utf-8");

    private FileStreamResult Resource(string name, string type)
    {
        // L'adresse contient la version du plugin : une mise à jour change l'adresse.
        Response.Headers.CacheControl = "public, max-age=86400";
        return File(typeof(Plugin).Assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.Web.{name}")!, type);
    }

    private FileContentResult Image(CoverImage image)
    {
        Response.Headers.CacheControl = "private, max-age=86400";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(image.Data, image.ContentType);
    }

    private JellyfinUser AllowedUser() => AllowedUser(_configuration());
}

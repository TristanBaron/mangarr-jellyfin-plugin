using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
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

/// <summary>Points d'accès de la page Mangas, réservés aux utilisateurs choisis par l'administrateur.</summary>
[Authorize]
[Route("Mangarr")]
public class MangarrController : ApiBase
{
    private readonly MangaService _mangas;
    private readonly AccountStore _store;
    private readonly Func<PluginConfiguration> _configuration;

    public MangarrController(MangaService mangas, AccountStore store, Func<PluginConfiguration> configuration, IUserManager users)
        : base(users)
    {
        _mangas = mangas;
        _store = store;
        _configuration = configuration;
    }

    [HttpGet("Me")]
    public ActionResult Me()
    {
        var configuration = _configuration();
        return Json(new
        {
            allowed = CurrentUser() is { } user && configuration.IsAllowed(user.Id),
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

    // Une clé API Jellyfin n'est rattachée à personne : elle ne peut donc pas faire de demande.
    private JellyfinUser? CurrentUser() =>
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? FindUser(id) : null;

    private JellyfinUser AllowedUser() =>
        CurrentUser() is { } user && _configuration().IsAllowed(user.Id)
            ? user
            : throw new MangarrException(403, "not_allowed", "Tu n'es pas autorisé à demander des mangas.");
}

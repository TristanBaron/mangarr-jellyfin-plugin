using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Jellyfin.Plugin.Mangarr.SignIn;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Mangarr.Api;

public sealed class ApproveInput
{
    /// <summary>Demande de Mangarr, telle que reçue par <see cref="SignInController.Authorize"/>.</summary>
    [JsonPropertyName("query")]
    [Required]
    [StringLength(4000)]
    public string Query { get; set; } = string.Empty;
}

/// <summary>« Se connecter avec Jellyfin » : points d'accès OpenID Connect réservés à Mangarr.</summary>
[Route("Mangarr/Oidc")]
public class SignInController : ApiBase
{
    private readonly SignInService _signIn;
    private readonly Func<PluginConfiguration> _configuration;

    public SignInController(SignInService signIn, Func<PluginConfiguration> configuration, IUserManager users)
        : base(users)
    {
        _signIn = signIn;
        _configuration = configuration;
    }

    [AllowAnonymous]
    [HttpGet(".well-known/openid-configuration")]
    public ActionResult Discovery() => _signIn.Enabled ? Json(_signIn.Discovery()) : NotFound();

    [AllowAnonymous]
    [HttpGet("Keys")]
    public ActionResult Keys() => _signIn.Enabled ? Json(_signIn.Keys()) : NotFound();

    /// <summary>Arrivée depuis Mangarr. Jellyfin ne sait qui est là que dans son interface web : la suite s'y passe.</summary>
    [AllowAnonymous]
    [HttpGet("Authorize")]
    public ActionResult Authorize()
    {
        try
        {
            return Redirect(_signIn.ConfirmationUrl(Request.QueryString.Value ?? string.Empty));
        }
        catch (MangarrException e)
        {
            return new ContentResult { StatusCode = e.Status, ContentType = "text/plain; charset=utf-8", Content = e.Message };
        }
    }

    /// <summary>La personne, connectée à Jellyfin, confirme qu'elle veut ouvrir Mangarr.</summary>
    [Authorize]
    [HttpPost("Approve")]
    public async Task<ActionResult> Approve([FromBody, Required] ApproveInput input, CancellationToken ct) =>
        Json(new { url = await _signIn.ApproveAsync(AllowedUser(_configuration()), input.Query, ct).ConfigureAwait(false) });

    /// <summary>Appelé par le serveur Mangarr, avec le secret partagé.</summary>
    [AllowAnonymous]
    [HttpPost("Token")]
    [RequestSizeLimit(16 * 1024)]
    public async Task<ActionResult> Token(CancellationToken ct)
    {
        try
        {
            if (!Request.HasFormContentType)
            {
                throw new TokenException("invalid_request");
            }

            var form = (await Request.ReadFormAsync(ct).ConfigureAwait(false)).ToDictionary(f => f.Key, f => f.Value);
            var (id, secret) = Basic(Request.Headers.Authorization) ?? (form.GetValueOrDefault("client_id").ToString(), form.GetValueOrDefault("client_secret").ToString());
            return Json(_signIn.Exchange(id, secret, form));
        }
        catch (TokenException e)
        {
            return new JsonResult(new { error = e.Error }) { StatusCode = e.Error == "invalid_client" ? StatusCodes.Status401Unauthorized : StatusCodes.Status400BadRequest };
        }
    }

    private static (string Id, string Secret)? Basic(string? header)
    {
        if (!AuthenticationHeaderValue.TryParse(header, out var value) || !string.Equals(value.Scheme, "Basic", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var bytes = new byte[value.Parameter?.Length ?? 0];
        if (!Convert.TryFromBase64String(value.Parameter ?? string.Empty, bytes, out var length)
            || Encoding.UTF8.GetString(bytes, 0, length).Split(':', 2) is not [var id, var secret])
        {
            throw new TokenException("invalid_client");
        }

        return (Uri.UnescapeDataString(id), Uri.UnescapeDataString(secret));
    }
}

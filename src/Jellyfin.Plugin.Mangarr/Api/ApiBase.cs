using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Mangarr.Api;

/// <summary>Réponses en camelCase et erreurs de Mangarr traduites pour l'interface.</summary>
[ApiController]
public abstract class ApiBase : ControllerBase, IActionFilter
{
    protected ApiBase(IUserManager users) => Users = users;

    protected IUserManager Users { get; }

    [NonAction]
    public void OnActionExecuting(ActionExecutingContext context) => Response.Headers.CacheControl = "no-store";

    [NonAction]
    public void OnActionExecuted(ActionExecutedContext context)
    {
        if (context.Exception is MangarrException e)
        {
            context.Result = new JsonResult(new { code = e.Code, message = e.Message }, MangarrClient.Json) { StatusCode = e.Status };
            context.ExceptionHandled = true;
        }
    }

    protected static JsonResult Json(object value) => new(value, MangarrClient.Json);

    // Une clé API Jellyfin n'est rattachée à personne : elle ne peut donc pas agir au nom de quelqu'un.
    protected JellyfinUser? CurrentUser() =>
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? FindUser(id) : null;

    protected JellyfinUser AllowedUser(PluginConfiguration configuration) =>
        CurrentUser() is { } user && configuration.IsAllowed(user.Id)
            ? user
            : throw new MangarrException(403, "not_allowed", "Tu n'es pas autorisé à utiliser Mangarr.");

    protected JellyfinUser? FindUser(Guid id) =>
        id != Guid.Empty && Users.GetUserById(id) is { } user ? new JellyfinUser(user.Id, user.Username) : null;
}

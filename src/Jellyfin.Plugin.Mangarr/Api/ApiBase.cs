using Jellyfin.Plugin.Mangarr.Accounts;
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

    protected JellyfinUser? FindUser(Guid id) =>
        id != Guid.Empty && Users.GetUserById(id) is { } user ? new JellyfinUser(user.Id, user.Username) : null;
}

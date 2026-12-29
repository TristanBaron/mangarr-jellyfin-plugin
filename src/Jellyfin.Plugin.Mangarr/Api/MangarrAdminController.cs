using System.Text.Json.Serialization;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Jellyfin.Plugin.Mangarr.SignIn;
using Jellyfin.Plugin.Mangarr.Web;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Mangarr.Api;

public class ConnectionInput
{
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    /// <summary>Vide : garder la clé enregistrée.</summary>
    [JsonPropertyName("apiKey")]
    public string? ApiKey { get; set; }
}

public sealed class SettingsInput : ConnectionInput
{
    [JsonPropertyName("groupId")]
    public long GroupId { get; set; }

    [JsonPropertyName("allowAllUsers")]
    public bool AllowAllUsers { get; set; }

    [JsonPropertyName("allowedUserIds")]
    public List<Guid>? AllowedUserIds { get; set; }

    /// <summary>Absent : garder le réglage actuel.</summary>
    [JsonPropertyName("syncReading")]
    public bool? SyncReading { get; set; }

    [JsonPropertyName("homeShelves")]
    public List<string>? HomeShelves { get; set; }

    [JsonPropertyName("homeOrders")]
    public Dictionary<string, int>? HomeOrders { get; set; }
}

public sealed class SignInInput
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("jellyfinUrl")]
    public string? JellyfinUrl { get; set; }

    [JsonPropertyName("mangarrUrl")]
    public string? MangarrUrl { get; set; }
}

/// <summary>Réglages du plugin. La clé API est enregistrée mais jamais renvoyée.</summary>
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Mangarr/Admin")]
public class MangarrAdminController : ApiBase
{
    private readonly MangarrClient _client;
    private readonly AccountStore _store;
    private readonly AccountService _accounts;
    private readonly SignInSetup _signIn;

    public MangarrAdminController(MangarrClient client, AccountStore store, AccountService accounts, SignInSetup signIn, IUserManager users)
        : base(users)
    {
        _client = client;
        _store = store;
        _accounts = accounts;
        _signIn = signIn;
    }

    [HttpGet("Settings")]
    public ActionResult GetSettings()
    {
        var configuration = Plugin.Instance!.Configuration;
        return Json(new
        {
            url = configuration.MangarrUrl,
            hasApiKey = !string.IsNullOrEmpty(_store.ApiKey),
            groupId = configuration.GroupId,
            allowAllUsers = configuration.AllowAllUsers,
            syncReading = configuration.SyncReading,
            homeShelves = configuration.HomeShelves,
            homeOrders = DiscoverService.Shelves.ToDictionary(s => s, configuration.OrderOf),
            homeSections = new { available = HomeSectionsService.Registered, managed = HomeSectionsService.Managed },
            pageAvailable = WebInjectionService.Registered,
            signIn = new
            {
                enabled = configuration.SignInEnabled,
                jellyfinUrl = configuration.JellyfinUrl,
                mangarrUrl = Uri.TryCreate(configuration.SignInRedirectUri, UriKind.Absolute, out var redirect) ? redirect.GetLeftPart(UriPartial.Authority) : string.Empty
            },
            users = Users.GetUsers().OrderBy(u => u.Username, StringComparer.CurrentCultureIgnoreCase).Select(u =>
            {
                var account = _store.Get(u.Id);
                return new
                {
                    id = u.Id,
                    name = u.Username,
                    allowed = configuration.AllowedUserIds.Contains(u.Id),
                    accountState = account?.State.ToString().ToLowerInvariant() ?? "none",
                    accountName = account?.Username
                };
            }).ToList()
        });
    }

    /// <summary>Vérifie la connexion et renvoie les groupes, sans rien enregistrer.</summary>
    [HttpPost("Test")]
    public async Task<ActionResult> Test([FromBody] ConnectionInput input, CancellationToken ct) =>
        Json((await GroupsAsync(input, ct).ConfigureAwait(false)).Select(g => new
        {
            id = g.Id,
            name = g.Name,
            usable = !g.IsAdmins && g.CanRequest,
            isAdmins = g.IsAdmins,
            autoApprove = g.AutoApproveRequests
        }).ToList());

    [HttpPut("Settings")]
    public async Task<ActionResult> SaveSettings([FromBody] SettingsInput input, CancellationToken ct)
    {
        var group = (await GroupsAsync(input, ct).ConfigureAwait(false)).Find(g => g.Id == input.GroupId);
        if (group is not { IsAdmins: false, CanRequest: true })
        {
            throw new MangarrException(400, "bad_group", "Choisis un groupe Mangarr qui peut demander des séries, autre que les administrateurs.");
        }

        if (!string.IsNullOrWhiteSpace(input.ApiKey))
        {
            _store.SetApiKey(input.ApiKey.Trim());
        }

        var plugin = Plugin.Instance!;
        plugin.Configuration.MangarrUrl = input.Url!.Trim().TrimEnd('/');
        plugin.Configuration.GroupId = input.GroupId;
        plugin.Configuration.AllowAllUsers = input.AllowAllUsers;
        plugin.Configuration.AllowedUserIds = input.AllowedUserIds?.Distinct().ToArray() ?? [];
        plugin.Configuration.SyncReading = input.SyncReading ?? plugin.Configuration.SyncReading;
        plugin.Configuration.HomeShelves = DiscoverService.Shelves.Where(s => input.HomeShelves?.Contains(s) == true).ToArray();
        if (input.HomeOrders is { } orders)
        {
            plugin.Configuration.HomeOrders = DiscoverService.Shelves
                .Select(s => new HomeShelfOrder { Shelf = s, Order = Math.Clamp(orders.GetValueOrDefault(s, plugin.Configuration.OrderOf(s)), 0, PluginConfiguration.MaxOrder) })
                .ToArray();
        }

        plugin.SaveConfiguration();
        _accounts.ForgetSessions();
        return NoContent();
    }

    /// <summary>Active ou coupe la connexion à Mangarr avec le compte Jellyfin.</summary>
    [HttpPut("SignIn")]
    public async Task<ActionResult> SetSignIn([FromBody] SignInInput input, CancellationToken ct)
    {
        await (input.Enabled ? _signIn.EnableAsync(input.JellyfinUrl, input.MangarrUrl, ct) : _signIn.DisableAsync(ct)).ConfigureAwait(false);
        return NoContent();
    }

    [HttpPost("Users/{userId:guid}/{operation:regex(^(link|separate|repair)$)}")]
    public async Task<ActionResult> ResolveAccount([FromRoute] Guid userId, [FromRoute] string operation, CancellationToken ct)
    {
        if (FindUser(userId) is not { } user)
        {
            return NotFound();
        }

        await (operation switch
        {
            "link" => _accounts.LinkExistingAsync(user, Users.GetUsers().Select(u => u.Id).ToHashSet(), ct),
            "separate" => _accounts.CreateSeparateAsync(user, ct),
            _ => _accounts.RepairAsync(user, ct)
        }).ConfigureAwait(false);
        return NoContent();
    }

    private Task<List<MangarrGroup>> GroupsAsync(ConnectionInput input, CancellationToken ct)
    {
        if (!MangarrClient.TryParseUrl(input.Url, out _))
        {
            throw new MangarrException(400, "bad_url", "L'adresse doit ressembler à http://192.168.1.10:8787.");
        }

        var key = string.IsNullOrWhiteSpace(input.ApiKey) ? null : input.ApiKey.Trim();
        return _client.AdminAsync<List<MangarrGroup>>(HttpMethod.Get, "api/v1/groups", null, ct, input.Url, key);
    }
}

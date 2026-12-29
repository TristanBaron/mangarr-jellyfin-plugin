using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mangarr.Accounts;

/// <summary>Identité Jellyfin à l'origine d'un appel.</summary>
public sealed record JellyfinUser(Guid Id, string Name);

/// <summary>Fait correspondre chaque utilisateur Jellyfin à son propre compte Mangarr et appelle Mangarr en son nom.</summary>
public sealed partial class AccountService
{
    private const string UsersPath = "api/v1/users";

    private readonly MangarrClient _client;
    private readonly AccountStore _store;
    private readonly Func<PluginConfiguration> _configuration;
    private readonly ILogger<AccountService> _logger;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<Guid, string> _sessions = new();

    public AccountService(MangarrClient client, AccountStore store, Func<PluginConfiguration> configuration, ILogger<AccountService> logger)
    {
        _client = client;
        _store = store;
        _configuration = configuration;
        _logger = logger;
    }

    /// <summary>Mangarr refuse les espaces, les deux-points et les barres obliques, et coupe les noms au « @ » à la connexion.</summary>
    public static string ToMangarrName(string name)
    {
        var clean = Forbidden().Replace(name.Trim(), "-").Trim('-');
        return clean.Length == 0 ? "utilisateur" : clean;
    }

    public async Task<T> CallAsync<T>(JellyfinUser user, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var response = await SendAsync(user, method, path, body, ct).ConfigureAwait(false);
        return await MangarrClient.ReadAsync<T>(response, ct).ConfigureAwait(false);
    }

    public async Task<CoverImage> ImageAsync(JellyfinUser user, string path, CancellationToken ct)
    {
        using var response = await SendAsync(user, HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await MangarrClient.ErrorAsync(response, ct).ConfigureAwait(false);
        }

        // Uniquement des images inertes : un SVG ou une page HTML s'exécuterait avec les droits de Jellyfin.
        var type = response.Content.Headers.ContentType?.MediaType;
        return type is "image/jpeg" or "image/png" or "image/webp" or "image/gif" or "image/avif"
            ? new CoverImage(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false), type)
            : throw new MangarrException(502, "not_image", "Mangarr n'a pas renvoyé d'image.");
    }

    public void ForgetSessions() => _sessions.Clear();

    private async Task<HttpResponseMessage> SendAsync(JellyfinUser user, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var cookie = await SessionAsync(user, null, ct).ConfigureAwait(false);
        var response = await _client.SessionAsync(method, path, body, cookie, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose(); // session expirée ou révoquée : une seule reconnexion
            cookie = await SessionAsync(user, cookie, ct).ConfigureAwait(false);
            response = await _client.SessionAsync(method, path, body, cookie, ct).ConfigureAwait(false);
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            throw new MangarrException(502, "session_refused", "Mangarr refuse la session de ton compte.");
        }

        return response;
    }

    /// <summary>Lie le compte existant du même nom, en remplaçant son mot de passe. Refusé pour un administrateur Mangarr.</summary>
    /// <param name="existing">Tous les utilisateurs de Jellyfin : le lien d'une personne supprimée ne bloque pas le compte.</param>
    public Task LinkExistingAsync(JellyfinUser user, IReadOnlySet<Guid> existing, CancellationToken ct) => LockedAsync(user, async () =>
    {
        if (_store.Get(user.Id) is not { State: AccountState.Conflict } conflict)
        {
            throw new MangarrException(409, "no_conflict", "Il n'y a pas de compte à lier pour cet utilisateur.");
        }

        var account = Find(await UsersAsync(ct).ConfigureAwait(false), conflict.Username);
        if (account is null)
        {
            _store.Set(user.Id, null); // le compte gênant a disparu : il sera créé à la prochaine utilisation
            return;
        }

        var groups = await _client.AdminAsync<List<MangarrGroup>>(HttpMethod.Get, "api/v1/groups", null, ct).ConfigureAwait(false);
        if (groups.Find(g => g.Id == account.GroupId) is not { IsAdmins: false })
        {
            throw new MangarrException(409, "admin_account", "Ce compte est administrateur de Mangarr. Crée plutôt un compte séparé.");
        }

        _store.Release(account.Id, existing);
        if (_store.IsLinkedToOther(account.Id, user.Id))
        {
            throw new MangarrException(409, "already_linked", "Ce compte est déjà lié à un autre utilisateur Jellyfin.");
        }

        await ResetPasswordAsync(user, account, ct).ConfigureAwait(false);
    }, ct);

    /// <summary>Crée un compte distinct quand le nom est déjà pris.</summary>
    public Task CreateSeparateAsync(JellyfinUser user, CancellationToken ct) => LockedAsync(user, async () =>
    {
        if (_store.Get(user.Id) is not { State: AccountState.Conflict })
        {
            throw new MangarrException(409, "no_conflict", "Cet utilisateur n'a pas besoin d'un compte séparé.");
        }

        var users = await UsersAsync(ct).ConfigureAwait(false);
        var root = ToMangarrName(user.Name) + "-jellyfin";
        var name = root;
        for (var i = 2; Find(users, name) is not null; i++)
        {
            name = $"{root}-{i}";
        }

        await CreateAsync(user, name, ct).ConfigureAwait(false);
    }, ct);

    /// <summary>Redonne un mot de passe technique au compte déjà lié.</summary>
    public Task RepairAsync(JellyfinUser user, CancellationToken ct) => LockedAsync(user, async () =>
    {
        if (_store.Get(user.Id) is not { State: not AccountState.Conflict } account)
        {
            throw new MangarrException(409, "no_account", "Cet utilisateur n'a pas de compte lié.");
        }

        var existing = (await UsersAsync(ct).ConfigureAwait(false)).Find(u => IsSame(u, account));
        if (existing is null)
        {
            _store.Set(user.Id, null);
            _sessions.TryRemove(user.Id, out _);
            return;
        }

        await ResetPasswordAsync(user, existing, ct).ConfigureAwait(false);
    }, ct);

    /// <summary>Compte lié à la personne, créé au besoin, après avoir vérifié auprès de Mangarr qu'il est toujours le sien.</summary>
    public async Task<MangarrAccount> VerifiedAsync(JellyfinUser user, CancellationToken ct)
    {
        MangarrAccount? verified = null;
        await LockedAsync(user, async () =>
        {
            var account = _store.Get(user.Id) ?? await FirstUseAsync(user, ct).ConfigureAwait(false);
            if (account.State == AccountState.Conflict)
            {
                throw ConflictError();
            }

            if (!(await UsersAsync(ct).ConfigureAwait(false)).Exists(u => IsSame(u, account)))
            {
                _store.Set(user.Id, account with { State = AccountState.Broken });
                throw BrokenError();
            }

            verified = account;
        }, ct).ConfigureAwait(false);
        return verified!;
    }

    [GeneratedRegex(@"[\s:/@]+")]
    private static partial Regex Forbidden();

    private static MangarrUser? Find(List<MangarrUser> users, string name) =>
        users.Find(u => string.Equals(u.Username, name, StringComparison.OrdinalIgnoreCase));

    // Le nom est vérifié aussi : après une réinstallation de Mangarr, le même numéro peut désigner quelqu'un d'autre.
    public static bool IsSame(MangarrUser user, MangarrAccount account) =>
        user.Id == account.MangarrUserId && string.Equals(user.Username, account.Username, StringComparison.OrdinalIgnoreCase);

    private static string NewPassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public Task<List<MangarrUser>> UsersAsync(CancellationToken ct) =>
        _client.AdminAsync<List<MangarrUser>>(HttpMethod.Get, UsersPath, null, ct);

    private async Task LockedAsync(JellyfinUser user, Func<Task> action, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(user.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string> SessionAsync(JellyfinUser user, string? refused, CancellationToken ct)
    {
        var cookie = string.Empty;
        await LockedAsync(user, async () =>
        {
            if (_sessions.TryGetValue(user.Id, out var current) && current != refused)
            {
                cookie = current;
                return;
            }

            var account = _store.Get(user.Id) ?? await FirstUseAsync(user, ct).ConfigureAwait(false);
            cookie = account.State switch
            {
                AccountState.Ready => await LoginAsync(user, account, ct).ConfigureAwait(false),
                AccountState.Conflict => throw ConflictError(),
                _ => throw BrokenError()
            };
            _sessions[user.Id] = cookie;
        }, ct).ConfigureAwait(false);
        return cookie;
    }

    private async Task<MangarrAccount> FirstUseAsync(JellyfinUser user, CancellationToken ct)
    {
        var name = ToMangarrName(user.Name);
        if (Find(await UsersAsync(ct).ConfigureAwait(false), name) is null)
        {
            return await CreateAsync(user, name, ct).ConfigureAwait(false);
        }

        // Jamais de lien automatique : le nom seul ne prouve pas que c'est la même personne.
        _logger.LogWarning("Un compte Mangarr nommé {Name} existe déjà : à résoudre dans les réglages du plugin", name);
        _store.Set(user.Id, new MangarrAccount(AccountState.Conflict, name));
        throw ConflictError();
    }

    private async Task<MangarrAccount> CreateAsync(JellyfinUser user, string name, CancellationToken ct)
    {
        var groupId = _configuration().GroupId;
        if (groupId <= 0)
        {
            throw MangarrException.NotConfigured();
        }

        var password = NewPassword();
        // Sans annulation : un compte créé mais non enregistré deviendrait un faux conflit.
        MangarrUser created;
        try
        {
            created = await _client.AdminAsync<MangarrUser>(
                HttpMethod.Post,
                UsersPath,
                new { username = name, password, displayName = user.Name, groupId },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (MangarrException e) when (e.Code == "refused")
        {
            // Le plus souvent, le groupe choisi n'existe plus : le détail de Mangarr n'aide que l'administrateur.
            _logger.LogWarning("Mangarr refuse de créer le compte {Name} dans le groupe {GroupId} : {Reason}", name, groupId, e.Message);
            throw new MangarrException(409, "account_refused", "Ton compte Mangarr n'a pas pu être créé. Un administrateur doit vérifier le groupe choisi dans les réglages du plugin.", e);
        }

        var account = new MangarrAccount(AccountState.Ready, created.Username, created.Id, password, Fresh: true);
        _store.Set(user.Id, account);
        _sessions.TryRemove(user.Id, out _);
        _logger.LogInformation("Compte Mangarr {Name} créé", created.Username);
        return account;
    }

    private async Task ResetPasswordAsync(JellyfinUser user, MangarrUser existing, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var password = NewPassword();
        await _client.AdminAsync<NoContent>(HttpMethod.Post, $"{UsersPath}/{existing.Id}/password", new { password }, CancellationToken.None).ConfigureAwait(false);
        _store.Set(user.Id, new MangarrAccount(AccountState.Ready, existing.Username, existing.Id, password, _store.Get(user.Id)?.Fresh == true));
        _sessions.TryRemove(user.Id, out _);
        _logger.LogInformation("Compte Mangarr {Name} lié", existing.Username);
    }

    private async Task<string> LoginAsync(JellyfinUser user, MangarrAccount account, CancellationToken ct)
    {
        using var response = await _client.LoginAsync(account.Username, account.Password!, ct).ConfigureAwait(false);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                // Mémorisé pour ne pas réessayer en boucle : Mangarr bloque l'adresse après plusieurs échecs.
                _store.Set(user.Id, account with { State = AccountState.Broken });
                _logger.LogWarning("Mangarr refuse le mot de passe technique de {Name}", account.Username);
                throw BrokenError();
            case HttpStatusCode.Forbidden:
                throw new MangarrException(403, "login_forbidden", "Ton compte Mangarr est désactivé, ou la connexion par mot de passe est coupée dans Mangarr.");
        }

        await MangarrClient.ReadAsync<NoContent>(response, ct).ConfigureAwait(false);
        var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Select(v => v.Split(';', 2)[0]).FirstOrDefault(v => v.StartsWith("mangarr_session=", StringComparison.Ordinal))
            : null;
        return cookie ?? throw new MangarrException(502, "not_mangarr", "Mangarr n'a pas ouvert de session.");
    }

    private static MangarrException ConflictError() =>
        new(409, "account_conflict", "Un compte Mangarr porte déjà ton nom. Un administrateur doit le confirmer dans les réglages du plugin.");

    private static MangarrException BrokenError() =>
        new(409, "account_broken", "Le lien avec ton compte Mangarr est rompu. Un administrateur doit le réparer dans les réglages du plugin.");
}

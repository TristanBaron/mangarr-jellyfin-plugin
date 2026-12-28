using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Plugin.Mangarr.SignIn;

/// <summary>Refus du point d'accès « token », au format attendu par OAuth.</summary>
public sealed class TokenException(string error) : Exception(error)
{
    public string Error { get; } = error;
}

/// <summary>
/// Fournisseur OpenID Connect réduit à un seul client, Mangarr : code d'autorisation, PKCE et jeton d'identité.
/// L'identité transmise est celle du compte Mangarr lié à la personne, jamais son nom Jellyfin.
/// </summary>
public sealed class SignInService : IDisposable
{
    public const string ClientId = "mangarr";
    public const string BasePath = "/Mangarr/Oidc";

    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(5);

    private readonly Func<PluginConfiguration> _configuration;
    private readonly AccountStore _store;
    private readonly AccountService _accounts;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Grant> _grants = new();

    // Clé renouvelée à chaque démarrage : elle ne sert que quelques secondes, rien n'est donc écrit sur le disque.
    private readonly RSA _key = RSA.Create(2048);
    private readonly string _keyId = Random(12);

    public SignInService(Func<PluginConfiguration> configuration, AccountStore store, AccountService accounts, TimeProvider time)
    {
        _configuration = configuration;
        _store = store;
        _accounts = accounts;
        _time = time;
    }

    public bool Enabled => _configuration().SignInEnabled && !string.IsNullOrEmpty(_store.ClientSecret);

    private string Issuer => IssuerFor(_configuration().JellyfinUrl);

    public static string IssuerFor(string jellyfinUrl) => jellyfinUrl.TrimEnd('/') + BasePath;

    public static string Random(int bytes) => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(bytes));

    public object Discovery() => new Dictionary<string, object>
    {
        ["issuer"] = Issuer,
        ["authorization_endpoint"] = Issuer + "/Authorize",
        ["token_endpoint"] = Issuer + "/Token",
        ["jwks_uri"] = Issuer + "/Keys",
        ["response_types_supported"] = new[] { "code" },
        ["grant_types_supported"] = new[] { "authorization_code" },
        ["subject_types_supported"] = new[] { "public" },
        ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
        ["scopes_supported"] = new[] { "openid", "profile" },
        ["token_endpoint_auth_methods_supported"] = new[] { "client_secret_basic", "client_secret_post" },
        ["code_challenge_methods_supported"] = new[] { "S256" }
    };

    public object Keys()
    {
        var key = _key.ExportParameters(false);
        return new
        {
            keys = new[]
            {
                new { kty = "RSA", use = "sig", alg = "RS256", kid = _keyId, n = WebEncoders.Base64UrlEncode(key.Modulus!), e = WebEncoders.Base64UrlEncode(key.Exponent!) }
            }
        };
    }

    /// <summary>Vérifie la demande de Mangarr, puis donne l'adresse de Jellyfin où la personne la confirme.</summary>
    public string ConfirmationUrl(string query)
    {
        Parse(query);
        return $"{_configuration().JellyfinUrl.TrimEnd('/')}/web/index.html?mangarrSignIn={Uri.EscapeDataString(query)}";
    }

    /// <summary>Confirme la connexion et donne l'adresse de Mangarr où renvoyer le navigateur.</summary>
    public async Task<string> ApproveAsync(JellyfinUser user, string query, CancellationToken ct)
    {
        var request = Parse(query);
        var account = await _accounts.VerifiedAsync(user, ct).ConfigureAwait(false);
        if (!IsUnambiguous(account.Username))
        {
            throw new MangarrException(409, "unsafe_name", "Le nom de ton compte Mangarr ne permet pas cette connexion. Demande à un administrateur d'en créer un autre.");
        }

        var now = _time.GetUtcNow();
        foreach (var (old, grant) in _grants)
        {
            if (grant.Expires <= now)
            {
                _grants.TryRemove(old, out _);
            }
        }

        var code = Random(32);
        _grants[code] = new Grant(request, account, user.Name, now + CodeLifetime);
        return QueryHelpers.AddQueryString(request.RedirectUri, new Dictionary<string, string?> { ["code"] = code, ["state"] = request.State });
    }

    /// <summary>Échange un code, utilisable une seule fois, contre un jeton d'identité.</summary>
    public object Exchange(string? clientId, string? clientSecret, IReadOnlyDictionary<string, StringValues> form)
    {
        var expected = _store.ClientSecret;
        if (!Enabled || clientId != ClientId || expected is null || !Same(clientSecret, expected))
        {
            throw new TokenException("invalid_client");
        }

        if (One(form, "grant_type") != "authorization_code")
        {
            throw new TokenException("unsupported_grant_type");
        }

        var now = _time.GetUtcNow();
        if (One(form, "code") is not { } code || !_grants.TryRemove(code, out var grant) || grant.Expires <= now
            || One(form, "redirect_uri") != grant.Request.RedirectUri
            || One(form, "code_verifier") is not { } verifier
            || !Same(WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(verifier))), grant.Request.Challenge))
        {
            throw new TokenException("invalid_grant");
        }

        return new Dictionary<string, object>
        {
            ["access_token"] = Random(32), // exigé par le protocole, n'ouvre aucun accès
            ["token_type"] = "Bearer",
            ["expires_in"] = (int)TokenLifetime.TotalSeconds,
            ["id_token"] = IdToken(grant, now)
        };
    }

    /// <summary>
    /// Mangarr coupe le nom reçu au « @ », le limite à 64 octets et remplace certains caractères. Un nom qu'il
    /// modifierait pourrait désigner le compte de quelqu'un d'autre : il est refusé.
    /// </summary>
    public static bool IsUnambiguous(string name) =>
        name.Length > 0 && Encoding.UTF8.GetByteCount(name) <= 64 && name[0] != '-' && name[^1] != '-'
        && !name.Any(c => c is '@' or ':' or '/' || char.IsWhiteSpace(c) || char.IsControl(c));

    public void Dispose() => _key.Dispose();

    private static bool Same(string? a, string b) =>
        a is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string? One(IReadOnlyDictionary<string, StringValues> values, string name) =>
        values.TryGetValue(name, out var value) && value.Count == 1 && !string.IsNullOrEmpty(value[0]) ? value[0] : null;

    private static string Encode(object value) => WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(value));

    [DoesNotReturn]
    private static void Refuse(string message) => throw new MangarrException(400, "bad_sign_in", message);

    private Request Parse(string query)
    {
        if (!Enabled)
        {
            throw new MangarrException(404, "sign_in_disabled", "La connexion avec Jellyfin n'est pas activée.");
        }

        var values = QueryHelpers.ParseQuery(query);
        var redirect = One(values, "redirect_uri");
        if (One(values, "client_id") != ClientId || One(values, "response_type") != "code"
            || One(values, "scope")?.Split(' ').Contains("openid") != true)
        {
            Refuse("Cette demande de connexion ne vient pas de Mangarr.");
        }

        if (redirect is null || redirect != _configuration().SignInRedirectUri)
        {
            Refuse("Mangarr a été ouvert avec une adresse inattendue. Ouvre-le avec l'adresse indiquée dans les réglages du plugin.");
        }

        if (One(values, "state") is not { Length: <= 512 } state || One(values, "nonce") is not { Length: <= 512 } nonce
            || One(values, "code_challenge") is not { Length: 43 } challenge || One(values, "code_challenge_method") != "S256")
        {
            throw new MangarrException(400, "bad_sign_in", "La demande de connexion est incomplète. Recommence depuis Mangarr.");
        }

        return new Request(redirect, state, nonce, challenge);
    }

    private string IdToken(Grant grant, DateTimeOffset now)
    {
        var content = Encode(new { alg = "RS256", typ = "JWT", kid = _keyId }) + "." + Encode(new Dictionary<string, object>
        {
            ["iss"] = Issuer,
            ["sub"] = $"mangarr-{grant.Account.MangarrUserId}",
            ["aud"] = ClientId,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = (now + TokenLifetime).ToUnixTimeSeconds(),
            ["nonce"] = grant.Request.Nonce,
            ["preferred_username"] = grant.Account.Username,
            ["name"] = grant.DisplayName,
            ["groups"] = Array.Empty<string>()
        });
        return content + "." + WebEncoders.Base64UrlEncode(_key.SignData(Encoding.ASCII.GetBytes(content), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private sealed record Request(string RedirectUri, string State, string Nonce, string Challenge);

    private sealed record Grant(Request Request, MangarrAccount Account, string DisplayName, DateTimeOffset Expires);
}

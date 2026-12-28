using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;

namespace Jellyfin.Plugin.Mangarr.SignIn;

public sealed record MangarrSso(bool Enabled, string? Issuer, string? RedirectUrl);

public sealed record MangarrGeneral(string? PublicUrl);

/// <summary>Active ou coupe « Se connecter avec Jellyfin » dans Mangarr et dans le plugin en même temps.</summary>
public sealed class SignInSetup(MangarrClient client, AccountStore store, Func<PluginConfiguration> configuration, Action save)
{
    private const string SsoPath = "api/v1/settings/sso";

    public async Task EnableAsync(string? jellyfinUrl, string? mangarrUrl, CancellationToken ct)
    {
        if (!MangarrClient.TryParseUrl(jellyfinUrl, out var jellyfin))
        {
            throw new MangarrException(400, "bad_url", "L'adresse de Jellyfin doit ressembler à http://192.168.1.10:8096.");
        }

        var issuer = SignInService.IssuerFor(jellyfin.AbsoluteUri);
        var current = await client.AdminAsync<MangarrSso>(HttpMethod.Get, SsoPath, null, ct).ConfigureAwait(false);
        if (current.Enabled && !IsOurs(current.Issuer))
        {
            throw new MangarrException(409, "other_provider", "Mangarr utilise déjà une autre connexion externe. Désactive-la d'abord dans Mangarr (Settings → Single sign-on).");
        }

        var general = await client.AdminAsync<MangarrGeneral>(HttpMethod.Get, "api/v1/settings/general", null, ct).ConfigureAwait(false);
        var redirect = RedirectUri(current.RedirectUrl, general.PublicUrl, mangarrUrl);

        if (string.IsNullOrEmpty(store.ClientSecret))
        {
            store.SetClientSecret(SignInService.Random(32));
        }

        // Mangarr contrôle Jellyfin en enregistrant : le plugin doit déjà répondre à ce moment-là.
        var settings = configuration();
        var before = (settings.SignInEnabled, settings.JellyfinUrl, settings.SignInRedirectUri);
        (settings.SignInEnabled, settings.JellyfinUrl, settings.SignInRedirectUri) = (true, jellyfin.AbsoluteUri.TrimEnd('/'), redirect);
        try
        {
            await client.AdminAsync<NoContent>(HttpMethod.Put, SsoPath, Body(true, issuer, store.ClientSecret!), CancellationToken.None).ConfigureAwait(false);
        }
        catch (MangarrException e)
        {
            (settings.SignInEnabled, settings.JellyfinUrl, settings.SignInRedirectUri) = before;
            throw e.Code == "refused"
                ? new MangarrException(400, "jellyfin_unreachable", $"Mangarr n'arrive pas à joindre Jellyfin à cette adresse. ({e.Message})", e)
                : e;
        }

        save();
    }

    public async Task DisableAsync(CancellationToken ct)
    {
        var current = await client.AdminAsync<MangarrSso>(HttpMethod.Get, SsoPath, null, ct).ConfigureAwait(false);
        if (current.Enabled && IsOurs(current.Issuer))
        {
            await client.AdminAsync<NoContent>(HttpMethod.Put, SsoPath, Body(false, current.Issuer!, string.Empty), CancellationToken.None).ConfigureAwait(false);
        }

        configuration().SignInEnabled = false;
        save();
    }

    private static bool IsOurs(string? issuer) => issuer?.TrimEnd('/').EndsWith(SignInService.BasePath, StringComparison.Ordinal) == true;

    /// <summary>Mangarr utilise son adresse publique si elle est renseignée, sinon celle ouverte dans le navigateur.</summary>
    private static string RedirectUri(string? returned, string? publicUrl, string? opened)
    {
        if (!Uri.TryCreate(returned, UriKind.Absolute, out var callback))
        {
            throw new MangarrException(502, "not_mangarr", "Mangarr n'a pas indiqué son adresse de retour.");
        }

        if (!string.IsNullOrWhiteSpace(publicUrl))
        {
            return returned!;
        }

        return MangarrClient.TryParseUrl(opened, out var address)
            ? address.GetLeftPart(UriPartial.Authority) + callback.AbsolutePath
            : throw new MangarrException(400, "bad_url", "L'adresse de Mangarr doit ressembler à http://192.168.1.10:8787.");
    }

    private static object Body(bool enabled, string issuer, string clientSecret) => new
    {
        enabled,
        issuer,
        clientId = SignInService.ClientId,
        clientSecret, // vide : Mangarr garde celui enregistré
        scopes = new[] { "openid", "profile" },
        buttonLabel = "Se connecter avec Jellyfin",
        usernameClaim = "preferred_username",
        groupsClaim = "groups",
        groups = Array.Empty<object>(),
        onlyMapped = false,
        createUsers = false, // les comptes sont créés par le plugin, dans le groupe choisi
        linkByUsername = true, // sûr ici : le plugin n'envoie que le nom d'un compte déjà lié à la personne
        passwordLogin = true // le plugin se connecte lui-même par mot de passe
    };
}

using Jellyfin.Plugin.Mangarr.Mangarr;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Mangarr.Configuration;

/// <summary>
/// Réglages non sensibles. La clé API et les mots de passe techniques sont dans
/// <see cref="Accounts.AccountStore"/>, hors de portée de l'API de configuration de Jellyfin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Adresse de Mangarr vue depuis le serveur Jellyfin.</summary>
    public string MangarrUrl { get; set; } = string.Empty;

    /// <summary>Groupe Mangarr des comptes créés par le plugin.</summary>
    public long GroupId { get; set; }

    /// <summary>Autorise tous les utilisateurs Jellyfin à faire des demandes.</summary>
    public bool AllowAllUsers { get; set; }

    /// <summary>Garde la même progression de lecture dans Jellyfin et dans Mangarr.</summary>
    public bool SyncReading { get; set; } = true;

    /// <summary>Permet d'ouvrir Mangarr avec son compte Jellyfin.</summary>
    public bool SignInEnabled { get; set; }

    /// <summary>Adresse de Jellyfin, valable pour les navigateurs et pour Mangarr.</summary>
    public string JellyfinUrl { get; set; } = string.Empty;

    /// <summary>Seule adresse de Mangarr vers laquelle renvoyer une connexion confirmée.</summary>
    public string SignInRedirectUri { get; set; } = string.Empty;

    /// <summary>Utilisateurs Jellyfin autorisés quand <see cref="AllowAllUsers"/> est désactivé.</summary>
#pragma warning disable CA1819 // Le sérialiseur XML de Jellyfin a besoin d'un tableau modifiable.
    public Guid[] AllowedUserIds { get; set; } = [];

    /// <summary>Rangées de Discover affichées sur l'accueil de Jellyfin.</summary>
    public string[] HomeShelves { get; set; } = [DiscoverService.Popular];
#pragma warning restore CA1819

    /// <summary>Nombre de sections de l'accueil placées avant celles des mangas.</summary>
    public int HomePosition { get; set; } = 3;

    public bool IsAllowed(Guid userId) => AllowAllUsers || AllowedUserIds.Contains(userId);
}

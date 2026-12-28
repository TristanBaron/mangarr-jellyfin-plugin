namespace Jellyfin.Plugin.Mangarr.Mangarr;

/// <summary>Erreur destinée à l'interface : un code stable et un message lisible.</summary>
public class MangarrException : Exception
{
    public MangarrException(int status, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
    }

    /// <summary>Statut HTTP renvoyé au navigateur (jamais 401, réservé à la session Jellyfin).</summary>
    public int Status { get; }

    public string Code { get; }

    public static MangarrException NotConfigured() =>
        new(503, "not_configured", "Le plugin Mangarr n'est pas encore configuré.");
}

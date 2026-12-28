using Jellyfin.Plugin.Mangarr.Accounts;

namespace Jellyfin.Plugin.Mangarr.Mangarr;

public sealed record ReadingStatus(bool Enabled, string? PublicUrl);

public sealed record ReadingKey(long Id, string? Comment, string? LastClient, DateTime CreatedAt, DateTime? LastUsedAt);

public sealed record NewReadingKey(long Id, string Key);

/// <param name="Address">Adresse choisie dans Mangarr pour les applications, vide si l'administrateur ne l'a pas renseignée.</param>
public sealed record ReadingView(bool Enabled, string Address, IReadOnlyList<ReadingKey> Keys);

/// <summary>Clés des applications de lecture (Paperback, Mihon…), rattachées au compte Mangarr de la personne.</summary>
public sealed class ReadingService(AccountService accounts)
{
    private const string KeysPath = "api/v1/reading/keys";

    public async Task<ReadingView> GetAsync(JellyfinUser user, CancellationToken ct)
    {
        var status = await accounts.CallAsync<ReadingStatus>(user, HttpMethod.Get, "api/v1/reading/status", null, ct).ConfigureAwait(false);
        var keys = await accounts.CallAsync<List<ReadingKey>>(user, HttpMethod.Get, KeysPath, null, ct).ConfigureAwait(false);
        return new ReadingView(status.Enabled, status.PublicUrl?.Trim() ?? string.Empty, keys);
    }

    /// <summary>La clé complète n'est donnée que cette fois : ni Mangarr ni le plugin ne la conservent.</summary>
    public Task<NewReadingKey> CreateKeyAsync(JellyfinUser user, string name, CancellationToken ct) =>
        accounts.CallAsync<NewReadingKey>(user, HttpMethod.Post, KeysPath, new { comment = name }, ct);

    public Task DeleteKeyAsync(JellyfinUser user, long keyId, CancellationToken ct) =>
        accounts.CallAsync<NoContent>(user, HttpMethod.Delete, $"{KeysPath}/{keyId}", null, ct);
}

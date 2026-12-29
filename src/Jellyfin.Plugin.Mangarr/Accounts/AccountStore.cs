using System.Text.Json;

namespace Jellyfin.Plugin.Mangarr.Accounts;

public enum AccountState
{
    /// <summary>Compte lié et utilisable.</summary>
    Ready,

    /// <summary>Un compte Mangarr du même nom existe : l'administrateur doit décider.</summary>
    Conflict,

    /// <summary>Mangarr refuse le mot de passe technique : l'administrateur doit réparer le lien.</summary>
    Broken
}

/// <param name="Fresh">Compte créé par le plugin, qui n'a pas encore reçu ce que la personne a lu dans Jellyfin.</param>
public sealed record MangarrAccount(AccountState State, string Username, long MangarrUserId = 0, string? Password = null, bool Fresh = false);

/// <summary>Clé API et comptes techniques, dans un fichier lisible par le seul compte système de Jellyfin.</summary>
public sealed class AccountStore
{
    private readonly string _path;
    private readonly Lock _lock = new();
    private Data? _data;

    public AccountStore(string path) => _path = path;

    public string? ApiKey
    {
        get
        {
            lock (_lock)
            {
                return Load().ApiKey;
            }
        }
    }

    /// <summary>Secret partagé avec Mangarr pour « Se connecter avec Jellyfin ».</summary>
    public string? ClientSecret
    {
        get
        {
            lock (_lock)
            {
                return Load().ClientSecret;
            }
        }
    }

    public void SetApiKey(string value) => Change(d => d with { ApiKey = value });

    public void SetClientSecret(string value) => Change(d => d with { ClientSecret = value });

    public MangarrAccount? Get(Guid userId)
    {
        lock (_lock)
        {
            return Load().Accounts.GetValueOrDefault(userId);
        }
    }

    public bool IsLinkedToOther(long mangarrUserId, Guid userId)
    {
        lock (_lock)
        {
            return Load().Accounts.Any(a => a.Key != userId && a.Value.MangarrUserId == mangarrUserId);
        }
    }

    /// <summary>Retire les liens vers ce compte dont l'utilisateur n'existe plus dans Jellyfin.</summary>
    public void Release(long mangarrUserId, IReadOnlySet<Guid> existing) => Change(d => d with
    {
        Accounts = d.Accounts.Where(a => a.Value.MangarrUserId != mangarrUserId || existing.Contains(a.Key)).ToDictionary()
    });

    public void Set(Guid userId, MangarrAccount? account) => Change(d =>
    {
        var accounts = new Dictionary<Guid, MangarrAccount>(d.Accounts);
        if (account is null)
        {
            accounts.Remove(userId);
        }
        else
        {
            accounts[userId] = account;
        }

        return d with { Accounts = accounts };
    });

    /// <summary>Le compte a reçu la lecture de Jellyfin : Mangarr fait maintenant référence.</summary>
    public void SetFilled(Guid userId) => Change(d => d.Accounts.TryGetValue(userId, out var account)
        ? d with { Accounts = new Dictionary<Guid, MangarrAccount>(d.Accounts) { [userId] = account with { Fresh = false } } }
        : d);

    private void Change(Func<Data, Data> change)
    {
        lock (_lock)
        {
            var next = change(Load());
            Save(next);
            _data = next;
        }
    }

    // Un fichier illisible lève une erreur plutôt que d'être remplacé : il contient les liens de tous les comptes.
    private Data Load() => _data ??= File.Exists(_path)
        ? JsonSerializer.Deserialize<Data>(File.ReadAllText(_path)) ?? throw new InvalidDataException($"{_path} est vide.")
        : new Data(null, []);

    private void Save(Data data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(temporary); // les droits ne s'appliquent qu'à la création
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporary, options))
        {
            JsonSerializer.Serialize(stream, data);
            stream.Flush(true);
        }

        File.Move(temporary, _path, true);
    }

    private sealed record Data(string? ApiKey, Dictionary<Guid, MangarrAccount> Accounts, string? ClientSecret = null);
}

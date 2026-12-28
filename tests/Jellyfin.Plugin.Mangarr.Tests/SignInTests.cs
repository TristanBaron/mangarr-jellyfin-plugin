using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Jellyfin.Plugin.Mangarr.SignIn;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Jellyfin.Plugin.Mangarr.Tests;

public sealed class SignInTests : IAsyncLifetime
{
    private const string Jellyfin = "http://jellyfin.test:8096";
    private const string Verifier = "un-verificateur-de-plus-de-quarante-trois-caracteres";
    private static readonly JellyfinUser Tom = new(Guid.NewGuid(), "tom");

    private readonly string _file = Path.Combine(Path.GetTempPath(), "mangarr-tests", Guid.NewGuid() + ".json");
    private readonly PluginConfiguration _configuration = new() { GroupId = 2 };
    private readonly Clock _clock = new();
    private int _saved;
    private FakeMangarr _fake = null!;
    private AccountStore _store = null!;
    private MangarrClient _client = null!;
    private AccountService _accounts = null!;
    private SignInService _signIn = null!;
    private SignInSetup _setup = null!;

    public async Task InitializeAsync()
    {
        _fake = await FakeMangarr.StartAsync();
        _configuration.MangarrUrl = _fake.Url;
        _store = new AccountStore(_file);
        _store.SetApiKey(FakeMangarr.ApiKey);
        _client = new MangarrClient(() => _configuration, _store);
        _accounts = new AccountService(_client, _store, () => _configuration, NullLogger<AccountService>.Instance);
        _signIn = new SignInService(() => _configuration, _store, _accounts, _clock);
        _setup = new SignInSetup(_client, _store, () => _configuration, () => _saved++);
    }

    public async Task DisposeAsync()
    {
        _signIn.Dispose();
        _client.Dispose();
        await _fake.DisposeAsync();
        File.Delete(_file);
    }

    [Fact]
    public async Task LeJetonDesigneLeCompteMangarrLie()
    {
        await EnableAsync();
        var url = new Uri(await _signIn.ApproveAsync(Tom, Query(), default));
        var answer = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal("http://mangarr.test:8787/api/v1/auth/oidc/callback", url.GetLeftPart(UriPartial.Path));
        Assert.Equal("etat", answer["state"]);

        var claims = Read(Exchange(answer["code"]!));
        Assert.Equal(Jellyfin + "/Mangarr/Oidc", (string?)claims["iss"]);
        Assert.Equal("mangarr", (string?)claims["aud"]);
        Assert.Equal("nonce", (string?)claims["nonce"]);
        Assert.Equal("tom", (string?)claims["preferred_username"]);
        Assert.Equal("mangarr-10", (string?)claims["sub"]);
        Assert.Equal("tom", _fake.Users.Single(u => u.Id == 10).Name);
    }

    [Fact]
    public async Task UnCodeNeSertQuUneFoisEtPeuDeTemps()
    {
        await EnableAsync();
        var code = await CodeAsync();
        Exchange(code);
        Assert.Equal("invalid_grant", Refused(() => Exchange(code)));

        code = await CodeAsync();
        _clock.Now += TimeSpan.FromSeconds(61);
        Assert.Equal("invalid_grant", Refused(() => Exchange(code)));
    }

    [Fact]
    public async Task UnCodeVoleEstInutilisable()
    {
        await EnableAsync();
        var code = await CodeAsync();
        Assert.Equal("invalid_client", Refused(() => Exchange(code, secret: "faux")));
        Assert.Equal("invalid_client", Refused(() => Exchange(code, secret: null)));
        Assert.Equal("invalid_grant", Refused(() => Exchange(code, verifier: "autre")));
        Assert.Equal("invalid_grant", Refused(() => Exchange(code))); // consommé par l'essai précédent

        code = await CodeAsync();
        Assert.Equal("invalid_grant", Refused(() => Exchange(code, redirect: "http://ailleurs.test/")));
    }

    [Theory]
    [InlineData("redirect_uri", "http://ailleurs.test/api/v1/auth/oidc/callback")]
    [InlineData("client_id", "autre")]
    [InlineData("response_type", "token")]
    [InlineData("scope", "profile")]
    [InlineData("code_challenge_method", "plain")]
    [InlineData("code_challenge", "court")]
    [InlineData("state", "")]
    [InlineData("nonce", "")]
    public async Task UneDemandeModifieeEstRefusee(string name, string value)
    {
        await EnableAsync();
        Assert.Equal("bad_sign_in", Assert.Throws<MangarrException>(() => _signIn.ConfirmationUrl(Query((name, value)))).Code);
        Assert.Equal("bad_sign_in", (await Assert.ThrowsAsync<MangarrException>(() => _signIn.ApproveAsync(Tom, Query((name, value)), default))).Code);
        Assert.Single(_fake.Users);
    }

    [Fact]
    public async Task UnParametreRepeteEstRefuse()
    {
        await EnableAsync();
        Assert.Throws<MangarrException>(() => _signIn.ConfirmationUrl(Query() + "&redirect_uri=http%3A%2F%2Failleurs.test"));
    }

    [Fact]
    public async Task LaConfirmationSePasseDansJellyfin()
    {
        await EnableAsync();
        var url = _signIn.ConfirmationUrl(Query());
        Assert.StartsWith(Jellyfin + "/web/index.html?mangarrSignIn=", url, StringComparison.Ordinal);
        Assert.Equal(Query(), QueryHelpers.ParseQuery(new Uri(url).Query)["mangarrSignIn"]);
    }

    [Fact]
    public async Task UnNomQueMangarrCouperaitNOuvreJamaisUnAutreCompte()
    {
        // Mangarr lirait « patron@ailleurs » comme « patron », son administrateur.
        await EnableAsync();
        _fake.Users.Add(new(7, "patron@ailleurs", "x", 2));
        _store.Set(Tom.Id, new MangarrAccount(AccountState.Ready, "patron@ailleurs", 7, "x"));
        Assert.Equal("unsafe_name", (await Assert.ThrowsAsync<MangarrException>(() => _signIn.ApproveAsync(Tom, Query(), default))).Code);

        Assert.Equal("patron-ailleurs", AccountService.ToMangarrName("patron@ailleurs"));
        Assert.False(SignInService.IsUnambiguous(new string('é', 33)));
        Assert.True(SignInService.IsUnambiguous("Léa-Martin"));
    }

    [Fact]
    public async Task UnCompteEnConflitOuDisparuNePeutPasSeConnecter()
    {
        await EnableAsync();
        var patron = new JellyfinUser(Guid.NewGuid(), "patron");
        Assert.Equal("account_conflict", (await Assert.ThrowsAsync<MangarrException>(() => _signIn.ApproveAsync(patron, Query(), default))).Code);

        await CodeAsync();
        _fake.Users[1] = _fake.Users[1] with { Name = "quelquun" };
        Assert.Equal("account_broken", (await Assert.ThrowsAsync<MangarrException>(() => _signIn.ApproveAsync(Tom, Query(), default))).Code);
    }

    [Fact]
    public async Task LActivationRegleMangarr()
    {
        await EnableAsync();
        Assert.True((bool)_fake.Sso["enabled"]!);
        Assert.Equal(Jellyfin + "/Mangarr/Oidc", (string?)_fake.Sso["issuer"]);
        Assert.Equal(_store.ClientSecret, (string?)_fake.Sso["clientSecret"]);
        Assert.False((bool)_fake.Sso["createUsers"]!);
        Assert.True((bool)_fake.Sso["passwordLogin"]!);
        Assert.Equal(1, _saved);

        await _setup.DisableAsync(default);
        Assert.False((bool)_fake.Sso["enabled"]!);
        Assert.False(_signIn.Enabled);
        Assert.Equal("sign_in_disabled", Assert.Throws<MangarrException>(() => _signIn.ConfirmationUrl(Query())).Code);
    }

    [Fact]
    public async Task LAdressePubliqueDeMangarrEstPrioritaire()
    {
        _fake.PublicUrl = "https://mangas.test/mangarr";
        await EnableAsync();
        Assert.Equal("https://mangas.test/mangarr/api/v1/auth/oidc/callback", _configuration.SignInRedirectUri);
    }

    [Fact]
    public async Task UneAutreConnexionExterneNEstPasRemplacee()
    {
        _fake.Sso = new() { ["enabled"] = true, ["issuer"] = "https://authentik.test/" };
        Assert.Equal("other_provider", (await Assert.ThrowsAsync<MangarrException>(EnableAsync)).Code);
        await _setup.DisableAsync(default);
        Assert.Equal("https://authentik.test/", (string?)_fake.Sso["issuer"]);
        Assert.True((bool)_fake.Sso["enabled"]!);
    }

    [Fact]
    public async Task UnEchecDActivationNeLaisseRienActif()
    {
        _fake.SsoRefusal = "the provider's discovery document: connection refused";
        Assert.Equal("jellyfin_unreachable", (await Assert.ThrowsAsync<MangarrException>(EnableAsync)).Code);
        Assert.False(_signIn.Enabled);
        Assert.Equal(0, _saved);
    }

    [Fact]
    public async Task LesClesDeLectureSontPersonnelles()
    {
        var reading = new ReadingService(_accounts);
        var lea = new JellyfinUser(Guid.NewGuid(), "lea");
        var key = await reading.CreateKeyAsync(Tom, "iPhone", default);
        Assert.Equal("cle-complete", key.Key);

        var view = await reading.GetAsync(Tom, default);
        Assert.Equal("http://nas:25601", view.Address);
        Assert.Equal("iPhone", Assert.Single(view.Keys).Comment);
        Assert.Empty((await reading.GetAsync(lea, default)).Keys);
        await Assert.ThrowsAsync<MangarrException>(() => reading.DeleteKeyAsync(lea, key.Id, default));
        await reading.DeleteKeyAsync(Tom, key.Id, default);
        Assert.Empty((await reading.GetAsync(Tom, default)).Keys);
    }

    [Fact]
    public void UnAncienFichierDeComptesResteLisible()
    {
        File.WriteAllText(_file, """{"ApiKey":"ancienne","Accounts":{}}""");
        var store = new AccountStore(_file);
        Assert.Equal("ancienne", store.ApiKey);
        Assert.Null(store.ClientSecret);
    }

    private static string Challenge(string verifier) => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));

    private static string Refused(Action action) => Assert.Throws<TokenException>(action).Error;

    private Task EnableAsync() => _setup.EnableAsync(Jellyfin + "/", "http://mangarr.test:8787", default);

    private string Query(params (string Name, string Value)[] changes)
    {
        var values = new Dictionary<string, string?>
        {
            ["client_id"] = "mangarr",
            ["response_type"] = "code",
            ["scope"] = "openid profile",
            ["redirect_uri"] = _configuration.SignInRedirectUri,
            ["state"] = "etat",
            ["nonce"] = "nonce",
            ["code_challenge"] = Challenge(Verifier),
            ["code_challenge_method"] = "S256"
        };
        foreach (var (name, value) in changes)
        {
            values[name] = value;
        }

        return QueryHelpers.AddQueryString(string.Empty, values);
    }

    private async Task<string> CodeAsync() =>
        QueryHelpers.ParseQuery(new Uri(await _signIn.ApproveAsync(Tom, Query(), default)).Query)["code"]!;

    private Dictionary<string, object> Exchange(string code, string? secret = "", string verifier = Verifier, string? redirect = null) =>
        (Dictionary<string, object>)_signIn.Exchange("mangarr", secret == string.Empty ? _store.ClientSecret : secret, new Dictionary<string, StringValues>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirect ?? _configuration.SignInRedirectUri
        });

    private JsonNode Read(Dictionary<string, object> answer)
    {
        var parts = ((string)answer["id_token"]).Split('.');
        var key = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(_signIn.Keys()))!["keys"]![0]!;
        using var rsa = RSA.Create(new RSAParameters
        {
            Modulus = WebEncoders.Base64UrlDecode((string)key["n"]!),
            Exponent = WebEncoders.Base64UrlDecode((string)key["e"]!)
        });
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), WebEncoders.Base64UrlDecode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return JsonNode.Parse(WebEncoders.Base64UrlDecode(parts[1]))!;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}

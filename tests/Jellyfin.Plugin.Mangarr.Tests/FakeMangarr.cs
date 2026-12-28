using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mangarr.Tests;

/// <summary>Reproduit les règles de Mangarr 1.1.2 utiles au plugin.</summary>
public sealed class FakeMangarr : IAsyncDisposable
{
    public const string ApiKey = "cle-de-test";

    private readonly WebApplication _app;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _sessions = [];
    private int _next = 10;

    private FakeMangarr(WebApplication app) => _app = app;

    public string Url => _app.Urls.First();

    public List<Account> Users { get; } = [new(1, "patron", "motdepasse-patron", 1)];

    public List<(string User, long ModuleId, string Id)> Requests { get; } = [];

    /// <summary>Résultats par fournisseur, dans l'ordre de priorité ; null simule une panne.</summary>
    public List<(long Id, string Name, JsonArray? Results)> Modules { get; } = [];

    public List<string> Lookups { get; } = [];

    public int Logins { get; private set; }

    public sealed record Account(long Id, string Name, string Password, long GroupId);

    public static async Task<FakeMangarr> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var fake = new FakeMangarr(builder.Build());
        fake._app.Run(fake.HandleAsync);
        await fake._app.StartAsync();
        return fake;
    }

    public void ExpireSessions()
    {
        lock (_lock)
        {
            _sessions.Clear();
        }
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static Task Error(HttpContext c, int status, string detail)
    {
        c.Response.StatusCode = status;
        return c.Response.WriteAsJsonAsync(new { status, detail });
    }

    private async Task HandleAsync(HttpContext c)
    {
        var body = HttpMethods.IsPost(c.Request.Method) ? await JsonSerializer.DeserializeAsync<JsonObject>(c.Request.Body) : null;
        Task answer;
        lock (_lock)
        {
            answer = Answer(c, body);
        }

        await answer;
    }

    private Task Answer(HttpContext c, JsonObject? body)
    {
        var route = $"{c.Request.Method} {c.Request.Path}";
        if (route == "POST /api/v1/auth/login")
        {
            Logins++;
            var found = Users.Find(u => u.Name.Equals((string?)body!["username"], StringComparison.OrdinalIgnoreCase) && u.Password == (string?)body["password"]);
            if (found is null)
            {
                return Error(c, 401, "invalid credentials");
            }

            var token = Guid.NewGuid().ToString("N");
            _sessions[token] = found.Name;
            c.Response.Headers.SetCookie = $"mangarr_session={token}; Path=/; HttpOnly; SameSite=Lax";
            return c.Response.WriteAsJsonAsync(new { authenticated = true });
        }

        var admin = c.Request.Headers["X-Api-Key"] == ApiKey;
        string? user = null;
        if (c.Request.Cookies["mangarr_session"] is { } cookie)
        {
            _sessions.TryGetValue(cookie, out user);
        }

        if (!admin && user is null)
        {
            return Error(c, 401, "sign in");
        }

        if (route.Contains("/users", StringComparison.Ordinal) || route.Contains("/groups", StringComparison.Ordinal))
        {
            return admin ? AdminRoute(c, route, body) : Error(c, 403, "forbidden");
        }

        if (user is null)
        {
            return Error(c, 403, "sign in as a user to request series");
        }

        switch (route)
        {
            case "GET /api/v1/series/lookup":
                return Lookup(c);
            case "POST /api/v1/requests":
                if ((string?)body!["id"] == "deja-la")
                {
                    return Error(c, 409, "already in the library");
                }

                Requests.Add((user, (long)body["moduleId"]!, (string)body["id"]!));
                return c.Response.WriteAsJsonAsync(new { joined = false, request = View(Requests.Count) });
            case "GET /api/v1/requests":
                return c.Response.WriteAsJsonAsync(Requests.Select((r, i) => (r, i)).Where(x => x.r.User == user).Select(x => View(x.i + 1)));
            default:
                return Error(c, 404, "not found");
        }
    }

    private static object View(int id) => new { id, title = "Titre", status = "pending", createdAt = DateTime.UtcNow, count = 1, mine = true };

    private Task AdminRoute(HttpContext c, string route, JsonObject? body)
    {
        switch (route)
        {
            case "GET /api/v1/groups":
                return c.Response.WriteAsJsonAsync(new object[]
                {
                    new { id = 1, name = "Admins", builtin = "admins", permissions = new[] { "*" } },
                    new { id = 2, name = "Users", builtin = "users", permissions = new[] { "requests.create" } }
                });
            case "GET /api/v1/users":
                return c.Response.WriteAsJsonAsync(Users.Select(u => new { id = u.Id, username = u.Name, groupId = u.GroupId }));
            case "POST /api/v1/users":
                var name = (string)body!["username"]!;
                if (name.IndexOfAny([' ', ':', '/']) >= 0 || Users.Exists(u => u.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    return Error(c, 400, "bad username");
                }

                var created = new Account(_next++, name, (string)body["password"]!, (long)body["groupId"]!);
                Users.Add(created);
                return c.Response.WriteAsJsonAsync(new { id = created.Id, username = created.Name, groupId = created.GroupId });
            default:
                var id = long.Parse(c.Request.Path.Value!.Split('/')[4]);
                var index = Users.FindIndex(u => u.Id == id);
                Users[index] = Users[index] with { Password = (string)body!["password"]! };
                c.Response.StatusCode = 204;
                return Task.CompletedTask;
        }
    }

    private Task Lookup(HttpContext c)
    {
        long.TryParse(c.Request.Query["moduleId"], out var wanted);
        Lookups.Add(wanted == 0 ? "premier" : wanted.ToString());
        var errors = new List<string>();
        var skipped = new List<string>();
        long shown = wanted;
        JsonArray? results = null;
        foreach (var module in Modules.Where(m => wanted == 0 || m.Id == wanted))
        {
            if (module.Results is null)
            {
                errors.Add($"{module.Name}: timeout");
            }

            if (module.Results is { Count: > 0 })
            {
                shown = module.Id;
                results = module.Results;
                break;
            }

            skipped.Add(module.Name);
        }

        return c.Response.WriteAsync(new JsonObject
        {
            ["results"] = results?.DeepClone() ?? new JsonArray(),
            ["errors"] = JsonSerializer.SerializeToNode(errors),
            ["skipped"] = JsonSerializer.SerializeToNode(wanted == 0 ? skipped : []),
            ["moduleId"] = shown,
            ["modules"] = JsonSerializer.SerializeToNode(Modules.Select(m => new { id = m.Id, name = m.Name, provider = m.Name.ToLowerInvariant() }))
        }.ToJsonString());
    }
}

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

    /// <summary>Droits de tous les comptes créés par le plugin.</summary>
    public List<string> Permissions { get; } = ["requests.create"];

    /// <summary>Explication de Mangarr quand il n'a pas su ajouter une demande tout seul.</summary>
    public string RequestReason { get; set; } = "";

    public string RequestLanguage { get; set; } = "";

    public string RequestStatus { get; set; } = "pending";

    /// <summary>File de téléchargement ; null simule une panne.</summary>
    public JsonArray? Queue { get; set; } = [];

    public bool QueuePaused { get; set; }

    public List<string> QueueCalls { get; } = [];

    /// <summary>Lecture par compte et par chapitre. La série 42 a les chapitres 1 à 3, de dix pages.</summary>
    public Dictionary<(string User, long Chapter), (int Page, bool Completed)> Reads { get; } = [];

    /// <summary>Appels de lecture et d'écriture de la progression.</summary>
    public List<string> ReadCalls { get; } = [];

    public bool Down { get; set; }

    /// <summary>Nombre de pages de chaque chapitre dans le lecteur de Mangarr.</summary>
    public int Pages { get; set; } = 10;

    /// <summary>Chapitre dont l'archive est abîmée : ses pages ne se chargent jamais.</summary>
    public long DamagedChapter { get; set; }

    /// <summary>Ajouté aux numéros des chapitres de la série 42, comme quand elle est supprimée puis rajoutée.</summary>
    public long Renumbered { get; set; }

    /// <summary>Comptes désactivés dans Mangarr.</summary>
    public HashSet<string> Disabled { get; } = [];

    /// <summary>Range l'édition 43 dans un autre dossier racine, avec les mêmes noms que la série 42. Son chapitre 5 porte le numéro 1.</summary>
    public (string First, string Second)? Roots { get; set; }

    public int MissingChapters { get; set; } = 6;

    public int SeriesCalls { get; private set; }

    /// <summary>Corps des recherches dans les sources et des ajouts de séries.</summary>
    public List<JsonObject> SourceCalls { get; } = [];

    public string CoverType { get; set; } = "image/jpeg";

    public int Logins { get; private set; }

    /// <summary>Réglages de connexion externe enregistrés dans Mangarr.</summary>
    public JsonObject Sso { get; set; } = new() { ["enabled"] = false, ["issuer"] = "" };

    public string PublicUrl { get; set; } = "";

    /// <summary>Message d'erreur quand Mangarr ne joint pas le fournisseur en enregistrant.</summary>
    public string? SsoRefusal { get; set; }

    public List<(long Id, string User, string Comment)> ReadingKeys { get; } = [];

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
        var body = HttpMethods.IsPost(c.Request.Method) || HttpMethods.IsPut(c.Request.Method) ? await JsonSerializer.DeserializeAsync<JsonObject>(c.Request.Body) : null;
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

            if (Disabled.Contains(found.Name))
            {
                return Error(c, 403, "account disabled");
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

        if (route.Contains("/users", StringComparison.Ordinal) || route.Contains("/groups", StringComparison.Ordinal)
            || route.Contains("/settings/", StringComparison.Ordinal))
        {
            return admin ? AdminRoute(c, route, body) : Error(c, 403, "forbidden");
        }

        if (Down)
        {
            return Error(c, 503, "starting");
        }

        if (admin && route == "GET /api/v1/rootfolders")
        {
            return c.Response.WriteAsJsonAsync(new[] { new { id = 1, path = Roots!.Value.First }, new { id = 2, path = Roots.Value.Second } });
        }

        if (admin && route.StartsWith("GET /api/v1/series", StringComparison.Ordinal))
        {
            ReadCalls.Add(route);
            if (Roots is { } roots && (route is "GET /api/v1/series" or "GET /api/v1/series/43/chapters"))
            {
                return route.EndsWith("chapters", StringComparison.Ordinal)
                    ? c.Response.WriteAsync("""[{"id":5,"file":{"relativePath":"Titre - 1.cbz","pageCount":10},"readBy":[]}]""")
                    : c.Response.WriteAsJsonAsync(new[] { new { id = 42, path = "Titre", rootFolderId = 1 }, new { id = 43, path = "Titre", rootFolderId = 2 } });
            }

            return route switch
            {
                "GET /api/v1/series" => c.Response.WriteAsync("""[{"id":42,"path":"Titre","editions":[{"id":42},{"id":43}]},{"id":50,"path":"Ailleurs"}]"""),
                "GET /api/v1/series/43" => c.Response.WriteAsync("""{"id":43,"path":"fr/Titre"}"""),
                "GET /api/v1/series/42/chapters" => c.Response.WriteAsJsonAsync(new[] { 1L, 2, 3, 4 }.Select(number => (number, id: number + Renumbered)).Select(chapter => new
                {
                    chapter.id,
                    file = chapter.number == 4 ? null : new { relativePath = $"Titre - {chapter.number}.cbz", pageCount = 10 },
                    readBy = Reads.Where(r => r.Key.Chapter == chapter.id).Select(r => new { userId = Users.Find(u => u.Name == r.Key.User)!.Id, completed = r.Value.Completed, page = r.Value.Page })
                })),
                _ => c.Response.WriteAsync("[]")
            };
        }

        if (user is null)
        {
            return Error(c, 403, "sign in as a user to request series");
        }

        switch (route)
        {
            case "GET /api/v1/series/lookup":
                return Lookup(c);
            case "GET /api/v1/discover":
                return c.Response.WriteAsync("""
                    {"popular":[
                        {"title":"Populaire","sourceName":"Une source","thumbnailUrl":"/base/api/v1/discover/thumbnail?token=abc.def"},
                        {"title":"Piégé","thumbnailUrl":"/api/v1/discover/thumbnail?token=../../users"},
                        {"title":"Présent","existingSeriesId":4}],
                     "recommendations":[{"seriesId":7,"title":"Conseillé","genres":["Action","Drame"],"matchingGenres":["Drame"],"changedAt":"2026-12-01T00:00:00Z"}],
                     "updates":null}
                    """);
            case "GET /api/v1/series/7/cover" or "GET /api/v1/discover/thumbnail":
                c.Response.ContentType = CoverType;
                return c.Response.WriteAsync(user + c.Request.QueryString);
            case "POST /api/v1/requests":
                if ((string?)body!["id"] == "deja-la")
                {
                    return Error(c, 409, "already in the library");
                }

                Requests.Add((user, (long)body["moduleId"]!, (string)body["id"]!));
                return c.Response.WriteAsJsonAsync(new { joined = false, request = View(Requests.Count) });
            case "GET /api/v1/requests":
                return c.Response.WriteAsJsonAsync(Requests.Select((r, i) => (r, i)).Where(x => x.r.User == user).Select(x => View(x.i + 1)));
            case "GET /api/v1/auth/status":
                return c.Response.WriteAsJsonAsync(new { authenticated = true, account = new { username = user, permissions = Permissions } });
            case "GET /api/v1/queue":
                QueueCalls.Add(c.Request.QueryString.Value!);
                if (!Permissions.Contains("activity.view"))
                {
                    return Error(c, 403, "forbidden");
                }

                if (Queue is null)
                {
                    return Error(c, 500, "database is locked");
                }

                var (page, size) = (int.Parse(c.Request.Query["page"]!), int.Parse(c.Request.Query["pageSize"]!));
                return c.Response.WriteAsync(new JsonObject
                {
                    ["items"] = new JsonArray([.. Queue.Skip((page - 1) * size).Take(size).Select(j => j!.DeepClone())]),
                    ["total"] = Queue.Count,
                    ["state"] = new JsonObject { ["paused"] = QueuePaused, ["quiet"] = new JsonObject() }
                }.ToJsonString());
            case "GET /api/v1/series/42":
                SeriesCalls++;
                return c.Response.WriteAsJsonAsync(new { id = 42, stats = new { chapterCount = 12, monitoredCount = 10, fileCount = 4, missingCount = MissingChapters } });
            case var _ when route.Contains("/read/chapters/", StringComparison.Ordinal):
                var parts = c.Request.Path.Value!.Split('/');
                var key = (user, long.Parse(parts[5]));
                ReadCalls.Add($"{route} {body?.ToJsonString()}".TrimEnd());
                if (key.Item2 <= Renumbered)
                {
                    return Error(c, 404, "chapter not found");
                }

                if (key.Item2 == DamagedChapter)
                {
                    return Error(c, 502, "zip: not a valid zip file");
                }

                Reads.TryGetValue(key, out var read);
                if (parts.Length == 6)
                {
                    return c.Response.WriteAsJsonAsync(new { pages = Enumerable.Range(1, Pages).Select(number => new { number }), progress = new { page = read.Page, completed = read.Completed } });
                }

                if (parts[6] == "progress")
                {
                    var turned = (int)body!["page"]!;
                    Reads[key] = read.Completed ? read : (turned, turned >= Pages);
                }
                else if ((bool)body!["read"]!)
                {
                    Reads[key] = (0, true);
                }
                else
                {
                    Reads.Remove(key);
                }

                return c.Response.WriteAsync("{}");
            case "GET /api/v1/languages":
                return c.Response.WriteAsJsonAsync(new { defaults = new[] { "fr", "en" }, languages = new[] { "fr", "en" } });
            case "POST /api/v1/sources/quick-search" or "POST /api/v1/series/editions" when !Permissions.Contains("requests.manage"):
                return Error(c, 403, "forbidden");
            case "POST /api/v1/sources/quick-search":
                SourceCalls.Add(body!);
                return c.Response.WriteAsync("""
                    {"match":null,
                     "top":[{"moduleId":3,"sourceId":"99","sourceName":"Source A","lang":"fr","score":0.814,"chapters":{"count":12},
                             "manga":{"url":"/m/1?a=b&c","engineRef":"7","title":"Presque","thumbnailUrl":"x"}}],
                     "groups":[{"moduleId":3,"sourceId":"99","sourceName":"Source A","lang":"fr",
                                "results":[{"url":"/m/1?a=b&c","title":"Presque"},{"url":"/m/2","title":"Autre","chapterCount":4}]},
                               {"moduleId":3,"sourceId":"5","sourceName":"Source B","lang":"all","results":[]}],
                     "searched":[{"sourceName":"Source A"},{"sourceName":"Source B","error":"timeout http://interne"}],
                     "remaining":["3:6"]}
                    """);
            case "POST /api/v1/series/editions":
                SourceCalls.Add(body!);
                return c.Response.WriteAsJsonAsync(new { workId = 1 });
            case var _ when route.StartsWith("GET /api/v1/requests/", StringComparison.Ordinal):
                var index = int.Parse(route.Split('/')[^1]);
                return index > Requests.Count || Requests[index - 1].User != user && !Permissions.Contains("requests.manage")
                    ? Error(c, 404, "request not found")
                    : c.Response.WriteAsJsonAsync(View(index, Requests[index - 1].User == user));
            case "GET /api/v1/sources/3/99/thumbnail":
                c.Response.ContentType = CoverType;
                return c.Response.WriteAsync(c.Request.Query["url"] + "|" + c.Request.Query["engineRef"]);
            case "GET /api/v1/reading/status":
                return c.Response.WriteAsJsonAsync(new { enabled = true, listening = true, publicUrl = "http://nas:25601" });
            case "GET /api/v1/reading/keys":
                return c.Response.WriteAsJsonAsync(ReadingKeys.Where(k => k.User == user).Select(k => new { id = k.Id, comment = k.Comment, lastClient = "", createdAt = DateTime.UtcNow }));
            case "POST /api/v1/reading/keys":
                ReadingKeys.Add((_next++, user, (string)body!["comment"]!));
                return c.Response.WriteAsJsonAsync(new { id = ReadingKeys[^1].Id, key = "cle-complete" });
            case var _ when route.StartsWith("DELETE /api/v1/reading/keys/", StringComparison.Ordinal):
                if (ReadingKeys.RemoveAll(k => k.User == user && route.EndsWith("/" + k.Id, StringComparison.Ordinal)) == 0)
                {
                    return Error(c, 404, "no such key");
                }

                c.Response.StatusCode = 204;
                return Task.CompletedTask;
            default:
                return Error(c, 404, "not found");
        }
    }

    private object View(int id, bool mine = true) => new
    {
        id,
        title = "Titre",
        status = RequestStatus,
        seriesId = RequestStatus is "approved" or "available" ? 42 : 0,
        reason = RequestReason,
        language = RequestLanguage,
        createdAt = DateTime.UtcNow,
        count = 1,
        mine,
        metadata = new { moduleId = 5, provider = "mangadex", id = "abc", altTitles = new[] { "Autre titre" } }
    };

    private Task AdminRoute(HttpContext c, string route, JsonObject? body)
    {
        switch (route)
        {
            case "GET /api/v1/settings/general":
                return c.Response.WriteAsJsonAsync(new { publicUrl = PublicUrl });
            case "GET /api/v1/settings/sso":
                var view = (JsonObject)Sso.DeepClone();
                view["redirectUrl"] = (PublicUrl.Length > 0 ? PublicUrl : $"http://{c.Request.Host}") + "/api/v1/auth/oidc/callback";
                return c.Response.WriteAsJsonAsync(view);
            case "PUT /api/v1/settings/sso":
                if (SsoRefusal is not null)
                {
                    return Error(c, 400, SsoRefusal);
                }

                Sso = body!;
                return c.Response.WriteAsJsonAsync(Sso);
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

                if ((long)body["groupId"]! > 2)
                {
                    return Error(c, 400, "constraint failed: FOREIGN KEY constraint failed (787)");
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

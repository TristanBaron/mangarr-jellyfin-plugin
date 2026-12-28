using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mangarr.Web;

/// <summary>Contenu transmis par File Transformation (propriété « contents »).</summary>
public sealed class TransformationInput
{
    public string? Contents { get; set; }
}

/// <summary>Ajoute le script du plugin à la page de Jellyfin, sans modifier ses fichiers.</summary>
public sealed class WebInjectionService : IHostedService
{
    /// <summary>
    /// File Transformation n'applique qu'un seul groupe de règles par fichier, choisi par ce texte exact.
    /// Il doit donc rester identique à celui des autres plugins, sinon le nôtre est ignoré.
    /// </summary>
    public const string FilePattern = "index.html";

    private const string Marker = "id=\"mangarr-client\"";
    private readonly ILogger<WebInjectionService> _logger;

    public WebInjectionService(ILogger<WebInjectionService> logger) => _logger = logger;

    /// <summary>Indique si File Transformation a accepté l'ajout.</summary>
    public static bool Registered { get; private set; }

    /// <summary>Appelé par File Transformation à chaque envoi de index.html.</summary>
    public static string AddScript(TransformationInput input)
    {
        var html = input.Contents ?? string.Empty;
        if (html.Contains(Marker, StringComparison.Ordinal))
        {
            return html;
        }

        // Le motif, lu comme une expression régulière, correspond aussi à des scripts (« …-index-html.….chunk.js »).
        var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (end < 0 || !html.TrimStart('\uFEFF', ' ', '\r', '\n', '\t').StartsWith('<'))
        {
            return html;
        }

        var version = typeof(Plugin).Assembly.GetName().Version;
        var script = $"<script {Marker} defer src=\"../Mangarr/client.js?v={version}\"></script>";
        return html.Insert(end, script);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            Registered = Register();
            if (!Registered)
            {
                _logger.LogWarning("Le plugin File Transformation est absent : la page Mangas ne sera pas affichée");
            }
        }
        catch (Exception e)
        {
            // Une évolution de File Transformation ne doit pas empêcher Jellyfin de démarrer.
            _logger.LogError(e, "File Transformation a refusé l'ajout de la page Mangas");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static bool Register()
    {
        var register = AssemblyLoadContext.All.SelectMany(c => c.Assemblies)
            .FirstOrDefault(a => a.GetName().Name == "Jellyfin.Plugin.FileTransformation")
            ?.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface")
            ?.GetMethod("RegisterTransformation", BindingFlags.Public | BindingFlags.Static);
        if (register is null)
        {
            return false;
        }

        var payload = JsonSerializer.Serialize(new
        {
            id = "0b8f3a52-7c1d-4e86-a7f4-95d2c60e1b38",
            fileNamePattern = FilePattern,
            callbackAssembly = typeof(WebInjectionService).Assembly.FullName,
            callbackClass = typeof(WebInjectionService).FullName,
            callbackMethod = nameof(AddScript)
        });

        // Le type JObject doit venir de la copie de Newtonsoft.Json chargée par File Transformation.
        var parse = register.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)])
            ?? throw new MissingMethodException("JObject.Parse");
        register.Invoke(null, [parse.Invoke(null, [payload])]);
        return true;
    }
}

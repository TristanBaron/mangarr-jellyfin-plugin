using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mangarr.Web;

/// <summary>
/// Déclare les rangées de mangas à Home Screen Sections, qui règle alors leur place et leur affichage.
/// Il ne crée sur l'accueil qu'un emplacement vide : le script du plugin y met sa propre rangée.
/// </summary>
public sealed class HomeSectionsService : IHostedService
{
    private const string PluginName = "Jellyfin.Plugin.HomeScreenSections";

    private static Assembly? _plugin;

    private readonly ILogger<HomeSectionsService> _logger;

    public HomeSectionsService(ILogger<HomeSectionsService> logger) => _logger = logger;

    /// <summary>Home Screen Sections est installé et connaît les rangées.</summary>
    public static bool Registered => _plugin is not null;

    /// <summary>
    /// Vrai une fois ses réglages enregistrés avec les rangées. Avant cela il n'en affiche aucune :
    /// les réglages du plugin restent utilisés, pour que les rangées ne disparaissent pas.
    /// </summary>
    public static bool Managed => _plugin is not null && IsConfigured(_plugin);

    /// <summary>Nom d'une rangée dans Home Screen Sections, repris comme classe CSS de son emplacement.</summary>
    public static string SectionId(string shelf) => "Mangarr-" + shelf;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var plugin = AssemblyLoadContext.All.SelectMany(c => c.Assemblies).FirstOrDefault(a => a.GetName().Name == PluginName);
            if (plugin is not null && Register(plugin))
            {
                _plugin = plugin;
                _logger.LogInformation("Les rangées de mangas sont proposées dans Home Screen Sections");
            }
        }
        catch (Exception e)
        {
            // Une évolution de Home Screen Sections ne doit pas empêcher Jellyfin de démarrer.
            _logger.LogError(e, "Home Screen Sections a refusé les rangées de mangas");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static bool Register(Assembly plugin)
    {
        var register = plugin.GetType(PluginName + ".PluginInterface")?.GetMethod("RegisterSection", BindingFlags.Public | BindingFlags.Static);
        if (register is null)
        {
            return false;
        }

        // Le type JObject doit venir de la copie de Newtonsoft.Json chargée par Home Screen Sections.
        var parse = register.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)])
            ?? throw new MissingMethodException("JObject.Parse");
        foreach (var (shelf, title) in DiscoverService.Titles)
        {
            register.Invoke(null, [parse.Invoke(null, [JsonSerializer.Serialize(new { id = SectionId(shelf), displayText = title })])]);
        }

        return true;
    }

    internal static bool IsConfigured(Assembly plugin)
    {
        try
        {
            var instance = plugin.GetType(PluginName + ".HomeScreenSectionsPlugin")?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var configuration = Read(instance, "Configuration");
            // « Enabled » n'est que le choix par défaut : une personne peut utiliser ce plugin sans lui, ou l'inverse.
            return Read(configuration, "SectionSettings") is IEnumerable<object> sections
                && sections.Any(s => Read(s, "SectionId") is string id && DiscoverService.Shelves.Any(shelf => SectionId(shelf) == id));
        }
        catch (Exception e) when (e is TargetInvocationException or AmbiguousMatchException)
        {
            return false;
        }

        // La classe de base des plugins déclare aussi « Configuration » : on garde la propriété la plus précise.
        static object? Read(object? target, string name)
        {
            for (var type = target?.GetType(); type is not null; type = type.BaseType)
            {
                if (type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly) is { } property)
                {
                    return property.GetValue(target);
                }
            }

            return null;
        }
    }
}

using Jellyfin.Plugin.Mangarr.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Mangarr;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Mangarr";

    public override string Description => "Rechercher et demander des mangas à Mangarr depuis Jellyfin.";

    public override Guid Id => Guid.Parse("6d0f4c9e-3a57-4b0e-9d5c-2f1b8e7a64c3");

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = "Mangarr",
            DisplayName = "Mangarr",
            EmbeddedResourcePath = $"{typeof(Plugin).Namespace}.Configuration.configPage.html",
            EnableInMainMenu = true,
            MenuIcon = "menu_book"
        }
    ];
}

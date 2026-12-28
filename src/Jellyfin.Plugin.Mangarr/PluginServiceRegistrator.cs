using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Jellyfin.Plugin.Mangarr.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Mangarr;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<Func<PluginConfiguration>>(_ => () => Plugin.Instance!.Configuration);
        serviceCollection.AddSingleton(services => new AccountStore(
            Path.Combine(services.GetRequiredService<IApplicationPaths>().DataPath, "mangarr", "accounts.json")));
        serviceCollection.AddSingleton<MangarrClient>();
        serviceCollection.AddSingleton<AccountService>();
        serviceCollection.AddSingleton<MangaService>();
        serviceCollection.AddHostedService<WebInjectionService>();
    }
}

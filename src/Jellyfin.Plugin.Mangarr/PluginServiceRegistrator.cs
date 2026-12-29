using Jellyfin.Plugin.Mangarr.Accounts;
using Jellyfin.Plugin.Mangarr.Configuration;
using Jellyfin.Plugin.Mangarr.Mangarr;
using Jellyfin.Plugin.Mangarr.SignIn;
using Jellyfin.Plugin.Mangarr.Sync;
using Jellyfin.Plugin.Mangarr.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
        serviceCollection.AddSingleton<ReadingService>();
        serviceCollection.AddSingleton<DiscoverService>();
        serviceCollection.AddSingleton<ConfirmationService>();
        serviceCollection.AddSingleton<ProgressService>();
        serviceCollection.AddSingleton(services => new SignInService(
            services.GetRequiredService<Func<PluginConfiguration>>(),
            services.GetRequiredService<AccountStore>(),
            services.GetRequiredService<AccountService>(),
            TimeProvider.System));
        serviceCollection.AddSingleton(services => new SignInSetup(
            services.GetRequiredService<MangarrClient>(),
            services.GetRequiredService<AccountStore>(),
            services.GetRequiredService<Func<PluginConfiguration>>(),
            () => Plugin.Instance!.SaveConfiguration()));
        serviceCollection.AddSingleton<LocalLibrary>();
        serviceCollection.AddSingleton(services => new ReadingSync(
            services.GetRequiredService<MangarrClient>(),
            services.GetRequiredService<AccountService>(),
            services.GetRequiredService<AccountStore>(),
            services.GetRequiredService<Func<PluginConfiguration>>(),
            services.GetRequiredService<LocalLibrary>(),
            TimeProvider.System,
            services.GetRequiredService<ILogger<ReadingSync>>()));
        serviceCollection.AddHostedService<ReadingSyncService>();
        serviceCollection.AddHostedService<WebInjectionService>();
        serviceCollection.AddHostedService<HomeSectionsService>();
    }
}

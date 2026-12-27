using Jellyfin.Plugin.AgentAccess.Data;
using Jellyfin.Plugin.AgentAccess.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.AgentAccess;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // The plugin's own folder is <plugins>/<name>/, and its data is in <plugins>/configurations/.
        if (Path.GetDirectoryName(Path.GetDirectoryName(typeof(ServiceRegistrator).Assembly.Location)) is { } plugins)
        {
            NetworkRescue.OnStart(Path.Combine(plugins, "configurations", "AgentAccess"));
        }

        serviceCollection.AddSingleton<AccessStore>();
        serviceCollection.AddSingleton<AuditLog>();
        serviceCollection.AddSingleton<RequestLimiter>();
        serviceCollection.AddSingleton<Redactor>();
        serviceCollection.AddSingleton<ServerReader>();
        serviceCollection.AddSingleton<AgentAuthFilter>();
        serviceCollection.AddSingleton<TitleRefresher>();
        serviceCollection.AddSingleton<SettingsRunner>();
        serviceCollection.AddSingleton<ServerHealth>();
        serviceCollection.AddSingleton<JobRunner>();
        serviceCollection.AddSingleton<CheckRunner>();
        serviceCollection.AddHostedService<SettingsRecovery>();
        serviceCollection.AddSingleton<WebHooks>();
        serviceCollection.AddTransient<IStartupFilter, WebHooksStartupFilter>();
    }
}

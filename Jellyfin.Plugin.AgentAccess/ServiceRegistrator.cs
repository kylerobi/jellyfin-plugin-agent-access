using Jellyfin.Plugin.AgentAccess.Data;
using Jellyfin.Plugin.AgentAccess.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.AgentAccess;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<AccessStore>();
        serviceCollection.AddSingleton<AuditLog>();
        serviceCollection.AddSingleton<RequestLimiter>();
        serviceCollection.AddSingleton<Redactor>();
        serviceCollection.AddSingleton<ServerReader>();
        serviceCollection.AddSingleton<AgentAuthFilter>();
    }
}

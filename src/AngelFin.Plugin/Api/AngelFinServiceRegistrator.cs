using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace AngelFin.Plugin.Api;

/// <summary>
/// Registers the plugin's API surface (PLG-061): the AngelFin claims endpoint
/// used by the Angelfin app mute-watcher for mutual exclusion.
/// </summary>
public sealed class AngelFinServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection
            .AddControllers()
            .AddApplicationPart(typeof(AngelFinClaimsController).Assembly);
    }
}

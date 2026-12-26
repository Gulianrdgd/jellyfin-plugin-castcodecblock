using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.CastCodecBlock;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddScoped<DeviceProfileFilter>();
        serviceCollection.Configure<MvcOptions>(o => o.Filters.AddService<DeviceProfileFilter>());
        serviceCollection.AddScoped<HdrMenuFilter>();
        serviceCollection.Configure<MvcOptions>(o => o.Filters.AddService<HdrMenuFilter>());
        serviceCollection.AddScoped<SeparateAudioFilter>();
        serviceCollection.Configure<MvcOptions>(o => o.Filters.AddService<SeparateAudioFilter>());
        WrapTranscodeManager(serviceCollection);
    }

    private static void WrapTranscodeManager(IServiceCollection services)
    {
        var original = services.LastOrDefault(d => d.ServiceType == typeof(ITranscodeManager));
        if (original?.ImplementationType is not { } type || original.Lifetime != ServiceLifetime.Singleton)
        {
            // Registered in a way we don't know: leave Jellyfin's own in place
            return;
        }

        services.AddHttpContextAccessor();
        services.Remove(original);

        // Registered under its own type, so there is one instance and the container still disposes it
        services.AddSingleton(type);
        services.AddSingleton<ITranscodeManager>(provider => ActivatorUtilities.CreateInstance<AligningTranscodeManager>(
            provider,
            (ITranscodeManager)provider.GetRequiredService(type)));
    }
}

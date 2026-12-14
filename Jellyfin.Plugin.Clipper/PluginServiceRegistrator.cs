using Jellyfin.Plugin.Clipper.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Clipper;

/// <summary>
/// Registers Clipper services, request-time index.html fallback filter, and hosted background workers into Jellyfin's DI container.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ClipFfmpegCommandBuilder>();
        serviceCollection.AddSingleton<IClipStore, ClipStore>();
        serviceCollection.AddSingleton<IUserAuthorizationService, UserAuthorizationService>();
        serviceCollection.AddSingleton<IClipRenderService, ClipRenderService>();

        serviceCollection.AddTransient<IStartupFilter, ClipperIndexHtmlStartupFilter>();
        serviceCollection.AddHostedService<FileTransformationRegistrationService>();
        serviceCollection.AddHostedService<ClipCacheCleanupService>();
    }
}

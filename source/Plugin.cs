using Microsoft.Extensions.DependencyInjection;
using Shoko.Abstractions.Metadata;
using Shoko.Abstractions.Plugin;
using Shoko.Plugin.Imdb.Index;
using Shoko.Plugin.Imdb.Release;

namespace Shoko.Plugin.Imdb;

public static class ImdbSource
{
    static ImdbSource()
    {
        Source = MetadataSource.Register("IMDb", "imdb", description: "IMDb non-commercial datasets.");
    }

    public static MetadataSource Source { get; }
}

public partial class Plugin : IPlugin, IPluginServiceRegistration
{
    public static void RegisterServices(IServiceCollection services, IApplicationPaths paths)
    {
        _ = ImdbSource.Source;
        var indexPath = Environment.GetEnvironmentVariable("SHOKO_IMDB_INDEX_PATH");
        if (string.IsNullOrWhiteSpace(indexPath))
            indexPath = Path.Combine(paths.CachePath, "dbd62c82-23a1-4bf8-a922-6390704f869c", "imdb.db");
        services.AddSingleton(new ImdbIndex(indexPath));
        services.AddSingleton<ImdbMetadataProvider>();
        services.AddHostedService<ImdbUpdateService>();
        services.AddHostedService<ImdbReleaseRefreshService>();
    }
}

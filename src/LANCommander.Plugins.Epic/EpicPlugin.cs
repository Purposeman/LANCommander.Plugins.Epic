using System.Reflection;
using LANCommander.Epic.Api;
using LANCommander.Epic.Auth;
using LANCommander.Epic.Download;
using LANCommander.Plugins.Epic.Api;
using LANCommander.Plugins.Epic.Jobs;
using LANCommander.Plugins.Epic.Storage;
using LANCommander.SDK.Plugins;
using LANCommander.Server.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

[assembly: LANCommanderPlugin(
    typeof(LANCommander.Plugins.Epic.EpicPlugin),
    Id = LANCommander.Plugins.Epic.EpicPlugin.PluginId,
    // Built against 2.2.1, the version the server is held at.
    MinHostVersion = "2.2.0",
    Hosts = PluginHost.Server)]

namespace LANCommander.Plugins.Epic;

/// <summary>Links Epic Games accounts to the server and imports the games they own.</summary>
public sealed class EpicPlugin : IPlugin
{
    public const string PluginId = "purposeman.epic";

    public string Id => PluginId;
    public string Name => "Epic Games";
    public string Version => typeof(EpicPlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    public string Author => "Purposeman";

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IServerRouteAssemblyExtension>(new EpicRouteAssembly());
        services.AddSingleton<IServerNavigationExtension, EpicNavigation>();

        // IPackageImporter, IStorageLocationProvider and IRedistributableProvider come from the server
        AddEpicServices(services, _ => EpicPluginPaths.ForHost());

        services.AddHostedService<EpicImportWorker>();
    }

    public Task InitializeAsync(PluginContext context, CancellationToken cancellationToken)
    {
        // Reading the history now settles imports a restart cut short before anyone looks.
        var jobs = context.Services.GetRequiredService<EpicImportJobService>();

        context.Logger.LogInformation(
            "Epic Games plugin keeps its state in {Root}; {Count} import(s) in history",
            context.Services.GetRequiredService<EpicPluginPaths>().Root,
            jobs.Jobs.Count);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Registers everything the plugin needs that doesn't come from the host, so the tests can build
    /// the same container around a scratch directory.
    /// </summary>
    internal static void AddEpicServices(IServiceCollection services, Func<IServiceProvider, EpicPluginPaths> paths)
    {
        services.AddSingleton(paths);
        services.AddSingleton<EpicSettingsStore>();
        services.AddSingleton(provider => new EpicAccountStore(provider.GetRequiredService<EpicPluginPaths>()));
        services.AddSingleton<EpicImportMapStore>();
        services.AddSingleton<EpicTestMarkStore>();
        services.AddSingleton<EpicImportJobService>(provider => new EpicImportJobService(
            provider.GetRequiredService<EpicPluginPaths>(),
            provider.GetRequiredService<ILogger<EpicImportJobService>>()));
        services.AddSingleton<EpicLibraryCache>(_ => new EpicLibraryCache());

        // The library sets the User-Agent the Epic Games Launcher sends on each request.
        services.AddHttpClient<EpicAuthClient>(http => new EpicAuthClient(http));
        services.AddHttpClient<EpicLauncherClient>(http => new EpicLauncherClient(http));
        services.AddHttpClient<EpicDownloader>(client => client.Timeout = TimeSpan.FromMinutes(30));

        services.AddTransient<EpicSessionManager>();
        services.AddTransient<EpicLibraryService>();
        services.AddTransient<EpicAccountLinker>();
        services.AddScoped<IEpicImportExecutor, EpicImportExecutor>();
    }

    private sealed class EpicRouteAssembly : IServerRouteAssemblyExtension
    {
        public Assembly Assembly => typeof(EpicPlugin).Assembly;
    }

    private sealed class EpicNavigation : IServerNavigationExtension
    {
        public string Id => $"{PluginId}.library";
        public string Label => "Epic Games";
        public string Href => EpicRoutes.Library;
        public string? Icon => "Storefront";
        public int Order => 102;
    }
}

/// <summary>The plugin's pages.</summary>
public static class EpicRoutes
{
    public const string Library = "/Plugins/Epic";
    public const string Imports = "/Plugins/Epic/Imports";
    public const string Accounts = "/Plugins/Epic/Accounts";
    public const string Settings = "/Plugins/Epic/Settings";
}

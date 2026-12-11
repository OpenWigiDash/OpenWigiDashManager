using Microsoft.Extensions.Logging;
using OpenWigi.Host.Instances;
using OpenWigi.Sdk;

namespace OpenWigi.Host.Plugins;

/// <summary>
/// Plugins carregados uma vez só e usados por vários painéis (um por dispositivo). A conta de um plugin (o Discord,
/// por exemplo) fica no plugin, então todos os dispositivos usam a mesma sessão; as instâncias são de cada painel.
/// Quem cria descarta, depois de descartar os painéis.
/// </summary>
public sealed class SharedPlugins : IAsyncDisposable, IWidgetHostFactory
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly TimeProvider _time;
    private readonly WidgetTheme _theme;

    private SharedPlugins(ILoggerFactory loggerFactory, TimeProvider time, WidgetTheme theme)
    {
        _loggerFactory = loggerFactory;
        _time = time;
        _theme = theme;
        Catalog = new PluginCatalog(loggerFactory);
    }

    public PluginCatalog Catalog { get; }

    /// <summary>
    /// Carrega os plugins de <paramref name="pluginsDirectory"/> e, sem repetir os de mesmo nome, os do instalador
    /// em <paramref name="bundledPluginsDirectory"/> (como o <see cref="DashboardHost.StartAsync"/> faz sozinho).
    /// </summary>
    public static async Task<SharedPlugins> LoadAsync(string pluginsDirectory, string? bundledPluginsDirectory,
        ILoggerFactory loggerFactory, TimeProvider? time = null, WidgetTheme? theme = null, CancellationToken cancellationToken = default)
    {
        var plugins = new SharedPlugins(loggerFactory, time ?? TimeProvider.System, theme ?? new WidgetTheme());
        string[] roots = bundledPluginsDirectory is { } bundled ? [pluginsDirectory, bundled] : [pluginsDirectory];
        await plugins.Catalog.LoadAllAsync(roots, plugins, cancellationToken);
        return plugins;
    }

    IWidgetHost IWidgetHostFactory.Create(WidgetManifest manifest, string pluginDirectory) =>
        new WidgetHostInfo(pluginDirectory, _loggerFactory, _time, _theme);

    public ValueTask DisposeAsync() => Catalog.DisposeAsync();
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenWigi.Host;
using OpenWigi.Host.Plugins;
using OpenWigi.Plugins;

namespace OpenWigi.Manager.Services;

/// <summary>
/// O que a tela Loja usa: busca no nuget.org, instalados, ícones, atualizações e o aviso de reiniciar.
/// A lógica é a mesma do <c>owd plugin</c> (OpenWigi.Plugins); aqui fica só o estado da UI.
/// </summary>
public sealed class PluginStore : IDisposable
{
    // Como a versão nova do Manager (AppUpdates): procura a cada hora. A consulta ao nuget.org é leve.
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(1);

    private readonly ManagerSettings _settings;
    private readonly DashboardHost _dashboard;
    private readonly ILogger _logger;
    private readonly HttpClient _http = PluginFeed.CreateHttpClient();
    private readonly PluginFeed _feed;
    private readonly PluginInstaller _installer;
    private readonly PluginIconCache _icons;
    private readonly VerifiedListSource _verified;
    private bool _policyLoaded;
    private readonly Dictionary<string, string?> _iconUrls = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _busy = new(1, 1);
    private readonly Timer _timer;
    private Dictionary<string, PackageVersion> _updates = new(StringComparer.OrdinalIgnoreCase);
    // Cópias à mão (build local, deploy.ps1) reconhecidas como pacotes da Loja, pela pasta.
    private Dictionary<string, LocalCopy> _localCopies = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _localUpdates = new(StringComparer.OrdinalIgnoreCase);

    public PluginStore(ManagerSettings settings, DashboardHost dashboard, string widgetsDirectory, ILoggerFactory loggerFactory)
    {
        _settings = settings;
        _dashboard = dashboard;
        _logger = loggerFactory.CreateLogger<PluginStore>();
        _http.Timeout = TimeSpan.FromSeconds(30);
        _feed = new PluginFeed(_http);
        _installer = new PluginInstaller(_feed, widgetsDirectory, PluginInstaller.DefaultCacheDirectory);
        _icons = new PluginIconCache(_http, _feed, PluginIconCache.DefaultCacheDirectory);
        _verified = new VerifiedListSource(_http, VerifiedListSource.DefaultCacheFile);
        _feed.Policy = _verified.LoadCached();
        // Checagem de hora em hora em segundo plano: confere a cada 10 minutos se já passou uma hora da última.
        _timer = new Timer(_ => _ = BackgroundCheckAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));
    }

    /// <summary>Algo mudou (instalados, atualizações, reiniciar).</summary>
    public event Action? Changed;

    /// <summary>Instalou, atualizou ou removeu algo: só vale quando o manager reabrir.</summary>
    public bool RestartNeeded { get; private set; }

    public int UpdateCount => _updates.Count;

    /// <summary>A tela pediu para reiniciar o manager e aplicar as mudanças (o app trata, na thread do WPF).</summary>
    public event Action? RestartRequested;

    public void RequestRestart() => RestartRequested?.Invoke();

    public PackageVersion? UpdateFor(string packageId) => _updates.GetValueOrDefault(packageId);

    /// <summary>Versão nova na Loja para o plugin instalado (pelo pacote dele ou, se é cópia à mão, pelo pacote de que é cópia).</summary>
    public PackageVersion? UpdateFor(InstalledPlugin plugin) => StoreIdOf(plugin) is { } id ? UpdateFor(id) : null;

    /// <summary>A checagem achou o pacote da Loja de que esta pasta copiada à mão é cópia; null se não achou (ou não checou).</summary>
    public LocalCopy? LocalCopyOf(InstalledPlugin plugin) =>
        plugin.PackageId is null && !plugin.PendingRemoval && !plugin.PendingUpdate ? _localCopies.GetValueOrDefault(plugin.Folder) : null;

    /// <summary>Id do pacote na Loja: o que instalou ou, para a cópia à mão reconhecida, o de que é cópia.</summary>
    public string? StoreIdOf(InstalledPlugin plugin) => plugin.PackageId ?? LocalCopyOf(plugin)?.PackageId;

    /// <summary>Cópias à mão de pacotes da Loja (para a faixa da Loja e de Widgets).</summary>
    public IReadOnlyList<LocalCopy> LocalCopies =>
        Installed.Select(LocalCopyOf).OfType<LocalCopy>().ToList();

    public IReadOnlyList<InstalledPlugin> Installed => _installer.List();

    public InstalledPlugin? FindInstalled(string packageId) => _installer.Find(packageId);

    public Task<IReadOnlyList<FeedPackage>> SearchAsync(string? query, CancellationToken cancellationToken) =>
        _feed.SearchAsync(string.IsNullOrWhiteSpace(query) ? null : query.Trim(), take: 30, cancellationToken);

    /// <summary>
    /// A Loja procurando (ao abrir ou no botão). Sem rede, a exceção sobe para a tela mostrar. Não adia a checagem
    /// em segundo plano, e o que a pessoa já está vendo na Loja não vira toast depois.
    /// </summary>
    public async Task CheckUpdatesAsync(CancellationToken cancellationToken = default)
    {
        await LoadUpdatesAsync(cancellationToken);
        var notified = new HashSet<string>(_settings.NotifiedPluginUpdates, StringComparer.OrdinalIgnoreCase);
        if (_updates.Aggregate(false, (added, u) => notified.Add($"{u.Key}@{u.Value.Original}") | added))
            _settings.NotifiedPluginUpdates = notified.ToList();
    }

    // Compara os instalados com o feed. O sino da bandeja e o número no menu "Loja" seguem o resultado (Changed).
    private async Task LoadUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var check = await _installer.CheckAsync(cancellationToken);
        _updates = check.Updates.GroupBy(u => u.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Version, StringComparer.OrdinalIgnoreCase);
        _localUpdates = check.Updates.Where(u => u.LocalCopy).Select(u => u.PackageId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _localCopies = check.LocalCopies.ToDictionary(c => c.Plugin.Folder, StringComparer.OrdinalIgnoreCase);
        Changed?.Invoke();
    }

    /// <summary>Lista de verificados e versões bloqueadas: baixa de novo (ou fica com a cópia offline).</summary>
    public async Task RefreshPolicyAsync(CancellationToken cancellationToken = default)
    {
        _feed.Policy = await _verified.LoadAsync(cancellationToken);
        _policyLoaded = true;
        Changed?.Invoke();
    }

    public PluginTrust TrustOf(FeedPackage package) => _feed.Policy.TrustOf(package);

    /// <summary>Motivo do bloqueio da versão instalada; null se ela não está bloqueada.</summary>
    public string? BlockReason(InstalledPlugin plugin) =>
        plugin is { PackageId: { } id, Version: { } version, PendingRemoval: false } ? _feed.Policy.BlockReason(id, version) : null;

    /// <summary>Instalados numa versão bloqueada, com o motivo (para a faixa na Loja e em Widgets).</summary>
    public IReadOnlyList<(InstalledPlugin Plugin, string Reason)> BlockedInstalled =>
        Installed.Select(p => (p, BlockReason(p))).Where(x => x.Item2 is not null).Select(x => (x.p, x.Item2!)).ToList();

    private async Task BackgroundCheckAsync()
    {
        // Na primeira volta, a lista de bloqueio é atualizada para avisar quem tem versão com problema.
        if (!_policyLoaded)
        {
            try
            {
                await RefreshPolicyAsync();
            }
            catch (Exception ex)
            {
                _logger.LogInformation("Lista de verificados não carregou: {Message}", ex.Message);
            }
        }
        if (!_settings.CheckPluginUpdates || DateTimeOffset.UtcNow - (_settings.LastPluginUpdateCheck ?? DateTimeOffset.MinValue) < CheckEvery)
            return;
        try
        {
            _settings.LastPluginUpdateCheck = DateTimeOffset.UtcNow;
            await RefreshPolicyAsync();
            await LoadUpdatesAsync();
            await CheckNewPluginsAsync();
            await NotifyAsync();
        }
        catch (Exception ex)
        {
            _logger.LogInformation("Checagem de atualização dos plugins falhou: {Message}", ex.Message);
        }
    }

    /// <summary>Plugins publicados na Loja depois da última vez que o usuário a abriu (e que ele não instalou).</summary>
    public IReadOnlyList<FeedPackage> NewPlugins =>
        _newPlugins.Where(p => _installer.Find(p.Id) is null).ToList();

    private IReadOnlyList<FeedPackage> _newPlugins = [];

    /// <summary>O que há para ver: plugins com atualização e plugins novos na Loja (o sino da bandeja).</summary>
    public int PendingCount => UpdateCount + NewPlugins.Count;

    /// <summary>
    /// Achou atualização que ainda não tinha avisado ou plugin novo na Loja (checagem em segundo plano). Vem de outra
    /// thread; o app mostra o toast.
    /// </summary>
    public event Action<PluginNews>? NewsFound;

    /// <summary>A Loja abriu: o que era novo passa a ser conhecido (sai do sino).</summary>
    public void MarkCatalogSeen()
    {
        if (_newPlugins.Count == 0)
            return;
        _settings.KnownPlugins = (_settings.KnownPlugins ?? []).Concat(_newPlugins.Select(p => p.Id))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _newPlugins = [];
        Changed?.Invoke();
    }

    // O catálogo da Loja contra o que o usuário já viu. Na primeira vez só anota (não avisa do catálogo inteiro).
    private async Task CheckNewPluginsAsync()
    {
        var catalog = await _feed.SearchAsync(null, take: 50, CancellationToken.None);
        if (_settings.KnownPlugins is not { } known)
        {
            _settings.KnownPlugins = catalog.Select(p => p.Id).ToList();
            return;
        }
        var seen = new HashSet<string>(known, StringComparer.OrdinalIgnoreCase);
        _newPlugins = catalog.Where(p => !seen.Contains(p.Id) && p.CompatibleVersion is not null && _installer.Find(p.Id) is null).ToList();
        Changed?.Invoke();
    }

    // Um aviso por checagem, só com o que ainda não foi avisado: a mesma versão não volta a cada dia.
    private async Task NotifyAsync()
    {
        var notified = new HashSet<string>(_settings.NotifiedPluginUpdates, StringComparer.OrdinalIgnoreCase);
        var updates = new List<PluginNewsItem>();
        foreach (var (id, version) in _updates)
        {
            if (!notified.Add($"{id}@{version.Original}"))
                continue;
            var installed = _installer.Find(id);
            var local = _localUpdates.Contains(id) && installed is { PackageId: null };
            updates.Add(new PluginNewsItem(id, DisplayName(id), version.Original,
                installed is null ? null : PluginIconCache.Installed(installed), null, false,
                local ? installed!.LocalVersion?.Original ?? "" : null));
        }
        var fresh = new List<PluginNewsItem>();
        foreach (var package in NewPlugins)
        {
            if (!notified.Add($"{package.Id}@new"))
                continue;
            string? icon = null;
            try
            {
                icon = await _icons.GetAsync(package);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException)
            {
            }
            fresh.Add(new PluginNewsItem(package.Id, string.IsNullOrWhiteSpace(package.Title) ? DisplayName(package.Id) : package.Title,
                (package.CompatibleVersion ?? package.LatestVersion).Original, icon, package.Description, package.Official));
        }
        if (updates.Count == 0 && fresh.Count == 0)
            return;
        _settings.NotifiedPluginUpdates = notified.ToList();
        NewsFound?.Invoke(new PluginNews(updates, fresh));
    }

    /// <summary>"OpenWigiDash.Discord" vira "Discord".</summary>
    public static string DisplayName(string packageId) =>
        packageId.StartsWith("OpenWigiDash.", StringComparison.OrdinalIgnoreCase) && packageId.Length > 13 ? packageId[13..] : packageId;

    /// <summary>Atualiza todos os plugins com versão nova (o "Atualizar todos" do toast e da Loja).</summary>
    public async Task<int> UpdateAllAsync()
    {
        var count = 0;
        foreach (var id in _updates.Keys.ToList())
        {
            if (await UpdateAsync(id) is not null)
                count++;
        }
        return count;
    }

    public Task<InstallResult> InstallAsync(string packageId, string? version = null) =>
        Change(() => _installer.InstallAsync(packageId, version));

    public Task<InstallResult?> UpdateAsync(string packageId) =>
        Change(() => _installer.UpdateAsync(packageId));

    public Task<bool> RemoveAsync(string packageId) =>
        Change(() => Task.Run(() => _installer.Remove(packageId)));

    private async Task<T> Change<T>(Func<Task<T>> action)
    {
        await _busy.WaitAsync();
        try
        {
            var result = await action();
            RestartNeeded = true;
            // A versão nova já é a instalada; a checagem é refeita na próxima vez. Cópia à mão trocada (ou com a troca
            // esperando o manager reabrir) deixa de contar como cópia.
            _updates = _updates.Where(u => _installer.Find(u.Key) is { } p && (p is { PackageId: null, PendingUpdate: false, PendingRemoval: false }
                    ? _localUpdates.Contains(u.Key) : p.Version is { } v && u.Value > v))
                .ToDictionary(u => u.Key, u => u.Value, StringComparer.OrdinalIgnoreCase);
            return result;
        }
        finally
        {
            _busy.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>Widgets que o plugin carregou nesta sessão (vazio se não carregou ou é novo).</summary>
    public IReadOnlyList<LoadedWidget> WidgetsOf(InstalledPlugin plugin) =>
        _dashboard.AvailableWidgets.Where(w => SamePath(w.PluginDirectory, plugin.Directory)).ToList();

    /// <summary>Tela de configurações do plugin inteiro, se ele declara uma e carregou nesta sessão.</summary>
    public PluginSettings? SettingsOf(InstalledPlugin plugin) => _dashboard.GetPluginSettings(plugin.Directory);

    /// <summary>
    /// Tela do plugin inteiro pela pasta (nome) do plugin, inclusive os que vêm com o instalador, que a Loja não lista
    /// como instalados.
    /// </summary>
    public PluginSettings? SettingsOf(string folder) =>
        _dashboard.AvailableWidgets.Select(w => w.PluginDirectory).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(d => Path.GetFileName(d.TrimEnd(Path.DirectorySeparatorChar)).Equals(folder, StringComparison.OrdinalIgnoreCase))
            .Select(_dashboard.GetPluginSettings).FirstOrDefault(s => s is not null);

    /// <summary>Endereço da página do plugin já na aba Configurações (o mesmo plugin pela pasta).</summary>
    public static string SettingsRoute(string pluginDirectory) =>
        $"/loja?configurar={Uri.EscapeDataString(Path.GetFileName(pluginDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))}";

    /// <summary>Quantos widgets deste plugin estão no layout (ficam como ausentes ao remover).</summary>
    public int InstancesOf(InstalledPlugin plugin)
    {
        var ids = WidgetsOf(plugin).Select(w => w.Manifest.Id).ToHashSet();
        return _dashboard.Layout.AllPlacements.Count(p => ids.Contains(p.WidgetId));
    }

    /// <summary>Ícone do plugin como data URL: o da pasta, se instalado, senão o do feed (com cache). Null = genérico.</summary>
    public async Task<string?> IconAsync(string packageId, FeedPackage? package)
    {
        if (_iconUrls.TryGetValue(packageId, out var cached))
            return cached;
        string? file = null;
        try
        {
            file = _installer.Find(packageId) is { } installed ? PluginIconCache.Installed(installed) : null;
            if (file is null && package is not null)
                file = await _icons.GetAsync(package);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException)
        {
            _logger.LogInformation("Ícone de {Id} não carregou: {Message}", packageId, ex.Message);
        }
        var url = file is null ? null : ToDataUrl(file);
        _iconUrls[packageId] = url;
        return url;
    }

    private static string? ToDataUrl(string file)
    {
        var bytes = File.ReadAllBytes(file);
        return bytes.Length > PluginIconCache.MaxBytes || PluginIconCache.ImageType(bytes) is not { } type
            ? null
            : $"data:{type};base64,{Convert.ToBase64String(bytes)}";
    }

    /// <summary>Abre um endereço http(s) no navegador do usuário.</summary>
    public static void OpenInBrowser(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        _timer.Dispose();
        _http.Dispose();
    }
}

/// <summary>
/// Um plugin no aviso: com atualização (versão nova) ou novo na Loja. <see cref="LocalVersion"/> não nulo: o instalado é
/// uma cópia à mão (vazio quando a DLL não diz a versão) e atualizar troca pela versão da Loja.
/// </summary>
public sealed record PluginNewsItem(string Id, string Title, string Version, string? IconFile, string? Description, bool Official,
    string? LocalVersion = null)
{
    public bool LocalCopy => LocalVersion is not null;
}

/// <summary>O que a checagem de plugins achou para avisar.</summary>
public sealed record PluginNews(IReadOnlyList<PluginNewsItem> Updates, IReadOnlyList<PluginNewsItem> NewPlugins);

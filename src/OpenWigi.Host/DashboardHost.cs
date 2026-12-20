using Microsoft.Extensions.Logging;
using OpenWigi.Device.Gestures;
using OpenWigi.Device.Protocol;
using OpenWigi.Host.Display;
using OpenWigi.Host.Instances;
using OpenWigi.Host.Layout;
using OpenWigi.Host.Plugins;
using OpenWigi.Sdk;

namespace OpenWigi.Host;

public sealed record DashboardOptions
{
    /// <summary>Pasta com uma subpasta por plugin.</summary>
    public required string PluginsDirectory { get; init; }

    /// <summary>Widgets que vêm com o instalador (só leitura). Um plugin de mesmo nome em <see cref="PluginsDirectory"/> ganha.</summary>
    public string? BundledPluginsDirectory { get; init; }

    /// <summary>Layout e dados das instâncias (por usuário do Windows).</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Intervalo de envio das linhas sujas ao aparelho (~30 por segundo).</summary>
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMilliseconds(33);

    public WidgetTheme Theme { get; init; } = new();

    /// <summary>
    /// Desenha o aviso de um widget que não está funcionando (plugin removido, que não carregou ou com erro),
    /// para o aparelho e a prévia mostrarem o mesmo que o Canvas em vez de um buraco. null = fica o buraco.
    /// </summary>
    public Func<ProblemTileRequest, WidgetFrame?>? ProblemTile { get; init; }

    /// <summary>Grade e tamanho da tela do dispositivo. Padrão: a WigiDash (10x8 em 1016x592).</summary>
    public GridGeometry Grid { get; init; } = GridGeometry.WigiDash;

    /// <summary>
    /// Plugins já carregados e divididos com outros painéis (um por dispositivo). null = este painel carrega os seus de
    /// <see cref="PluginsDirectory"/> e os descarrega no fim; com valor, <see cref="PluginsDirectory"/> não é lido.
    /// </summary>
    public SharedPlugins? SharedPlugins { get; init; }
}

/// <summary>
/// O painel de um usuário: carrega os plugins, cria as instâncias do layout, compõe a página na tela,
/// roteia os toques e põe widgets para dormir quando a página some ou a tela vai para outra sessão.
/// </summary>
public sealed class DashboardHost : IAsyncDisposable, IWidgetContextOwner, IWidgetHostFactory
{
    private readonly DashboardOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Compositor _compositor;
    private readonly PluginCatalog _catalog;
    private readonly LayoutStore _store;
    private readonly KnownWidgets _known;
    private readonly Dictionary<Guid, WidgetRuntime> _runtimes = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid WidgetId, WidgetSize Size), Task<WidgetFrame?>> _icons = [];
    private readonly SemaphoreSlim _state = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private DashboardLayout _layout = new();
    private Task? _flushLoop;
    private WidgetRuntime? _fullscreen;
    private WidgetRuntime? _pressTarget;
    private WidgetRuntime? _shownPress;   // tile que está afundado na tela
    private long _shownPressAt;
    private int _pressVersion;            // muda a cada afundar/soltar: um soltar atrasado vê se ainda vale
    private WidgetRuntime? _lastTap;
    private WidgetRuntime? _previousTap;
    private bool _active;

    public DashboardHost(DashboardOptions options, IDisplaySink sink, ILoggerFactory loggerFactory, TimeProvider? time = null)
    {
        _options = options;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<DashboardHost>();
        _time = time ?? TimeProvider.System;
        _compositor = new Compositor(sink, options.Grid.Screen);
        _catalog = options.SharedPlugins?.Catalog ?? new PluginCatalog(loggerFactory);
        _store = new LayoutStore(Path.Combine(options.DataDirectory, "layout.json"), options.Grid);
        _known = new KnownWidgets(Path.Combine(options.DataDirectory, "known-widgets.json"));
    }

    /// <summary>Grade da tela onde este painel desenha.</summary>
    public GridGeometry Grid => _options.Grid;

    /// <summary>As opções com que o painel foi criado (base para os painéis de outros dispositivos).</summary>
    public DashboardOptions Options => _options;

    private SharedPlugins? _sharedOut;

    /// <summary>
    /// Os plugins deste painel, para outro painel (de outro dispositivo) usar os mesmos em
    /// <see cref="DashboardOptions.SharedPlugins"/>. Os outros painéis devem ser descartados antes deste.
    /// </summary>
    public SharedPlugins Plugins => _options.SharedPlugins
        ?? (_sharedOut ??= SharedPlugins.Of(_catalog, _loggerFactory, _time, _options.Theme));

    public IReadOnlyList<LoadedWidget> AvailableWidgets => _catalog.Widgets;
    public IReadOnlyList<PluginLoadError> PluginErrors => _catalog.Errors;

    /// <summary>
    /// Ícone do catálogo: a prévia do plugin no menor tamanho que ele suporta, pedida uma vez.
    /// <c>null</c> = o plugin não tem prévia (ou ela falhou) e a UI usa um ícone genérico.
    /// </summary>
    public Task<WidgetFrame?> GetCatalogIconAsync(Guid widgetId) =>
        _catalog.Find(widgetId) is { } widget
            ? GetWidgetPreviewAsync(widgetId, widget.Manifest.SupportedSizes.MinBy(s => s.Columns * s.Rows))
            : Task.FromResult<WidgetFrame?>(null);

    /// <summary>Prévia do widget num tamanho (assistente de adicionar), pedida uma vez por tamanho. null = sem prévia.</summary>
    public Task<WidgetFrame?> GetWidgetPreviewAsync(Guid widgetId, WidgetSize size) =>
        _icons.GetOrAdd((widgetId, size), key => LoadPreviewAsync(key.WidgetId, key.Size));

    private async Task<WidgetFrame?> LoadPreviewAsync(Guid widgetId, WidgetSize size)
    {
        if (_catalog.Find(widgetId) is not { } widget || !widget.Manifest.SupportedSizes.Contains(size))
            return null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var pixels = PreviewPixelSize(size);
            return await widget.Widget.GetPreviewAsync(size, pixels, timeout.Token) is { } frame && frame.Size == pixels ? frame : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Prévia de {Name} em {Size} falhou; a UI usa o ícone genérico", widget.Manifest.Name, size);
            return null;
        }
    }

    /// <summary>Tamanho da prévia: a área de conteúdo do widget na moldura padrão, começando numa linha par.</summary>
    public static PixelSize PreviewPixelSize(WidgetSize size) => TileFrame.Default.ContentSize(size.CellSpan);

    public DashboardLayout Layout => _layout;

    /// <summary>
    /// Por que o layout salvo não abriu na última <see cref="StartAsync"/> (de versão mais nova ou com defeito), em
    /// texto para mostrar à pessoa; null se abriu. Nesse caso o host começa com um layout vazio.
    /// </summary>
    public string? LayoutProblem { get; private set; }

    /// <summary>Página do layout que está (ou estaria) no aparelho. É a mesma no editor e na prévia.</summary>
    public int CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (_currentPage == value)
                return;
            _currentPage = value;
            PageChanged?.Invoke();
        }
    }

    /// <summary>A página atual mudou: pelo editor, por swipe no aparelho ou na prévia, ou por exclusão de página.</summary>
    public event Action? PageChanged;

    private int _currentPage;

    /// <summary>
    /// Cópia automática antes de abrir e antes de restaurar: o mesmo .zip da cópia manual (layout e dados dos widgets),
    /// para voltar a ele se for sobrescrito. Falhar aqui não impede de abrir.
    /// </summary>
    private void BackupLayout()
    {
        try
        {
            if (_store.Backup(_time.GetLocalNow(), instancesRoot: InstancesDirectory) is { } copy)
                _logger.LogInformation("Cópia do layout em {Path}", copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Cópia do layout em {Directory} falhou", _store.BackupDirectory);
        }
    }

    private string InstancesDirectory => Path.Combine(_options.DataDirectory, "instances");

    /// <summary>Pasta das cópias automáticas do layout (uma por abertura do manager e antes de cada restauração).</summary>
    public string LayoutBackupDirectory => _store.BackupDirectory;

    /// <summary>As cópias automáticas do layout, da mais nova para a mais velha.</summary>
    public IReadOnlyList<string> LayoutBackups() => _store.Backups();

    /// <summary>
    /// Grava uma cópia do layout em <paramref name="path"/> (.zip, ver <see cref="LayoutArchive"/>), com as configurações
    /// e os arquivos dos widgets.
    /// </summary>
    public async Task ExportLayoutAsync(string path, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            LayoutArchive.Export(path, _layout, InstancesDirectory);
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>
    /// Troca o layout pelo do arquivo: a cópia exportada (.zip, que traz também as configurações dos widgets) ou um
    /// <c>layout.json</c> solto, como as cópias automáticas. Layout da grade 5x4 é convertido. Antes de trocar, o layout
    /// atual vira uma cópia automática, então dá para voltar. Os dados dos widgets que saem não são apagados: voltando
    /// a um layout que tem esses widgets, eles vêm configurados. Arquivo inválido dá <see cref="InvalidDataException"/>
    /// e nada muda.
    /// </summary>
    public async Task RestoreLayoutAsync(string path, CancellationToken cancellationToken = default)
    {
        // Lê antes de mexer em qualquer coisa: arquivo ruim não derruba o layout atual.
        var restored = LayoutArchive.Read(path, Grid);

        await _state.WaitAsync(cancellationToken);
        try
        {
            BackupLayout();

            // Descarrega os widgets atuais sem OnRemovedAsync e sem apagar os dados: eles não foram tirados pela pessoa.
            foreach (var runtime in _runtimes.Values)
            {
                if (!runtime.Context.IsAsleep)
                    await SleepAsync(runtime, cancellationToken);
                await runtime.DisposeAsync();
            }
            _runtimes.Clear();
            _fullscreen = _pressTarget = _lastTap = _previousTap = null;

            LayoutArchive.ExtractInstances(path, InstancesDirectory, restored.AllPlacements.Select(p => p.InstanceId));
            _layout = restored;
            FixDuplicatePageNames();
            _currentPage = Math.Max(0, _layout.Pages.FindIndex(p => p.Id == _layout.CurrentPageId));
            _layout.CurrentPageId = _layout.Pages[_currentPage].Id;
            _store.Save(_layout);

            foreach (var placement in _layout.AllPlacements.ToList())
                await CreateRuntimeAsync(placement, cancellationToken);
            foreach (var runtime in _runtimes.Values)
            {
                runtime.Context.IsAsleep = true;
                runtime.LastFrame = await runtime.RenderAsync(RenderReason.Initial, cancellationToken);
                await runtime.CallAsync("OnSleepAsync", (i, ct) => i.OnSleepAsync(ct), cancellationToken);
            }
            if (_active)
            {
                await WakePageAsync(CurrentPage, cancellationToken);
                await ShowCurrentAsync(Transition.None, cancellationToken);
            }
        }
        finally
        {
            _state.Release();
        }
        _logger.LogInformation("Layout restaurado de {Path}", path);
        PageChanged?.Invoke();
        LayoutChanged?.Invoke();
    }

    /// <summary>Carrega plugins e layout, cria as instâncias. Ainda não desenha: isso vem com <see cref="ActivateAsync"/>.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_options.SharedPlugins is null)
        {
            string[] roots = _options.BundledPluginsDirectory is { } bundled
                ? [_options.PluginsDirectory, bundled]
                : [_options.PluginsDirectory];
            await _catalog.LoadAllAsync(roots, this, cancellationToken);
        }
        _known.Load();
        _known.Remember(_catalog.Widgets);
        BackupLayout();
        var migrated = _store.NeedsMigration();
        try
        {
            _layout = _store.Load();
        }
        catch (InvalidDataException ex)
        {
            // Layout de versão mais nova ou com defeito não pode impedir o manager de abrir: o arquivo sai do
            // caminho (não é sobrescrito) e a pessoa fica sabendo pelo LayoutProblem.
            migrated = false;
            _layout = new DashboardLayout();
            var aside = _store.SetAside(_time.GetLocalNow());
            LayoutProblem = $"O layout salvo não pôde ser aberto. {ex.Message} O manager começou com um layout vazio, " +
                $"e o arquivo antigo foi guardado em {aside ?? _store.Path}.";
            _logger.LogError(ex, "Layout em {Path} não abre; guardado em {Aside}", _store.Path, aside);
        }
        if (migrated)
            _logger.LogInformation("Layout convertido da grade 5x4 para a 10x8; as páginas ganharam a moldura padrão");
        if (FixDuplicatePageNames() | migrated)
            _store.Save(_layout);
        if (!_layout.AllPlacements.Any() && _catalog.Widgets.Count > 0)
            PlaceDefaults();
        // Volta na página em que o aparelho estava; se ela não existe mais, na primeira.
        _currentPage = Math.Max(0, _layout.Pages.FindIndex(p => p.Id == _layout.CurrentPageId));

        foreach (var placement in _layout.AllPlacements.ToList())
            await CreateRuntimeAsync(placement, cancellationToken);

        // Todos começam dormindo; acordam quando o agente ganha a tela.
        foreach (var runtime in _runtimes.Values)
        {
            runtime.Context.IsAsleep = true;
            runtime.LastFrame = await runtime.RenderAsync(RenderReason.Initial, cancellationToken);
            await runtime.CallAsync("OnSleepAsync", (i, ct) => i.OnSleepAsync(ct), cancellationToken);
        }

        _flushLoop = Task.Run(() => FlushLoopAsync(_stopping.Token), CancellationToken.None);
    }

    /// <summary>O agente ganhou (true) ou perdeu (false) a tela do aparelho.</summary>
    public async Task ActivateAsync(bool active, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            _active = active;
            _pressTarget = null;
            EndPressNow();
            if (active)
            {
                await WakePageAsync(CurrentPage, cancellationToken);
                await ShowCurrentAsync(Transition.None, cancellationToken);
            }
            else
            {
                foreach (var runtime in _runtimes.Values.Where(r => !r.Context.IsAsleep))
                    await SleepAsync(runtime, cancellationToken);
            }
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>Troca de página do layout, com a animação no sentido da troca.</summary>
    public async Task GoToPageAsync(int page, Transition transition, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            await GoToPageUnlockedAsync(page, transition, cancellationToken);
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>Gesto vindo do aparelho (ou do toque emulado), em coordenadas da tela.</summary>
    public async Task HandleGestureAsync(GestureEvent gesture, CancellationToken cancellationToken = default)
    {
        if (!_active)
            return;

        var kind = (TouchKind)(int)gesture.Kind;
        WidgetRuntime? target;
        PixelRect bounds;
        await _state.WaitAsync(cancellationToken);
        try
        {
            if (_fullscreen is null && kind is TouchKind.SwipeLeft or TouchKind.SwipeRight && _layout.Pages.Count > 1)
            {
                // Swipe horizontal fora de tela cheia troca de página, como no manager antigo.
                var count = _layout.Pages.Count;
                var next = kind == TouchKind.SwipeLeft ? (CurrentPage + 1) % count : (CurrentPage - 1 + count) % count;
                // Mesma animação do manager antigo: próxima página (swipe para a esquerda) entra com WipeEast.
                await GoToPageUnlockedAsync(next, kind == TouchKind.SwipeLeft ? Transition.WipeEast : Transition.WipeWest, cancellationToken);
                _pressTarget = null;
                return;
            }

            target = kind switch
            {
                TouchKind.PressStarted => _pressTarget = HitTest(gesture.X, gesture.Y),
                TouchKind.PressProgress or TouchKind.LongPress => _pressTarget,
                TouchKind.PressEnded => Take(ref _pressTarget),
                _ => HitTest(gesture.X, gesture.Y),
            };

            if (kind == TouchKind.PressStarted && target is not null)
                ShowPress(target);
            else if (kind == TouchKind.PressEnded)
                EndPressSoon();
            // Toque rápido demais para a leitura pegar o dedo encostado: só vem o Tap. Pisca o afundado.
            else if (kind == TouchKind.Tap && gesture.Duration == TimeSpan.Zero && target is not null && _shownPress is null)
            {
                ShowPress(target);
                EndPressSoon();
            }

            if (kind == TouchKind.Tap)
                (_previousTap, _lastTap) = (_lastTap, target);
            // O toque duplo vem logo depois do segundo toque. Se os dois toques caíram em widgets
            // diferentes (botões pequenos vizinhos), cada widget já recebeu o seu toque simples.
            else if (kind == TouchKind.DoubleTap && (target is null || !ReferenceEquals(target, _lastTap) || !ReferenceEquals(_previousTap, _lastTap)))
                target = null;
            bounds = target is null ? default : ShapeOf(target).Content;
        }
        finally
        {
            _state.Release();
        }

        if (target is null)
            return;
        // Relativo à área de conteúdo e preso dentro dela: toque na moldura ou no espaço entre os tiles
        // chega como a beirada do widget.
        var touch = new TouchEvent(kind,
            Math.Clamp(gesture.X - bounds.X, 0, Math.Max(0, bounds.Width - 1)),
            Math.Clamp(gesture.Y - bounds.Y, 0, Math.Max(0, bounds.Height - 1)),
            gesture.Duration, gesture.Progress);
        await target.CallAsync($"OnTouchAsync({kind})", (i, ct) => i.OnTouchAsync(touch, ct), cancellationToken);
    }

    /// <summary>O layout mudou (widget adicionado, removido, movido; página nova). Para a UI se atualizar.</summary>
public event Action? LayoutChanged;

    /// <summary>
    /// Uma instância tem quadro novo (de qualquer página, com ou sem a tela do aparelho). Vem da thread
    /// do widget e pode vir muitas vezes por segundo: quem desenha deve juntar os avisos.
    /// </summary>
    public event Action<Guid>? FrameChanged;

    /// <summary>Último quadro da instância, o mesmo que vai (ou iria) para o aparelho; null antes do primeiro.</summary>
    public WidgetFrame? FrameOf(Guid instanceId) => _runtimes.GetValueOrDefault(instanceId)?.LastFrame;

    public bool IsActive => _active;

    /// <summary>Nome do widget (o tipo) de uma instância do layout, ou null se o plugin não está instalado.</summary>
    public string? NameOf(Guid instanceId) => _runtimes.GetValueOrDefault(instanceId)?.Name;

    /// <summary>Nome que a pessoa vê: o da instância, ou o do widget se ela não deu um.</summary>
    public string DisplayNameOf(Guid instanceId)
    {
        var placement = _layout.AllPlacements.FirstOrDefault(p => p.InstanceId == instanceId);
        return placement?.Name is { Length: > 0 } name ? name
            : NameOf(instanceId) ?? _catalog.Find(placement?.WidgetId ?? Guid.Empty)?.Manifest.Name
                ?? _known.Find(placement?.WidgetId ?? Guid.Empty)?.Name ?? "Widget não instalado";
    }

    /// <summary>
    /// Por que a instância não está desenhando: plugin removido, plugin que não carregou (com o motivo) ou
    /// erro da própria instância. null = está funcionando (ou a instância não existe no layout).
    /// </summary>
    public WidgetProblem? ProblemOf(Guid instanceId)
    {
        if (_runtimes.ContainsKey(instanceId) || _layout.AllPlacements.FirstOrDefault(p => p.InstanceId == instanceId) is not { } placement)
            return null;
        if (_catalog.Find(placement.WidgetId) is { } loaded)
            return new WidgetProblem(WidgetProblemKind.InstanceFailed, loaded.Manifest.Name,
                Path.GetFileName(loaded.PluginDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                "O widget deu erro ao abrir. Tente remover e adicionar de novo, ou atualizar o plugin na Loja.");
        var known = _known.Find(placement.WidgetId);
        var error = known is null
            ? null
            : _catalog.Errors.LastOrDefault(e => string.Equals(
                Path.GetFileName(e.PluginDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                known.PluginFolder, StringComparison.OrdinalIgnoreCase));
        return error is null
            ? new WidgetProblem(WidgetProblemKind.NotInstalled, known?.Name, known?.PluginFolder, null)
            : new WidgetProblem(WidgetProblemKind.PluginFailed, known?.Name, known?.PluginFolder, error.Reason);
    }

    /// <summary>Muda o nome da instância (vazio volta ao nome do widget).</summary>
    public async Task RenameWidgetAsync(Guid instanceId, string? name, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            if (_layout.AllPlacements.FirstOrDefault(p => p.InstanceId == instanceId) is not { } placement)
                return;
            placement.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            _store.Save(_layout);
            LayoutChanged?.Invoke();
        }
        finally
        {
            _state.Release();
        }
    }

    // "Relógio", e se já houver um, "Relógio 2", "Relógio 3"...
    private string SuggestName(string widgetName)
    {
        var used = _layout.AllPlacements.Select(p => DisplayNameOf(p.InstanceId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(widgetName))
            return widgetName;
        for (var n = 2; ; n++)
            if (!used.Contains($"{widgetName} {n}"))
                return $"{widgetName} {n}";
    }

    /// <summary>Tela de configurações do plugin inteiro da pasta <paramref name="pluginDirectory"/>, se ele declara uma.</summary>
    public PluginSettings? GetPluginSettings(string pluginDirectory) => _catalog.SettingsOf(pluginDirectory);

    /// <summary>Tela de configurações do plugin de onde vem a instância, se ele declara uma.</summary>
    public PluginSettings? GetPluginSettingsOf(Guid instanceId) =>
        _layout.AllPlacements.FirstOrDefault(p => p.InstanceId == instanceId) is { } placement && _catalog.Find(placement.WidgetId) is { } widget
            ? _catalog.SettingsOf(widget.PluginDirectory)
            : null;

    /// <summary>
    /// Um widget pediu para abrir a página do plugin nas configurações do plugin (<see cref="IWidgetContext.OpenPluginSettingsAsync"/>).
    /// O argumento é a pasta do plugin. Sem ninguém ouvindo, o pedido volta <c>false</c> para o widget.
    /// </summary>
    public event Action<string>? PluginSettingsRequested;

    /// <summary>Tela de configurações da instância (componente Razor do plugin), se houver.</summary>
    public (Type Component, IWidgetInstance Instance, IWidgetContext Context)? GetSettings(Guid instanceId) =>
        _runtimes.GetValueOrDefault(instanceId) is { Instance: { SettingsComponent: { } type } instance } runtime
            ? (type, instance, runtime.Context)
            : null;

    /// <summary>
    /// Põe um widget na página, em <paramref name="at"/> ou, sem posição, na primeira livre. Devolve o id
    /// da instância, ou null se não coube.
    /// </summary>
    public async Task<Guid?> AddWidgetAsync(Guid widgetId, int page, WidgetSize? size = null, CancellationToken cancellationToken = default,
        (int Column, int Row)? at = null)
    {
        if (_catalog.Find(widgetId) is not { } widget || page < 0 || page >= _layout.Pages.Count)
            return null;
        var chosen = size is { } s && widget.Manifest.SupportedSizes.Contains(s) ? s : widget.Manifest.SupportedSizes[0];

        await _state.WaitAsync(cancellationToken);
        try
        {
            var target = _layout.Pages[page];
            (int Column, int Row)? cell = at is { } p
                ? Grid.Fits(p.Column, p.Row, chosen)
                  && !target.Widgets.Any(w => w.Overlaps(p.Column, p.Row, chosen)) ? p : null
                : target.FindFreeCell(chosen, Grid);
            if (cell is not { } free)
                return null;
            var placement = new WidgetPlacement
            {
                WidgetId = widgetId,
                Name = SuggestName(widget.Manifest.Name),
                Column = free.Column,
                Row = free.Row,
                Size = chosen,
            };
            _layout.Pages[page].Widgets.Add(placement);
            await CreateRuntimeAsync(placement, cancellationToken);
            if (_runtimes.TryGetValue(placement.InstanceId, out var runtime))
            {
                var visible = _active && page == CurrentPage && _fullscreen is null;
                runtime.Context.IsAsleep = !visible;
                runtime.LastFrame = await runtime.RenderAsync(RenderReason.Initial, cancellationToken);
                if (visible)
                    await runtime.CallAsync("OnWakeAsync", (i, ct) => i.OnWakeAsync(ct), cancellationToken);
                else
                    await runtime.CallAsync("OnSleepAsync", (i, ct) => i.OnSleepAsync(ct), cancellationToken);
            }
            await CommitLayoutAsync(page, cancellationToken);
            return placement.InstanceId;
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>Tira o widget do layout: o plugin recebe OnRemovedAsync e os dados da instância são apagados.</summary>
    public async Task RemoveWidgetAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            var page = _layout.Pages.FindIndex(p => p.Widgets.Any(w => w.InstanceId == instanceId));
            if (page < 0)
                return;
            _layout.Pages[page].Widgets.RemoveAll(w => w.InstanceId == instanceId);
            await DestroyRuntimeAsync(instanceId, cancellationToken);
            await CommitLayoutAsync(page, cancellationToken);
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>Move o widget para outra célula da mesma página. False se não couber ali.</summary>
    public async Task<bool> MoveWidgetAsync(Guid instanceId, int column, int row, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            var page = _layout.Pages.FindIndex(p => p.Widgets.Any(w => w.InstanceId == instanceId));
            if (page < 0)
                return false;
            var placement = _layout.Pages[page].Widgets.First(w => w.InstanceId == instanceId);
            if (!Grid.Fits(column, row, placement.Size))
                return false;
            if (_layout.Pages[page].Widgets.Any(w => w != placement && w.Overlaps(column, row, placement.Size)))
                return false;
            placement.Column = column;
            placement.Row = row;
            if (_runtimes.TryGetValue(instanceId, out var runtime))
                await SyncGeometryAsync(runtime, cancellationToken);
            await CommitLayoutAsync(page, cancellationToken);
            return true;
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>
    /// Troca dois widgets do mesmo tamanho e da mesma página de lugar: cada um vai para a posição do outro.
    /// False se não estão na mesma página ou têm tamanhos diferentes.
    /// </summary>
    public async Task<bool> SwapWidgetsAsync(Guid first, Guid second, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            var page = _layout.Pages.FindIndex(p => p.Widgets.Any(w => w.InstanceId == first));
            if (page < 0 || first == second)
                return false;
            var a = _layout.Pages[page].Widgets.First(w => w.InstanceId == first);
            if (_layout.Pages[page].Widgets.FirstOrDefault(w => w.InstanceId == second) is not { } b || a.Size != b.Size)
                return false;
            (a.Column, a.Row, b.Column, b.Row) = (b.Column, b.Row, a.Column, a.Row);
            foreach (var id in new[] { first, second })
                if (_runtimes.TryGetValue(id, out var runtime))
                    await SyncGeometryAsync(runtime, cancellationToken);
            await CommitLayoutAsync(page, cancellationToken);
            return true;
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>
    /// Põe uma cópia do widget em <paramref name="page"/>, em <paramref name="at"/>: mesmo tipo e tamanho, nome novo
    /// ("Relógio 2") e as configurações clonáveis e arquivos da original. Devolve o id da cópia, ou null se o plugin
    /// não está instalado ou se ela não cabe ali.
    /// </summary>
    public async Task<Guid?> DuplicateWidgetAsync(Guid instanceId, int page, (int Column, int Row) at, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            if (page < 0 || page >= _layout.Pages.Count ||
                _layout.AllPlacements.FirstOrDefault(p => p.InstanceId == instanceId) is not { } source ||
                _catalog.Find(source.WidgetId) is not { } widget)
                return null;
            var target = _layout.Pages[page];
            if (!target.CanPlace(at.Column, at.Row, source.Size, grid: Grid))
                return null;

            var placement = new WidgetPlacement
            {
                WidgetId = source.WidgetId,
                Name = SuggestName(CopyBaseName(source, widget.Manifest.Name)),
                Column = at.Column,
                Row = at.Row,
                Size = source.Size,
            };
            // As configurações vão antes de criar a instância: o plugin já abre com elas.
            await new InstanceStorage(InstancesDirectory, instanceId)
                .CloneToAsync(new InstanceStorage(InstancesDirectory, placement.InstanceId), cancellationToken);
            target.Widgets.Add(placement);
            await CreateRuntimeAsync(placement, cancellationToken);
            if (_runtimes.TryGetValue(placement.InstanceId, out var runtime))
            {
                var visible = _active && page == CurrentPage && _fullscreen is null;
                runtime.Context.IsAsleep = !visible;
                runtime.LastFrame = await runtime.RenderAsync(RenderReason.Initial, cancellationToken);
                if (visible)
                    await runtime.CallAsync("OnWakeAsync", (i, ct) => i.OnWakeAsync(ct), cancellationToken);
                else
                    await runtime.CallAsync("OnSleepAsync", (i, ct) => i.OnSleepAsync(ct), cancellationToken);
            }
            await CommitLayoutAsync(page, cancellationToken);
            return placement.InstanceId;
        }
        finally
        {
            _state.Release();
        }
    }

    // Base do nome da cópia: o nome que a pessoa deu, ou o do widget se era só o sugerido ("Relógio 2" vira "Relógio 3").
    private static string CopyBaseName(WidgetPlacement source, string widgetName)
    {
        if (source.Name is not { Length: > 0 } name)
            return widgetName;
        var suffix = name.StartsWith(widgetName, StringComparison.OrdinalIgnoreCase) ? name[widgetName.Length..] : null;
        return suffix is not null && (suffix.Length == 0 || (suffix[0] == ' ' && int.TryParse(suffix.AsSpan(1), out _)))
            ? widgetName
            : name;
    }

    /// <summary>
    /// Leva o widget (a mesma instância, com as configurações) para <paramref name="page"/>, em <paramref name="at"/>.
    /// Na mesma página é um mover comum. False se ele não cabe ali.
    /// </summary>
    public async Task<bool> MoveWidgetToPageAsync(Guid instanceId, int page, (int Column, int Row) at, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            var from = _layout.Pages.FindIndex(p => p.Widgets.Any(w => w.InstanceId == instanceId));
            if (from < 0 || page < 0 || page >= _layout.Pages.Count)
                return false;
            var placement = _layout.Pages[from].Widgets.First(w => w.InstanceId == instanceId);
            var target = _layout.Pages[page];
            if (!target.CanPlace(at.Column, at.Row, placement.Size, except: instanceId, grid: Grid))
                return false;

            _layout.Pages[from].Widgets.Remove(placement);
            placement.Column = at.Column;
            placement.Row = at.Row;
            target.Widgets.Add(placement);

            if (_runtimes.TryGetValue(instanceId, out var runtime))
            {
                if (ReferenceEquals(_pressTarget, runtime))
                    _pressTarget = null;
                if (ReferenceEquals(_fullscreen, runtime) && page != from)
                {
                    // Indo para outra página, sai da tela cheia: senão ela cobriria a página que ficou no aparelho.
                    _fullscreen = null;
                    runtime.Context.IsFullscreen = false;
                    await runtime.CallAsync("OnFullscreenChangedAsync", (i, ct) => i.OnFullscreenChangedAsync(false, ct), cancellationToken);
                    runtime.LastFrame = await runtime.RenderAsync(RenderReason.FullscreenChanged, cancellationToken) ?? runtime.LastFrame;
                }
                await SyncGeometryAsync(runtime, cancellationToken);
                var visible = _active && page == CurrentPage && _fullscreen is null;
                if (visible && runtime.Context.IsAsleep)
                {
                    runtime.Context.IsAsleep = false;
                    await runtime.CallAsync("OnWakeAsync", (i, ct) => i.OnWakeAsync(ct), cancellationToken);
                    runtime.LastFrame = await runtime.RenderAsync(RenderReason.Resumed, cancellationToken) ?? runtime.LastFrame;
                }
                else if (!visible && !runtime.Context.IsAsleep)
                    await SleepAsync(runtime, cancellationToken);
            }
            await CommitLayoutAsync(from == CurrentPage ? from : page, cancellationToken);
            return true;
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>
    /// Muda o tamanho de um widget no lugar onde ele está. A instância é recriada no tamanho novo
    /// (o contrato fixa o tamanho por instância), mas mantém o id, as configurações e os arquivos.
    /// False se o widget não suporta o tamanho ou se ele não cabe ali.
    /// </summary>
    public async Task<bool> ResizeWidgetAsync(Guid instanceId, WidgetSize size, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            var page = _layout.Pages.FindIndex(p => p.Widgets.Any(w => w.InstanceId == instanceId));
            if (page < 0)
                return false;
            var placement = _layout.Pages[page].Widgets.First(w => w.InstanceId == instanceId);
            if (placement.Size == size)
                return true;
            if (_catalog.Find(placement.WidgetId) is not { } widget || !widget.Manifest.SupportedSizes.Contains(size))
                return false;
            if (!Grid.Fits(placement.Column, placement.Row, size))
                return false;
            if (_layout.Pages[page].Widgets.Any(w => w != placement && w.Overlaps(placement.Column, placement.Row, size)))
                return false;

            if (_runtimes.Remove(instanceId, out var old))
            {
                if (ReferenceEquals(_fullscreen, old))
                    _fullscreen = null;
                if (ReferenceEquals(_pressTarget, old))
                    _pressTarget = null;
                await old.DisposeAsync(); // sem OnRemovedAsync: os dados da instância ficam
            }

            placement.Size = size;
            await CreateRuntimeAsync(placement, cancellationToken);
            if (_runtimes.TryGetValue(instanceId, out var runtime))
            {
                var visible = _active && page == CurrentPage && _fullscreen is null;
                runtime.Context.IsAsleep = !visible;
                runtime.LastFrame = await runtime.RenderAsync(RenderReason.Initial, cancellationToken);
                if (visible)
                    await runtime.CallAsync("OnWakeAsync", (i, ct) => i.OnWakeAsync(ct), cancellationToken);
                else
                    await runtime.CallAsync("OnSleepAsync", (i, ct) => i.OnSleepAsync(ct), cancellationToken);
            }
            await CommitLayoutAsync(page, cancellationToken);
            return true;
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>
    /// Troca a moldura dos tiles de uma página. Os widgets cuja área de conteúdo mudou recebem
    /// <see cref="IWidgetInstance.OnSizeChangedAsync"/> e desenham de novo; a página é redesenhada inteira.
    /// </summary>
    public async Task SetPageFrameAsync(int page, TileFrame frame, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            if (page < 0 || page >= _layout.Pages.Count || _layout.Pages[page].Frame == frame)
                return;
            _layout.Pages[page].Frame = frame;
            foreach (var runtime in RuntimesOn(page).ToList())
                await SyncGeometryAsync(runtime, cancellationToken);
            await CommitLayoutAsync(page, cancellationToken);
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>Nova página. Sem nome (ou com um já usado), ganha o primeiro "Página N" livre.</summary>
    public async Task<int> AddPageAsync(string? name = null, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            name = name?.Trim();
            // A página nova copia a moldura da atual: quem mudou o visual não precisa repetir em cada página.
            _layout.Pages.Add(new LayoutPage
            {
                Name = string.IsNullOrEmpty(name) ? NextPageName() : UniquePageName(name),
                Frame = FrameOfPage(CurrentPage),
            });
            await CommitLayoutAsync(-1, cancellationToken);
            return _layout.Pages.Count - 1;
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>
    /// Muda a página de lugar na ordem (a do swipe e das miniaturas). A página atual continua a mesma,
    /// só o número dela muda; widgets e configurações vão junto.
    /// </summary>
    public async Task<bool> MovePageAsync(int from, int to, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            var count = _layout.Pages.Count;
            if (from < 0 || from >= count || to < 0 || to >= count || from == to)
                return false;
            var current = _layout.Pages[CurrentPage];
            var page = _layout.Pages[from];
            _layout.Pages.RemoveAt(from);
            _layout.Pages.Insert(to, page);
            CurrentPage = _layout.Pages.IndexOf(current);
            await CommitLayoutAsync(-1, cancellationToken);
            return true;
        }
        finally
        {
            _state.Release();
        }
    }

    /// <summary>Remove uma página (precisa sobrar pelo menos uma). Com widgets, só se <paramref name="withWidgets"/>: eles são apagados.</summary>
    public async Task<bool> RemovePageAsync(int page, bool withWidgets = false, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            if (_layout.Pages.Count <= 1 || page < 0 || page >= _layout.Pages.Count)
                return false;
            var removed = _layout.Pages[page];
            if (removed.Widgets.Count > 0 && !withWidgets)
                return false;

            // Saindo da página que está no aparelho: mostra a vizinha antes de apagar.
            if (page == CurrentPage)
                await GoToPageUnlockedAsync(page == 0 ? 1 : page - 1, Transition.None, cancellationToken);
            foreach (var placement in removed.Widgets.ToList())
                await DestroyRuntimeAsync(placement.InstanceId, cancellationToken);

            var current = _layout.Pages[CurrentPage];
            _layout.Pages.Remove(removed);
            CurrentPage = _layout.Pages.IndexOf(current);
            await CommitLayoutAsync(-1, cancellationToken);
            return true;
        }
        finally
        {
            _state.Release();
        }
    }

    // Tira a instância de vez: avisa o plugin, descarta e apaga configurações e arquivos dela.
    private async Task DestroyRuntimeAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (!_runtimes.Remove(instanceId, out var runtime))
            return;
        if (ReferenceEquals(_fullscreen, runtime))
            _fullscreen = null;
        if (ReferenceEquals(_pressTarget, runtime))
            _pressTarget = null;
        await runtime.CallAsync("OnRemovedAsync", (i, ct) => i.OnRemovedAsync(ct), cancellationToken);
        await runtime.DisposeAsync();
        runtime.Context.Storage.DeleteAll();
    }

    /// <summary>Renomeia. Recusa (false) nome vazio ou já usado por outra página: não existem duas com o mesmo nome.</summary>
    public async Task<bool> RenamePageAsync(int page, string name, CancellationToken cancellationToken = default)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            name = name.Trim();
            if (page < 0 || page >= _layout.Pages.Count || name.Length == 0 || IsPageNameTaken(name, page))
                return false;
            _layout.Pages[page].Name = name;
            await CommitLayoutAsync(-1, cancellationToken);
            return true;
        }
        finally
        {
            _state.Release();
        }
    }

    public bool IsPageNameTaken(string name, int exceptPage = -1) =>
        _layout.Pages.Where((_, i) => i != exceptPage).Any(p => string.Equals(p.Name.Trim(), name.Trim(), StringComparison.CurrentCultureIgnoreCase));

    private string NextPageName()
    {
        for (var n = 1; ; n++)
            if (!IsPageNameTaken($"Página {n}"))
                return $"Página {n}";
    }

    private string UniquePageName(string name, int exceptPage = -1)
    {
        if (!IsPageNameTaken(name, exceptPage))
            return name;
        for (var n = 2; ; n++)
            if (!IsPageNameTaken($"{name} {n}", exceptPage))
                return $"{name} {n}";
    }

    // Layouts antigos podem ter nomes repetidos (o "Nova página" de antes gerava): a segunda em diante ganha número.
    private bool FixDuplicatePageNames()
    {
        var changed = false;
        for (var i = 1; i < _layout.Pages.Count; i++)
        {
            var page = _layout.Pages[i];
            if (_layout.Pages.Take(i).Any(p => string.Equals(p.Name.Trim(), page.Name.Trim(), StringComparison.CurrentCultureIgnoreCase)))
            {
                var unique = UniquePageName(page.Name.Trim(), i);
                _logger.LogInformation("Página repetida \"{Name}\" renomeada para \"{Unique}\"", page.Name, unique);
                page.Name = unique;
                changed = true;
            }
        }
        return changed;
    }

    // Grava o layout e avisa a UI na hora. O redesenho do aparelho (página inteira pelo USB) vai em
    // segundo plano: quem editou não espera por ele, e edições seguidas viram um redesenho só.
    private Task CommitLayoutAsync(int changedPage, CancellationToken cancellationToken)
    {
        _store.Save(_layout);
        LayoutChanged?.Invoke();
        if (_active && changedPage == CurrentPage && Interlocked.Exchange(ref _redrawPending, 1) == 0)
            _ = Task.Run(() => RedrawAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private int _redrawPending;

    private async Task RedrawAsync(CancellationToken cancellationToken)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Exchange(ref _redrawPending, 0);
            if (_active)
                await ShowCurrentAsync(Transition.None, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            _logger.LogDebug("Redesenho depois de editar o layout falhou: {Message}", ex.Message);
        }
        finally
        {
            _state.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        if (_flushLoop is not null)
            await _flushLoop;
        foreach (var runtime in _runtimes.Values)
            await runtime.DisposeAsync();
        _runtimes.Clear();
        if (_options.SharedPlugins is null)
            await _catalog.DisposeAsync();
    }

    // --- IWidgetContextOwner

    ValueTask IWidgetContextOwner.PresentAsync(WidgetContext context, WidgetFrame frame, CancellationToken cancellationToken)
    {
        if (!_runtimes.TryGetValue(context.InstanceId, out var runtime))
            return ValueTask.CompletedTask;
        Accept(runtime, frame);
        return ValueTask.CompletedTask;
    }

    ValueTask<bool> IWidgetContextOwner.OpenPluginSettingsAsync(WidgetContext context, CancellationToken cancellationToken)
    {
        if (!_runtimes.TryGetValue(context.InstanceId, out var runtime) || _catalog.SettingsOf(runtime.Widget.PluginDirectory) is null
            || PluginSettingsRequested is not { } requested)
            return ValueTask.FromResult(false);
        requested(runtime.Widget.PluginDirectory);
        return ValueTask.FromResult(true);
    }

    void IWidgetContextOwner.RequestRender(WidgetContext context)
    {
        if (!_runtimes.TryGetValue(context.InstanceId, out var runtime) || !runtime.TryRequestRender())
            return;
        _ = Task.Run(async () =>
        {
            if (await runtime.RenderAsync(RenderReason.Requested, _stopping.Token) is { } frame)
                Accept(runtime, frame, wholeFrame: true);
        });
    }

    async ValueTask<bool> IWidgetContextOwner.RequestFullscreenAsync(WidgetContext context, bool fullscreen, CancellationToken cancellationToken)
    {
        if (!_runtimes.TryGetValue(context.InstanceId, out var runtime) || !runtime.Widget.Manifest.SupportsFullscreen)
            return false;

        if (runtime.InCall)
        {
            // Pedido de dentro de uma chamada do próprio widget (um swipe no OnTouchAsync, por exemplo). Ele
            // segura a vez dele até voltar, e a troca precisa chamá-lo (OnFullscreenChangedAsync e RenderAsync):
            // esperar aqui travaria o widget e, com _state preso, a tela inteira. A troca roda quando ele soltar.
            if (fullscreen && _fullscreen is { } other && !ReferenceEquals(other, runtime))
                return false;
            _ = Task.Run(async () =>
            {
                try
                {
                    await SwitchFullscreenAsync(runtime, context, fullscreen, _stopping.Token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "{Widget}: falha ao trocar a tela cheia", runtime.Name);
                }
            });
            return true;
        }

        return await SwitchFullscreenAsync(runtime, context, fullscreen, cancellationToken);
    }

    private async Task<bool> SwitchFullscreenAsync(WidgetRuntime runtime, WidgetContext context, bool fullscreen, CancellationToken cancellationToken)
    {
        await _state.WaitAsync(cancellationToken);
        try
        {
            if (fullscreen == context.IsFullscreen)
                return true;
            if (fullscreen && _fullscreen is not null)
                return false;

            context.IsFullscreen = fullscreen;
            _fullscreen = fullscreen ? runtime : null;
            await runtime.CallAsync("OnFullscreenChangedAsync", (i, ct) => i.OnFullscreenChangedAsync(fullscreen, ct), cancellationToken);
            runtime.LastFrame = await runtime.RenderAsync(RenderReason.FullscreenChanged, cancellationToken);
            await ShowCurrentAsync(Transition.None, cancellationToken);
            return true;
        }
        finally
        {
            _state.Release();
        }
    }

    // --- IWidgetHostFactory

    IWidgetHost IWidgetHostFactory.Create(WidgetManifest manifest, string pluginDirectory) =>
        new WidgetHostInfo(pluginDirectory, _loggerFactory, _time, _options.Theme);

    // --- interno

    // Quadro de RenderAsync vale inteiro (o contrato ignora a região suja); o de PresentAsync pode vir parcial.
    private void Accept(WidgetRuntime runtime, WidgetFrame frame, bool wholeFrame = false)
    {
        runtime.LastFrame = frame;
        if (!_active || runtime.Context.IsAsleep || !IsVisible(runtime))
            return;
        var drawn = wholeFrame && frame.Dirty is not null ? new WidgetFrame(frame.Size, frame.Format, frame.Pixels, frame.Stride) : frame;
        _compositor.Draw(ShapeOf(runtime), drawn);
    }

    private bool IsVisible(WidgetRuntime runtime) =>
        _fullscreen is { } full ? ReferenceEquals(full, runtime) : PageOf(runtime) == CurrentPage;

    private int PageOf(WidgetRuntime runtime) =>
        _layout.Pages.FindIndex(p => p.Widgets.Contains(runtime.Placement));

    // Lugar do widget na tela: as células com a moldura da página, ou a tela inteira sem moldura.
    private TileShape ShapeOf(WidgetRuntime runtime) =>
        runtime.Context.IsFullscreen
            ? new TileShape(PixelRect.FromSize(Grid.Screen))
            : new TileShape(runtime.Placement.BoundsIn(Grid), FrameOfPage(PageOf(runtime)));

    private TileFrame FrameOfPage(int page) =>
        page >= 0 && page < _layout.Pages.Count ? _layout.Pages[page].Frame : TileFrame.Default;

    /// <summary>Tempo mínimo que o tile fica afundado, para um toque rápido aparecer em toda tela.</summary>
    /// <summary>Tile afundado agora na tela, se algum (para os testes).</summary>
    internal TileShape? PressedTile => _compositor.Pressed;

    internal static readonly TimeSpan MinPressVisible = TimeSpan.FromMilliseconds(120);

    // Afunda o tile do toque (feedback visual). O compositor desenha, então vale para todo dispositivo.
    private void ShowPress(WidgetRuntime target)
    {
        EndPressNow();
        if (!_active || _fullscreen is not null || target.Context.IsAsleep || !IsVisible(target))
            return;
        _compositor.Press(ShapeOf(target), target.LastFrame);
        _shownPress = target;
        _shownPressAt = _time.GetTimestamp();
        _pressVersion++;
    }

    private void EndPressNow()
    {
        if (_shownPress is not { } shown)
            return;
        _shownPress = null;
        _pressVersion++;
        // Com o último quadro do widget: se ele mudou com o toque, já volta mudado.
        _compositor.Unpress(shown.LastFrame);
    }

    // Solta o tile, mas só depois de MinPressVisible desde que afundou.
    private void EndPressSoon()
    {
        if (_shownPress is null)
            return;
        var remaining = MinPressVisible - _time.GetElapsedTime(_shownPressAt);
        if (remaining <= TimeSpan.Zero)
        {
            EndPressNow();
            return;
        }
        var version = _pressVersion;
        var stopping = _stopping.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(remaining, _time, stopping);
                await _state.WaitAsync(stopping);
                try
                {
                    if (version == _pressVersion)
                        EndPressNow();
                }
                finally
                {
                    _state.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }, CancellationToken.None);
    }

    /// <summary>Folga do toque: até onde, fora das células, um toque ainda conta para o widget (metade do espaço da grade).</summary>
    internal const int TouchSlop = 2;

    // O toque vale para o widget cujas células, alargadas em TouchSlop, contêm o ponto; a moldura e o
    // espaço entre dois widgets vizinhos contam. Se dois servem, ganha o mais perto.
    private WidgetRuntime? HitTest(int x, int y)
    {
        if (_fullscreen is not null)
            return _fullscreen;
        if (CurrentPage >= _layout.Pages.Count)
            return null;
        WidgetPlacement? best = null;
        var bestDistance = int.MaxValue;
        foreach (var placement in _layout.Pages[CurrentPage].Widgets)
        {
            var cell = Reach(placement.BoundsIn(Grid));
            var dx = Math.Max(0, Math.Max(cell.X - x, x - (cell.Right - 1)));
            var dy = Math.Max(0, Math.Max(cell.Y - y, y - (cell.Bottom - 1)));
            if (dx > TouchSlop || dy > TouchSlop)
                continue;
            var distance = dx * dx + dy * dy;
            if (distance < bestDistance)
                (best, bestDistance) = (placement, distance);
        }
        return best is not null && _runtimes.TryGetValue(best.InstanceId, out var runtime) ? runtime : null;
    }

    // Célula de um widget para o toque: na borda da grade ela vai até a beira da tela, para a folga
    // das bordas não virar um lugar morto.
    private PixelRect Reach(PixelRect cell)
    {
        var area = Grid.Area;
        var left = cell.X <= area.X ? 0 : cell.X;
        var top = cell.Y <= area.Y ? 0 : cell.Y;
        var right = cell.Right >= area.Right ? Grid.Screen.Width : cell.Right;
        var bottom = cell.Bottom >= area.Bottom ? Grid.Screen.Height : cell.Bottom;
        return new PixelRect(left, top, right - left, bottom - top);
    }

    // Acerta moldura e área de conteúdo do contexto depois de mudar a moldura da página ou a posição.
    // Se a área mudou, avisa o widget e pede um quadro novo no tamanho certo.
    private async Task SyncGeometryAsync(WidgetRuntime runtime, CancellationToken cancellationToken)
    {
        var frame = FrameOfPage(PageOf(runtime));
        var bounds = runtime.Placement.BoundsIn(Grid);
        var size = frame.ContentSize(new PixelSize(bounds.Width, bounds.Height));
        runtime.Context.Frame = frame;
        if (runtime.Context.ContentSize == size)
            return;
        runtime.Context.ContentSize = size;
        if (runtime.Context.IsFullscreen)
            return; // ao sair da tela cheia o widget já desenha no tamanho novo
        await runtime.CallAsync("OnSizeChangedAsync", (i, ct) => i.OnSizeChangedAsync(size, ct), cancellationToken);
        runtime.LastFrame = await runtime.RenderAsync(RenderReason.SizeChanged, cancellationToken);
    }

    private static WidgetRuntime? Take(ref WidgetRuntime? slot)
    {
        var value = slot;
        slot = null;
        return value;
    }

    private async Task GoToPageUnlockedAsync(int page, Transition transition, CancellationToken cancellationToken)
    {
        if (page < 0 || page >= _layout.Pages.Count || page == CurrentPage)
            return;
        foreach (var runtime in RuntimesOn(CurrentPage))
            await SleepAsync(runtime, cancellationToken);
        CurrentPage = page;
        _layout.CurrentPageId = _layout.Pages[page].Id;
        _store.Save(_layout);
        if (_active)
        {
            await WakePageAsync(page, cancellationToken);
            await ShowCurrentAsync(transition, cancellationToken);
        }
    }

    private async Task WakePageAsync(int page, CancellationToken cancellationToken)
    {
        foreach (var runtime in RuntimesOn(page).Where(r => r.Context.IsAsleep))
        {
            runtime.Context.IsAsleep = false;
            await runtime.CallAsync("OnWakeAsync", (i, ct) => i.OnWakeAsync(ct), cancellationToken);
            runtime.LastFrame = await runtime.RenderAsync(RenderReason.Resumed, cancellationToken) ?? runtime.LastFrame;
        }
    }

    private async Task SleepAsync(WidgetRuntime runtime, CancellationToken cancellationToken)
    {
        runtime.Context.IsAsleep = true;
        await runtime.CallAsync("OnSleepAsync", (i, ct) => i.OnSleepAsync(ct), cancellationToken);
    }

    private Task ShowCurrentAsync(Transition transition, CancellationToken cancellationToken)
    {
        var widgets = _fullscreen is { } full
            ? [(ShapeOf(full), full.LastFrame)]
            : RuntimesOn(CurrentPage).Select(r => (ShapeOf(r), r.LastFrame)).Concat(ProblemTilesOn(CurrentPage)).ToList();
        var background = _fullscreen is null ? FrameOfPage(CurrentPage).Background : new WidgetColor(0, 0, 0);
        return _compositor.ShowPageAsync(background, widgets, transition, cancellationToken).AsTask();
    }

    // Widgets da página que não estão funcionando, com o aviso desenhado no lugar deles.
    private IEnumerable<(TileShape Shape, WidgetFrame? Frame)> ProblemTilesOn(int page)
    {
        if (_options.ProblemTile is not { } draw || page >= _layout.Pages.Count)
            yield break;
        var frame = FrameOfPage(page);
        foreach (var placement in _layout.Pages[page].Widgets)
        {
            if (!placement.FitsIn(Grid) || ProblemOf(placement.InstanceId) is not { } problem)
                continue;
            var shape = new TileShape(placement.BoundsIn(Grid), frame);
            var content = shape.Content;
            if (content.Width < 1 || content.Height < 1)
                continue;
            var size = new PixelSize(content.Width, content.Height);
            WidgetFrame? tile;
            try
            {
                tile = draw(new ProblemTileRequest(WidgetProblemText.Title(problem), WidgetProblemText.Widget(placement, problem),
                    WidgetProblemText.Plugin(problem), size));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Aviso do widget {Instance} não pôde ser desenhado", placement.InstanceId);
                continue;
            }
            if (tile is not null && tile.Size == size)
                yield return (shape, tile);
        }
    }

    private IEnumerable<WidgetRuntime> RuntimesOn(int page) =>
        page < _layout.Pages.Count
            ? _layout.Pages[page].Widgets.Select(w => _runtimes.GetValueOrDefault(w.InstanceId)).OfType<WidgetRuntime>()
            : [];

    private async Task CreateRuntimeAsync(WidgetPlacement placement, CancellationToken cancellationToken)
    {
        // Um widget que não sobe fica com a posição vazia; os outros e o manager seguem.
        try
        {
            await CreateRuntimeUnsafeAsync(placement, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Widget {WidgetId} ({Instance}) não subiu; a posição fica vazia", placement.WidgetId, placement.InstanceId);
        }
    }

    private async Task CreateRuntimeUnsafeAsync(WidgetPlacement placement, CancellationToken cancellationToken)
    {
        if (_catalog.Find(placement.WidgetId) is not { } widget)
        {
            _logger.LogWarning("Widget {WidgetId} do layout não está instalado; a posição fica vazia", placement.WidgetId);
            return;
        }
        if (!widget.Manifest.SupportedSizes.Contains(placement.Size))
        {
            var size = widget.Manifest.SupportedSizes[0];
            var resized = new WidgetPlacement { Column = placement.Column, Row = placement.Row, Size = size };
            if (!resized.FitsIn(Grid))
            {
                _logger.LogWarning("{Name} não cabe em {Column},{Row} no tamanho {Size}; a posição fica vazia",
                    widget.Manifest.Name, placement.Column, placement.Row, size);
                return;
            }
            placement.Size = size;
        }

        var logger = _loggerFactory.CreateLogger($"Widget.{widget.Manifest.Name}");
        var storage = new InstanceStorage(InstancesDirectory, placement.InstanceId);
        var context = new WidgetContext(placement.InstanceId, placement.Size,
            new WidgetHostInfo(widget.PluginDirectory, _loggerFactory, _time, _options.Theme),
            storage, new LoggingActions(logger), logger, this) { ScreenSize = Grid.Screen };
        var page = _layout.Pages.FindIndex(p => p.Widgets.Contains(placement));
        context.Frame = FrameOfPage(page);
        var bounds = placement.BoundsIn(Grid);
        context.ContentSize = context.Frame.ContentSize(new PixelSize(bounds.Width, bounds.Height));
        var runtime = new WidgetRuntime(widget, placement, context, logger) { FrameChanged = id => FrameChanged?.Invoke(id) };
        if (await runtime.CreateAsync(cancellationToken))
            _runtimes[placement.InstanceId] = runtime;
    }

    // Primeira execução: um de cada widget instalado, na primeira posição livre.
    private void PlaceDefaults()
    {
        var page = _layout.Pages[0];
        foreach (var widget in _catalog.Widgets)
        {
            var size = widget.Manifest.SupportedSizes[0];
            if (page.FindFreeCell(size, Grid) is not { } cell)
                break;
            page.Widgets.Add(new WidgetPlacement { WidgetId = widget.Manifest.Id, Column = cell.Column, Row = cell.Row, Size = size });
        }
        _store.Save(_layout);
        _logger.LogInformation("Layout inicial criado com {Count} widgets", page.Widgets.Count);
    }

    private async Task FlushLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.FlushInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!_active)
                    continue;
                try
                {
                    await _compositor.FlushAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    _logger.LogDebug("Envio ao aparelho falhou: {Message}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MudBlazor.Services;
using OpenWigi.Host;
using OpenWigi.Manager.Services;
using OpenWigi.Manager.Tray;
using OpenWigi.Sdk;

namespace OpenWigi.Manager;

/// <summary>
/// O manager roda no tray de cada usuário. Ele é o agente (fala com o serviço e desenha os widgets
/// quando tem a tela) e, quando pedido, abre a janela de configuração.
///   --tray      começa só no ícone (é o que o início com o Windows usa)
///   --autostart aberto pela entrada Run da máquina: sai se o usuário desligou o início com o Windows
///   --plugins   pasta de plugins alternativa
///   --open      abre a janela numa tela (ex.: /widgets)
///   --preview   abre a prévia destacada
/// </summary>
public partial class App : System.Windows.Application
{
    private Mutex? _single;
    private EventWaitHandle? _showSignal;
    private ServiceProvider? _services;
    private TrayIcon? _tray;
    private MainWindow? _window;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Erros que escapam: o manager avisa e segue rodando sempre que dá. Só o que o .NET não deixa
        // segurar (erro numa thread de fundo) fecha, e mesmo assim com a janela de erro e o relatório.
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            OnUnexpectedError(args.Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
            ErrorReport.Write(args.Exception, "Erro numa tarefa em segundo plano (o manager seguiu rodando).");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                ErrorReport.Show(ex, "O OpenWigiDash encontrou um erro e vai fechar.");
        };

        try
        {
            await StartAsync(e);
        }
        catch (Exception ex)
        {
            ErrorReport.Show(ex, "O OpenWigiDash não conseguiu abrir.");
            _tray?.Dispose();
            try
            {
                _single?.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // O mutex não era desta instância.
            }
            Shutdown(1);
        }
    }

    private async Task StartAsync(StartupEventArgs e)
    {
        // Aberto com a conta de outra pessoa ("Executar como administrador" com a senha de um admin): as pastas,
        // o WebView2 e o nome na tela do serviço seriam dessa outra conta. Avisa e não abre.
        if (SessionOwner.OtherOwner() is { } owner)
        {
            StartupLog.Write($"Aberto como {Environment.UserName} na sessão de {owner}: saindo.");
            MessageBox.Show(
                $"O OpenWigiDash foi aberto com a conta \"{Environment.UserName}\", mas esta sessão do Windows é de \"{owner}\".\n\n" +
                "Ele não precisa de administrador. Abra de novo normalmente (sem \"Executar como administrador\"), " +
                "para ele usar as configurações e a tela desta conta.",
                "OpenWigiDash", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown();
            return;
        }

        // Uma instância por sessão do Windows: os outros usuários têm a sua (o nome é "Local\").
        _single = new Mutex(true, @"Local\OpenWigiDashManager", out var first);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OpenWigiDashManager.Show");
        if (!first)
        {
            _showSignal.Set(); // a instância que já roda abre a janela
            Shutdown();
            return;
        }
        _ = Task.Run(WaitForShowSignal);

        _services = BuildServices(e.Args);
        var settings = _services.GetRequiredService<ManagerSettings>();
        settings.AdoptMachineAutostart();
        // A entrada Run da máquina abre o manager para todo usuário; quem desligou em Ajustes sai aqui.
        if (e.Args.Contains("--autostart") && !settings.StartWithWindows)
        {
            Shutdown();
            return;
        }
        var agent = _services.GetRequiredService<AgentClient>();
        var dashboard = _services.GetRequiredService<DashboardHost>();
        agent.Attach(dashboard);
        await dashboard.StartAsync();
        agent.Start();
        if (settings.NetworkDevices)
            await _services.GetRequiredService<NetworkDevices>().StartAsync();

        _services.GetRequiredService<ManagerSettings>().PreviewDetachRequested +=
            () => Dispatcher.BeginInvoke(new Action(ShowPreviewWindow));
        _services.GetRequiredService<PluginStore>().RestartRequested +=
            () => Dispatcher.BeginInvoke(new Action(RestartApp));
        _services.GetRequiredService<ProfileLibrary>().Reassigned +=
            deviceId => Dispatcher.BeginInvoke(new Action(() => OnProfileReassigned(deviceId)));
        _tray = new TrayIcon(agent, a => Dispatcher.BeginInvoke(a), ShowMainWindow, ShowPreviewWindow, ExitApp, TrayDisplays,
            route => ShowMainWindow(route));
        settings.ScreenWindowsChanged += () => Dispatcher.BeginInvoke(new Action(UpdateMonitorWindow));
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        UpdateMonitorWindow();
        _services.GetRequiredService<AppUpdates>().ExitRequested += () => Dispatcher.BeginInvoke(new Action(ExitApp));
        // Toasts do Windows e o sino da bandeja para versão nova do Manager, dos plugins e plugin novo na Loja.
        // Os eventos dos serviços seguram o objeto vivo.
        _ = new UpdateNotices(_services.GetRequiredService<WindowsToasts>(), _tray, _services.GetRequiredService<AppUpdates>(),
            _services.GetRequiredService<PluginStore>(), a => Dispatcher.BeginInvoke(a), route => ShowMainWindow(route));
        if (!e.Args.Contains("--tray"))
        {
            var open = Array.IndexOf(e.Args, "--open");
            ShowMainWindow(open >= 0 && open + 1 < e.Args.Length ? e.Args[open + 1] : null);
        }
        if (e.Args.Contains("--preview"))
            ShowPreviewWindow();
        if (dashboard.LayoutProblem is { } problem)
            _ = Dispatcher.BeginInvoke(new Action(() => MessageBox.Show(problem, "OpenWigiDash",
                MessageBoxButton.OK, MessageBoxImage.Warning)));
    }

    private DateTime _lastErrorNotice;

    private void OnUnexpectedError(Exception error)
    {
        // O WebView2 precisa de Direct3D para desenhar a janela. Numa sessão RDP desconectada (ou sem
        // GPU) ele falha ao abrir; isso não pode derrubar o agente, que segue desenhando no aparelho.
        if (error is System.Runtime.InteropServices.COMException && error.StackTrace?.Contains("WebView2") == true)
        {
            StartupLog.Write($"WebView2 não abriu: {error.Message} (0x{error.HResult:X8}).");
            _window?.CloseForExit();
            _window = null;
            _tray?.ShowBalloon("Não foi possível abrir a janela agora (sem vídeo nesta sessão). O painel continua rodando.");
            return;
        }

        // Depois de uma troca de tela (desbloqueio, troca de usuário, monitor ou driver) o controle do
        // WebView2 tenta recriar o Direct3D. Se a tela ainda não voltou, a recriação falha e o controle
        // fica morto: a janela mostra só o fundo do tema, sem a página. Ele não tenta de novo, então a
        // janela é trocada por uma nova, com um WebView2 novo, quando o vídeo já assentou.
        if (error.StackTrace?.Contains("GraphicsItemD3DImage") == true)
        {
            StartupLog.Write($"WebView2 não recuperou o vídeo depois de uma troca de tela ({error.Message}).");
            ScheduleWindowRebuild();
            return;
        }

        var report = ErrorReport.Write(error, "Erro inesperado (o manager seguiu rodando).");
        // Um aviso por minuto no máximo: erro que se repete não vira uma enxurrada de balões.
        if (DateTime.UtcNow - _lastErrorNotice < TimeSpan.FromMinutes(1))
            return;
        _lastErrorNotice = DateTime.UtcNow;
        var text = $"{error.Message} O OpenWigiDash continua rodando. Clique para ver os detalhes.";
        if (_tray is not null)
            _tray.ShowNotice("Algo deu errado", text, () => OpenReport(report));
        else
            ErrorReport.Show(error, "Algo deu errado, mas o OpenWigiDash continua rodando.");
    }

    private static void OpenReport(string? report)
    {
        try
        {
            var target = report ?? ErrorReport.Directory;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Sem programa para abrir .txt: o caminho está no balão e no log.
        }
    }

    private ServiceProvider BuildServices(string[] args)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Information));
        services.AddWpfBlazorWebView();
#if DEBUG
        services.AddBlazorWebViewDeveloperTools();
#endif
        services.AddMudServices();
        // Janela de ícones para as telas de configurações dos plugins (@inject IWidgetIconPicker). Scoped, como o IDialogService.
        services.AddScoped<IWidgetIconPicker, IconPicker>();
        services.AddSingleton<ManagerSettings>();
        services.AddSingleton<AgentClient>();
        services.AddSingleton<AppUpdates>();
        services.AddSingleton(_ => new WindowsToasts(ToastAppId, "OpenWigiDash", LoadResource("OpenWigi.Manager.Web.openwigidash-256.png"),
            a => Dispatcher.BeginInvoke(a)));
        var index = Array.IndexOf(args, "--plugins");
        var plugins = index >= 0 && index + 1 < args.Length
            ? args[index + 1]
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenWigiDash", "Widgets");
        services.AddSingleton(sp =>
        {
            // Instalado, os widgets que vêm junto ficam ao lado da pasta do manager (Program Files\OpenWigiDash\Widgets).
            var bundled = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Widgets"));
            var options = new DashboardOptions
            {
                PluginsDirectory = plugins,
                BundledPluginsDirectory = index < 0 && Directory.Exists(bundled) ? bundled : null,
                // A pasta do perfil que está na WigiDash principal (o original guarda os dados na raiz de ManagerPaths.Data).
                DataDirectory = ManagerPaths.Profiles.DataDirectoryOf(ManagerPaths.Profiles.ResolvePrimary()),
                // Widget quebrado aparece no aparelho e na prévia com o mesmo aviso do Canvas.
                ProblemTile = ProblemTileRenderer.Render,
            };
            return new DashboardHost(options, sp.GetRequiredService<AgentClient>().Sink, sp.GetRequiredService<ILoggerFactory>());
        });
        services.AddSingleton(sp => new NetworkDevices(sp.GetRequiredService<AgentClient>(), sp.GetRequiredService<DashboardHost>(),
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton(sp => new ProfileLibrary(sp.GetRequiredService<AgentClient>(), sp.GetRequiredService<ManagerSettings>(),
            sp.GetRequiredService<NetworkDevices>()));
        // A loja instala na mesma pasta de onde o manager carrega os plugins.
        services.AddSingleton(sp => new PluginStore(sp.GetRequiredService<ManagerSettings>(), sp.GetRequiredService<DashboardHost>(),
            plugins, sp.GetRequiredService<ILoggerFactory>()));
        return services.BuildServiceProvider();
    }

    private void ShowMainWindow() => ShowMainWindow(null);

    /// <summary>O AppUserModelID do Manager: o mesmo do atalho do menu Iniciar (Package.wxs), para o toast e a barra de tarefas.</summary>
    internal const string ToastAppId = "OpenWigiDash.Manager";

    private static byte[] LoadResource(string name)
    {
        using var stream = typeof(App).Assembly.GetManifestResourceStream(name);
        if (stream is null)
            return [];
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private void ShowMainWindow(string? route)
    {
        if (_window is null)
        {
            var created = new MainWindow(_services!);
            created.Closed += (_, _) =>
            {
                if (_window == created)
                    _window = null;
            };
            created.ReopenRequested += () => ReopenMainWindow(created);
            _window = created;
        }
        var window = _window;
        try
        {
            window.Show();
        }
        catch (Exception ex)
        {
            StartupLog.Write($"Show() da janela falhou: {ex.Message}");
            // Um Show() que falha no meio deixa a janela quebrada: reaproveitada, o próximo Show() dá
            // "O Visual raiz de um VisualTarget não pode ter um pai". Ela sai, e a próxima abertura cria
            // outra. O agente segue rodando no tray.
            if (_window == window)
                _window = null;
            try
            {
                window.CloseForExit();
            }
            catch (Exception)
            {
                // Sem HWND não há o que fechar.
            }
            _tray?.ShowBalloon($"Não foi possível abrir a janela: {ex.Message}");
            return;
        }
        if (_window is null)
            return; // o WebView2 não conseguiu abrir (ver DispatcherUnhandledException)
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
        if (route is not null)
            window.Navigate(route);
    }

    private System.Windows.Threading.DispatcherTimer? _rebuild;

    // Uma troca só, mesmo que o erro venha várias vezes seguidas, e com uma folga para o vídeo assentar.
    private void ScheduleWindowRebuild()
    {
        if (_window is not { } broken || _rebuild is not null)
            return;
        _rebuild = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _rebuild.Tick += (_, _) =>
        {
            _rebuild.Stop();
            _rebuild = null;
            StartupLog.Write("Reabrindo a janela para o WebView2 voltar a pintar.");
            ReopenMainWindow(broken);
        };
        _rebuild.Start();
    }

    // Troca a janela por uma nova (WebView2 novo). Só volta a abrir se ela estava aberta: escondida no
    // tray, a próxima abertura já cria a nova.
    private void ReopenMainWindow(MainWindow broken)
    {
        if (_window != broken)
            return;
        var wasVisible = broken.IsVisible;
        _window = null;
        broken.CloseForExit();
        if (wasVisible)
            ShowMainWindow();
    }

    // Mantém a pasta de plugins alternativa; troca a tela pedida pela Loja e tira o --tray e o --autostart.
    private static IEnumerable<string> RestartArguments(string route)
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "--tray" or "--autostart" or "--preview")
                continue;
            if (args[i] == "--open")
            {
                i++;
                continue;
            }
            yield return args[i];
        }
        yield return "--open";
        yield return route;
    }

    private PreviewWindow? _preview;

    private void ShowPreviewWindow()
    {
        if (_preview is null)
        {
            _preview = new PreviewWindow(_services!.GetRequiredService<AgentClient>());
            _preview.Closed += (_, _) => _preview = null;
            _preview.Show();
        }
        if (_preview.WindowState == WindowState.Minimized)
            _preview.WindowState = WindowState.Normal;
        _preview.Activate();
    }

    // As janelas abertas nos monitores, pelo id da ScreenWindow: a janela, o que ela mostra e a "forma" com que foi
    // aberta (mudou a forma, ela abre de novo).
    private sealed record OpenScreen(MonitorWindow Window, IScreenSource Source,
        (ScreenWindowKind Kind, int Width, int Height, string? Target, int Columns, int Rows) Shape, string Name);

    private readonly Dictionary<Guid, OpenScreen> _screens = [];
    private bool _updatingMonitor;
    private bool _monitorPending;

    // Abre, fecha ou troca as janelas nos monitores conforme Conexões. Async (o painel de um monitor próprio abre os
    // widgets), então pedidos que chegam no meio (o lugar gravado a cada arrasto) são juntados e rodam de novo no fim.
    private async void UpdateMonitorWindow()
    {
        if (_updatingMonitor)
        {
            _monitorPending = true;
            return;
        }
        _updatingMonitor = true;
        try
        {
            do
            {
                _monitorPending = false;
                await UpdateScreensAsync();
            }
            while (_monitorPending);
        }
        catch (Exception ex)
        {
            _services?.GetRequiredService<ILoggerFactory>().CreateLogger<App>().LogError(ex, "Falha ao abrir as janelas nos monitores");
        }
        finally
        {
            _updatingMonitor = false;
        }
    }

    // As telas de outros PCs abertas, para a cor e o menu da bandeja. Na thread da UI.
    private IReadOnlyList<TrayDisplay> TrayDisplays()
    {
        var settings = _services!.GetRequiredService<ManagerSettings>();
        return _screens
            .Where(s => s.Value.Source is RemoteScreenSource)
            .Select(s => new TrayDisplay(settings.ScreenWindowOf(s.Key)?.Name ?? "Outro PC", s.Value.Source.Live, s.Value.Source.Reason))
            .ToList();
    }

    private async Task UpdateScreensAsync()
    {
        var settings = _services!.GetRequiredService<ManagerSettings>();
        var wanted = settings.ScreenWindows.Where(w => w.Enabled).ToDictionary(w => w.Id);
        if (settings.EditingScreenWindow is { } editing && !wanted.ContainsKey(editing))
            settings.EditingScreenWindow = null;

        foreach (var id in _screens.Keys.Where(id => !wanted.ContainsKey(id)).ToList())
            await CloseScreenAsync(id);

        foreach (var window in wanted.Values)
        {
            try
            {
                await UpdateScreenAsync(settings, window);
            }
            catch (Exception ex)
            {
                _services!.GetRequiredService<ILoggerFactory>().CreateLogger<App>()
                    .LogError(ex, "Falha ao abrir a janela {Name} no monitor", window.Name);
            }
        }
        _tray?.Refresh();
    }

    private async Task UpdateScreenAsync(ManagerSettings settings, ScreenWindow window)
    {
        // Monitor próprio e tela de outro PC: a grade sai do tamanho da janela. Mudou o tamanho (ou o alvo), abre de novo.
        var size = window.Placement is { } placed ? new PixelSize(placed.Width, placed.Height) : GridGeometry.WigiDash.Screen;
        var shape = window.Kind switch
        {
            ScreenWindowKind.Mirror => (window.Kind, 0, 0, window.Target ?? string.Empty, 0, 0),
            ScreenWindowKind.Monitor => (window.Kind, size.Width, size.Height, (string?)null, window.Columns, window.Rows),
            _ => (window.Kind, size.Width, size.Height, window.Target, 0, 0),
        };
        if (_screens.TryGetValue(window.Id, out var open) && open.Shape != shape)
        {
            if (open.Shape.Item1 == shape.Item1 && open.Shape.Item4 == shape.Item4 && window.Kind != ScreenWindowKind.Mirror
                && await ReplaceSourceAsync(open, window, size) is { } replaced)
            {
                // Só o tamanho ou a grade mudou (Ctrl + roda do mouse, Mover e ajustar): a janela fica e o painel por dentro
                // é trocado, em vez de fechar e abrir (que piscava).
                open = replaced with { Shape = shape };
                _screens[window.Id] = open;
            }
            else
            {
                await CloseScreenAsync(window.Id);
                open = null;
            }
        }

        var editing = settings.EditingScreenWindow == window.Id;
        if (open is null)
        {
            var agent = _services!.GetRequiredService<AgentClient>();
            var loggers = _services!.GetRequiredService<ILoggerFactory>();
            IScreenSource source;
            switch (window.Kind)
            {
                case ScreenWindowKind.Remote:
                    // Sem link (ou link que não dá para usar): a janela fica fechada até ele aparecer em Conexões.
                    if (RemoteScreenSource.Create(window.Target, size, loggers) is not { } remote)
                        return;
                    remote.Changed += () => Dispatcher.BeginInvoke(new Action(() => _tray?.Refresh()));
                    source = remote;
                    break;
                case ScreenWindowKind.Monitor:
                    var local = await LocalDevice.StartAsync(_services!.GetRequiredService<DashboardHost>(), window.MonitorKey,
                        window.Name, size, window.Columns, window.Rows, loggers);
                    agent.RegisterLocal(local.Key, window.Name, local.Profile.Name, local.Host);
                    source = local;
                    break;
                default:
                    source = new AgentScreenSource(agent, window.Target ?? string.Empty);
                    break;
            }
            // Editar widgets: o perfil que a janela mostra (no espelho, o da WigiDash; numa tela de outro PC, os widgets são de lá).
            string? editKey = window.Kind switch
            {
                ScreenWindowKind.Mirror => window.Target ?? string.Empty,
                ScreenWindowKind.Monitor => window.MonitorKey,
                _ => null,
            };
            Action? editWidgets = editKey is null ? null : () =>
            {
                agent.SelectEditing(editKey);
                ShowMainWindow("/widgets");
            };
            var monitor = new MonitorWindow(source, settings, window.Id, window.Name, route => ShowMainWindow(route), editWidgets);
            open = new OpenScreen(monitor, source, shape, window.Name);
            _screens[window.Id] = open;
            var id = window.Id;
            monitor.Closed += (_, _) =>
            {
                if (_screens.TryGetValue(id, out var current) && current.Window == monitor)
                    _screens.Remove(id);
            };
            // Nunca foi posta: abre no modo de edição, para a pessoa levar a janela até o monitor que quer.
            if (window.Placement is null && settings.EditingScreenWindow is null)
            {
                settings.EditingScreenWindow = window.Id; // avisa de novo, e a próxima rodada aplica
                return;
            }
        }
        // Renomeado em Conexões: o monitor próprio muda de nome no seletor do editor e no perfil, sem abrir de novo.
        if (open.Name != window.Name)
        {
            if (open.Source is LocalDevice renamed)
            {
                ProfileLibrary.FollowDeviceRename(renamed.Key, open.Name, window.Name);
                var profileName = OpenWigi.Host.Profiles.ProfileStore.Match(ManagerPaths.Profiles.Load(), renamed.Key)?.Name ?? window.Name;
                _services!.GetRequiredService<AgentClient>().RegisterLocal(renamed.Key, window.Name, profileName, renamed.Host);
            }
            open = open with { Name = window.Name };
            _screens[window.Id] = open;
        }
        open.Window.Apply(window, editing);
    }

    // Um dispositivo ficou com outro perfil (Conexões ou página Perfis): o painel dele abre de novo com o perfil novo.
    // A WigiDash principal é o painel do manager: só abrindo o manager de novo.
    private async void OnProfileReassigned(string deviceId)
    {
        try
        {
            if (deviceId == OpenWigi.Host.Profiles.ProfileStore.PrimaryDeviceId)
            {
                RestartApp("/conexoes");
                return;
            }
            var screen = _screens.FirstOrDefault(s => s.Value.Source is LocalDevice local && local.Key == deviceId);
            if (screen.Value is not null)
            {
                await CloseScreenAsync(screen.Key);
                UpdateMonitorWindow();
                return;
            }
            if (Guid.TryParse(deviceId, out var id))
            {
                var network = _services!.GetRequiredService<NetworkDevices>();
                if (network.Pairings.Any(p => p.Id == id))
                    await network.ReloadAsync(id);
                else
                    await _services!.GetRequiredService<AgentClient>().ReloadExtraAsync(deviceId);
            }
        }
        catch (Exception ex)
        {
            _services?.GetRequiredService<ILoggerFactory>().CreateLogger<App>().LogError(ex, "Falha ao abrir o dispositivo {Device} com o perfil novo", deviceId);
        }
    }

    // O painel novo do mesmo dispositivo, com o tamanho e a grade de agora, na janela que já está aberta. null = não deu
    // (a janela é fechada e aberta de novo).
    private async Task<OpenScreen?> ReplaceSourceAsync(OpenScreen open, ScreenWindow window, PixelSize size)
    {
        var loggers = _services!.GetRequiredService<ILoggerFactory>();
        IScreenSource source;
        switch (window.Kind)
        {
            case ScreenWindowKind.Monitor:
                // O painel velho sai antes: os dois abririam o mesmo layout e as mesmas instâncias ao mesmo tempo.
                await DisposeSourceAsync(open.Source);
                var agent = _services!.GetRequiredService<AgentClient>();
                var local = await LocalDevice.StartAsync(_services!.GetRequiredService<DashboardHost>(), window.MonitorKey,
                    window.Name, size, window.Columns, window.Rows, loggers);
                agent.RegisterLocal(local.Key, window.Name, local.Profile.Name, local.Host);
                source = local;
                break;
            case ScreenWindowKind.Remote:
                if (RemoteScreenSource.Create(window.Target, size, loggers) is not { } remote)
                    return null;
                remote.Changed += () => Dispatcher.BeginInvoke(new Action(() => _tray?.Refresh()));
                await DisposeSourceAsync(open.Source);
                source = remote;
                break;
            default:
                return null;
        }
        open.Window.SetSource(source);
        return open with { Source = source };
    }

    private async Task DisposeSourceAsync(IScreenSource source)
    {
        switch (source)
        {
            case LocalDevice local:
                _services?.GetRequiredService<AgentClient>().UnregisterLocal(local.Key);
                await local.DisposeAsync();
                break;
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync();
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    private async Task CloseScreenAsync(Guid id)
    {
        if (!_screens.Remove(id, out var open))
            return;
        open.Window.CloseFromApp();
        await DisposeSourceAsync(open.Source);
    }

    private async Task CloseScreensAsync()
    {
        foreach (var id in _screens.Keys.ToList())
            await CloseScreenAsync(id);
    }

    // PC bloqueado, ou esta sessão saiu do console (troca de usuário): os aparelhos na rede mostram a tela de bloqueio e
    // param de aceitar toque, como a WigiDash.
    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        var network = _services?.GetService(typeof(NetworkDevices)) as NetworkDevices;
        switch (e.Reason)
        {
            case Microsoft.Win32.SessionSwitchReason.SessionLock:
            case Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect:
                network?.SetLocked(true);
                break;
            case Microsoft.Win32.SessionSwitchReason.SessionUnlock:
            case Microsoft.Win32.SessionSwitchReason.ConsoleConnect:
            case Microsoft.Win32.SessionSwitchReason.RemoteConnect:
                network?.SetLocked(false);
                break;
        }
    }

    // Monitor ligado, desligado ou com outra resolução: a janela volta para o monitor dela, ou some sem ele.
    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() =>
        {
            foreach (var open in _screens.Values.ToList())
                open.Window.Reposition();
        }));

    private void WaitForShowSignal()
    {
        while (_showSignal!.WaitOne())
            Dispatcher.BeginInvoke(new Action(ShowMainWindow));
    }

    private bool _restart;

    /// <summary>
    /// Fecha e abre de novo na Loja, para os plugins instalados/atualizados/removidos valerem. A nova cópia
    /// só sobe depois que esta solta o mutex de instância única (ver ExitApp).
    /// </summary>
    private void RestartApp() => RestartApp("/loja");

    private string _restartRoute = "/loja";

    private void RestartApp(string route)
    {
        _restart = true;
        _restartRoute = route;
        ExitApp();
    }

    private async void ExitApp()
    {
        _tray?.Dispose();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        _preview?.Close();
        await CloseScreensAsync();
        if (_services is not null)
            await _services.GetRequiredService<NetworkDevices>().DisposeAsync();
        _window?.CloseForExit();
        if (_services is not null)
        {
            await _services.GetRequiredService<AgentClient>().DisposeAsync();
            await _services.GetRequiredService<DashboardHost>().DisposeAsync();
            await _services.DisposeAsync();
        }
        _single?.ReleaseMutex();
        if (_restart && Environment.ProcessPath is { } exe)
        {
            var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var arg in RestartArguments(_restartRoute))
                start.ArgumentList.Add(arg);
            System.Diagnostics.Process.Start(start);
        }
        Shutdown();
    }
}

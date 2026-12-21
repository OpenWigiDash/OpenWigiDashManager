using Microsoft.Extensions.Options;
using OpenWigi.Device.Protocol;
using OpenWigi.Ipc;
using OpenWigi.Service.Device;
using OpenWigi.Service.Sessions;

namespace OpenWigi.Service.Agents;

/// <summary>
/// Os dispositivos do serviço: o principal (a WigiDash do USB, ou a virtual com OpenWigi:Device=Virtual, com o <see cref="SessionBroker"/> de
/// sempre) e os a mais: cada WigiDash a mais no USB e as virtuais a mais pedidas no manager. Cada dispositivo tem o
/// seu broker, com a mesma regra de posse, a sua tela do serviço e a sua prévia. O agente fala com o principal sem
/// envelope e com os outros por <see cref="ForDevice"/>; a <see cref="DeviceList"/> diz quais existem.
/// </summary>
public sealed class DeviceFleet : BackgroundService
{
    public const string PrimaryKey = "";

    private readonly SessionBroker _primary;
    private readonly IDisplay _primaryDisplay;
    private readonly ISessionMonitor _sessions;
    private readonly IOptions<ServiceOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly ExtraVirtualStore _virtualStore;
    private readonly Func<int> _usbCount;
    private readonly Func<IDisplay> _createUsb;
    private readonly Func<Guid, IDisplay> _createVirtual;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wakeUp = new(0, int.MaxValue);
    private readonly Dictionary<Guid, AgentSession> _agents = [];
    private volatile Extra[] _extras = [];
    private IReadOnlyList<DeviceEntry> _published = [];
    private CancellationToken _stopping;

    private sealed record Extra(string Key, IDisplay Display, SessionBroker Broker, Dictionary<Guid, AgentSession> Proxies);

    public DeviceFleet(SessionBroker primary, IDisplay primaryDisplay, ISessionMonitor sessions, IOptions<ServiceOptions> options,
        TimeProvider time, ILoggerFactory loggers, ExtraVirtualStore virtualStore, Func<int> usbCount, Func<IDisplay> createUsb,
        Func<Guid, IDisplay> createVirtual)
    {
        _primary = primary;
        _primaryDisplay = primaryDisplay;
        _sessions = sessions;
        _options = options;
        _time = time;
        _loggers = loggers;
        _logger = loggers.CreateLogger<DeviceFleet>();
        _virtualStore = virtualStore;
        _usbCount = usbCount;
        _createUsb = createUsb;
        _createVirtual = createVirtual;
        _primaryDisplay.StatusChanged += _ => _wakeUp.Release();
    }

    /// <summary>Id da virtual a mais número <paramref name="number"/> (1, 2...): fixo, para o perfil achar a mesma depois.</summary>
    public static Guid VirtualId(int number)
    {
        var bytes = VirtualDisplay.DeviceId.ToByteArray();
        bytes[15] = (byte)number;
        return new Guid(bytes);
    }

    /// <summary>Os dispositivos, o principal primeiro.</summary>
    public IReadOnlyList<DeviceEntry> Devices
    {
        get
        {
            var screen = (Width: 1016, Height: 592); // toda WigiDash, de verdade ou virtual
            var primary = _primaryDisplay.Status;
            var list = new List<DeviceEntry>
            {
                new(PrimaryKey, primary.Kind, primary.Connected ? primary.DeviceId : Guid.Empty, primary.Connected, screen.Width, screen.Height),
            };
            foreach (var extra in _extras)
            {
                var status = extra.Display.Status;
                list.Add(new DeviceEntry(extra.Key, status.Kind, status.Connected ? status.DeviceId : Guid.Empty, status.Connected,
                    screen.Width, screen.Height));
            }
            return list;
        }
    }

    public async Task RegisterAsync(AgentSession agent, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _agents[agent.Id] = agent;
            // A lista vem antes: o agente precisa das chaves para entender os envelopes que chegam em seguida.
            await TrySendAsync(agent, new DeviceList(Devices), cancellationToken);
            await _primary.RegisterAsync(agent, cancellationToken);
            foreach (var extra in _extras)
                await RegisterProxyAsync(extra, agent, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UnregisterAsync(AgentSession agent, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _agents.Remove(agent.Id);
            await _primary.UnregisterAsync(agent, cancellationToken);
            foreach (var extra in _extras)
            {
                AgentSession? proxy;
                lock (extra.Proxies)
                    extra.Proxies.Remove(agent.Id, out proxy);
                if (proxy is not null)
                    await extra.Broker.UnregisterAsync(proxy, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Encaminha a mensagem do agente ao broker do dispositivo dela.</summary>
    public void Handle(AgentSession agent, IpcMessage message)
    {
        switch (message)
        {
            case ForDevice { Device: PrimaryKey } envelope:
                _primary.Handle(agent, envelope.Message);
                return;
            case ForDevice envelope:
                if (_extras.FirstOrDefault(e => e.Key == envelope.Device) is { } target && ProxyOf(target, agent) is { } proxy)
                    target.Broker.Handle(proxy, envelope.Message);
                return;
            case SetExtraVirtualDevices request:
                // A mesma regra da troca de aparelho: o dono da tela principal ou, sem dono, qualquer um.
                if (_primary.Owner is null || _primary.Owner == agent.Id)
                {
                    _virtualStore.Save(request.Count);
                    _wakeUp.Release();
                }
                return;
        }

        _primary.Handle(agent, message);
        // Quem é o agente e os ajustes da máquina valem para todos os dispositivos.
        if (message is Hello or UserProfile or ServiceScreenSettings)
            foreach (var extra in _extras)
                if (ProxyOf(extra, agent) is { } proxy)
                    extra.Broker.Handle(proxy, message);
    }

    /// <summary>Cria e desliga os dispositivos a mais conforme o USB e o pedido de virtuais, e avisa os agentes.</summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var extras = _extras.ToList();

            // Uma WigiDash no USB é do principal (mesmo com o virtual ativo, ele segue com ela); as outras, uma cada.
            // Host de USB não sai quando o aparelho some: fica como desconectado e pega o próximo que aparecer.
            var usbWanted = Math.Max(0, _usbCount() - 1);
            var usb = extras.Count(e => e.Key.StartsWith("usb-", StringComparison.Ordinal));
            for (var n = usb + 1; n <= usbWanted; n++)
                extras.Add(await StartExtraAsync($"usb-{n}", _createUsb(), cancellationToken));

            var virtualWanted = _virtualStore.Load();
            for (var n = 1; n <= SetExtraVirtualDevices.Max; n++)
            {
                var key = $"virtual-{n}";
                var existing = extras.FirstOrDefault(e => e.Key == key);
                if (n <= virtualWanted && existing is null)
                    extras.Add(await StartExtraAsync(key, _createVirtual(VirtualId(n)), cancellationToken));
                else if (n > virtualWanted && existing is not null)
                {
                    extras.Remove(existing);
                    await StopExtraAsync(existing);
                }
            }
            _extras = [.. extras];

            var devices = Devices;
            if (!devices.SequenceEqual(_published))
            {
                _published = devices;
                foreach (var agent in _agents.Values)
                    await TrySendAsync(agent, new DeviceList(devices), cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(stoppingToken);
                await _wakeUp.WaitAsync(_options.Value.ReconnectInterval, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao atualizar os dispositivos a mais");
            }
        }

        await ShutdownAsync();
    }

    /// <summary>Desliga todos os dispositivos a mais (no fim do serviço).</summary>
    public async Task ShutdownAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var extra in _extras)
                await StopExtraAsync(extra);
            _extras = [];
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Extra> StartExtraAsync(string key, IDisplay display, CancellationToken cancellationToken)
    {
        var broker = new SessionBroker(display, _sessions, _options, _time, _loggers.CreateLogger<SessionBroker>());
        var extra = new Extra(key, display, broker, []);
        display.StatusChanged += _ => _wakeUp.Release();
        if (display is DeviceHostDisplay usb)
            await usb.Host.StartAsync(_stopping);
        await broker.StartAsync(_stopping);
        foreach (var agent in _agents.Values)
            await RegisterProxyAsync(extra, agent, cancellationToken);
        _logger.LogInformation("Dispositivo a mais: {Key} ({Kind})", key, display.Status.Kind);
        return extra;
    }

    private async Task StopExtraAsync(Extra extra)
    {
        try
        {
            await extra.Broker.StopAsync(CancellationToken.None);
            extra.Broker.Dispose();
            if (extra.Display is DeviceHostDisplay usb)
            {
                await usb.Host.StopAsync(CancellationToken.None);
                usb.Host.Dispose();
            }
            (extra.Display as IDisposable)?.Dispose();
            _logger.LogInformation("Dispositivo a mais desligado: {Key}", extra.Key);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao desligar o dispositivo {Key}", extra.Key);
        }
    }

    private async Task RegisterProxyAsync(Extra extra, AgentSession agent, CancellationToken cancellationToken)
    {
        // O mesmo agente visto pelo broker do dispositivo: mesma sessão e mesma hora de conexão (a posse sai igual), e o
        // que ele recebe vai num envelope com a chave do dispositivo.
        var proxy = new AgentSession(agent.SessionId, new DeviceChannel(extra.Key, agent.Channel), agent.ConnectedAt)
        {
            UserName = agent.UserName,
            DisplayName = agent.DisplayName,
            Picture = agent.Picture,
        };
        lock (extra.Proxies)
            extra.Proxies[agent.Id] = proxy;
        await extra.Broker.RegisterAsync(proxy, cancellationToken);
    }

    private static AgentSession? ProxyOf(Extra extra, AgentSession agent)
    {
        lock (extra.Proxies)
            return extra.Proxies.GetValueOrDefault(agent.Id);
    }

    private async Task TrySendAsync(AgentSession agent, IpcMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await agent.Channel.SendAsync(message, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _logger.LogDebug("Não deu para avisar {Agent}: {Message}", agent, ex.Message);
        }
    }

    private sealed class DeviceChannel(string key, IAgentChannel inner) : IAgentChannel
    {
        public Task SendAsync(IpcMessage message, CancellationToken cancellationToken = default) =>
            inner.SendAsync(new ForDevice(key, message), cancellationToken);
    }
}

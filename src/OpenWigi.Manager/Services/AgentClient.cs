using System.Collections.Generic;
using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenWigi.Device.Protocol;
using OpenWigi.Host;
using OpenWigi.Host.Display;
using DeviceProfile = OpenWigi.Host.Profiles.DeviceProfile;
using ProfileStore = OpenWigi.Host.Profiles.ProfileStore;
using IpcDeviceKind = OpenWigi.Ipc.DeviceKind;
using ProfileKind = OpenWigi.Host.Profiles.DeviceKind;
using OpenWigi.Ipc;

namespace OpenWigi.Manager.Services;

public enum AgentStatus
{
    /// <summary>Serviço OpenWigiDash fora do ar ou não instalado.</summary>
    NoService,
    /// <summary>Conectado ao serviço, mas o aparelho não está ligado.</summary>
    NoDevice,
    /// <summary>Aparelho ligado, a tela está com outra sessão (ou bloqueada).</summary>
    Waiting,
    /// <summary>Este usuário está desenhando no aparelho.</summary>
    Owner,
}

/// <summary>
/// O agente do usuário dentro do manager: mantém a conexão com o serviço, liga e desliga o painel
/// de widgets conforme a posse da tela e guarda a prévia mais recente para a UI.
/// </summary>
public sealed class AgentClient : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private IpcConnection? _connection;
    private Task? _loop;

    private readonly ManagerSettings _settings;

    private readonly ILoggerFactory _loggerFactory;

    public AgentClient(ILoggerFactory loggerFactory, ManagerSettings settings)
    {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<AgentClient>();
        _settings = settings;
    }

    /// <summary>O painel do dispositivo principal. Ligado depois de criado, porque ele usa o <see cref="Sink"/> deste cliente.</summary>
    public DashboardHost Primary { get; private set; } = null!;

    /// <summary>O painel que o editor mostra: o do dispositivo escolhido em <see cref="SelectEditing"/>, ou o principal.</summary>
    public DashboardHost Dashboard => _extras.TryGetValue(EditingKey, out var extra) ? extra.Host
        : LocalOf(EditingKey) is { } local ? local.Host
        : Primary;

    // Dispositivos que existem só no manager (a janela no monitor como tela própria), pela chave.
    private readonly Dictionary<string, LocalView> _locals = [];

    private sealed record LocalView(string Name, string ProfileName, DashboardHost Host);

    private LocalView? LocalOf(string key)
    {
        lock (_locals)
            return _locals.GetValueOrDefault(key);
    }

    /// <summary>Põe um dispositivo do próprio manager na lista e no seletor do editor.</summary>
    public void RegisterLocal(string key, string name, string profileName, DashboardHost host)
    {
        lock (_locals)
            _locals[key] = new LocalView(name, profileName, host);
        RestoreEditing(key);
        Changed?.Invoke();
    }

    public void UnregisterLocal(string key)
    {
        lock (_locals)
            _locals.Remove(key);
        LoseEditing(key);
        Changed?.Invoke();
    }

    // O dispositivo que o editor mostrava sumiu por um instante (o celular girou e o Viewer reconectou com outro
    // tamanho, o cabo USB saiu): o editor volta ao principal, mas lembra dele e o escolhe de novo quando ele voltar.
    private string? _lostEditingKey;

    private void LoseEditing(string key)
    {
        if (EditingKey != key || key.Length == 0)
            return;
        EditingKey = string.Empty;
        _lostEditingKey = key;
    }

    private void RestoreEditing(string key)
    {
        if (_lostEditingKey != key || EditingKey.Length != 0)
            return;
        EditingKey = key;
        _lostEditingKey = null;
    }

    public void Attach(DashboardHost dashboard) => Primary = dashboard;

    /// <summary>Chave do dispositivo que o editor mostra (<see cref="DeviceEntry.Key"/>; vazia = o principal).</summary>
    public string EditingKey { get; private set; } = string.Empty;

    /// <summary>Escolhe o dispositivo do editor. Chave que não tem painel volta ao principal.</summary>
    public void SelectEditing(string key)
    {
        EditingKey = _extras.ContainsKey(key) || LocalOf(key) is not null ? key : string.Empty;
        _lostEditingKey = null;
        Changed?.Invoke();
    }

    // Os painéis dos dispositivos a mais, pela chave, e o que o serviço disse de cada um (mesmo antes do painel existir).
    private readonly Dictionary<string, ExtraDashboard> _extras = [];
    private readonly Dictionary<string, (DeviceStatus Status, bool IsOwner)> _extraState = [];
    private readonly SemaphoreSlim _extrasGate = new(1, 1);

    private sealed record ExtraDashboard(DeviceEntry Entry, DeviceProfile Profile, DashboardHost Host);

    /// <summary>Um dispositivo como a UI mostra: o que o serviço diz e o perfil que o manager deu a ele.</summary>
    public sealed record DeviceView(DeviceEntry Entry, string Name, string? ProfileName, bool IsOwner, bool HasDashboard,
        bool Local = false);

    /// <summary>Os dispositivos, o principal primeiro, para a página Dispositivos e o seletor do editor.</summary>
    public IReadOnlyList<DeviceView> DeviceViews
    {
        get
        {
            var views = new List<DeviceView>();
            // O nome do perfil vem da biblioteca, para acompanhar quando ele é renomeado na página Perfis.
            var profiles = ManagerPaths.Profiles.Load();
            var usb = 0;
            var virtuals = 0;
            foreach (var entry in Devices)
            {
                var name = entry.Key == string.Empty
                    ? entry.Kind == IpcDeviceKind.Virtual ? "Emulador de WigiDash (principal)" : "WigiDash (principal)"
                    : entry.Kind == IpcDeviceKind.Virtual ? $"Emulador {++virtuals}" : $"WigiDash {++usb + 1}";
                if (entry.Key == string.Empty)
                    views.Add(new DeviceView(entry, name,
                        ProfileStore.Match(profiles, ProfileStore.PrimaryDeviceId)?.Name ?? ProfileStore.Default.Name, Status == AgentStatus.Owner, true));
                else
                {
                    _extras.TryGetValue(entry.Key, out var extra);
                    _extraState.TryGetValue(entry.Key, out var state);
                    var profileName = extra is null ? null : profiles.FirstOrDefault(p => p.Id == extra.Profile.Id)?.Name ?? extra.Profile.Name;
                    views.Add(new DeviceView(entry, name, profileName, state.IsOwner, extra is not null));
                }
            }
            lock (_locals)
                foreach (var (key, local) in _locals)
                {
                    var screen = local.Host.Grid.Screen;
                    views.Add(new DeviceView(new DeviceEntry(key, IpcDeviceKind.Virtual, Guid.Empty, true, screen.Width, screen.Height),
                        local.Name, ProfileStore.Match(profiles, LocalProfileId(key))?.Name ?? local.ProfileName, true, true, Local: true));
                }
            return views;
        }
    }

    /// <summary>Pede ao serviço <paramref name="count"/> WigiDash virtuais a mais, para testar vários dispositivos.</summary>
    public Task SetExtraVirtualDevicesAsync(int count) => SendAsync(new SetExtraVirtualDevices(count));
    public AgentStatus Status { get; private set; } = AgentStatus.NoService;
    public string Reason { get; private set; } = "Procurando o serviço OpenWigiDash";
    public DeviceStatus Device { get; private set; } = DeviceStatus.Disconnected;

    /// <summary>Os dispositivos do serviço, o principal primeiro (a página Dispositivos usa).</summary>
    public IReadOnlyList<DeviceEntry> Devices { get; private set; } = [];
    public int SessionId { get; private set; } = -1;

    /// <summary>Brilho do aparelho em %: o que o serviço leu ao dar a posse, depois o último que a UI mandou.</summary>
    public int? Brightness { get; private set; }

    /// <summary>Muda o brilho agora e guarda a escolha, para reaplicar quando a tela voltar para este usuário.</summary>
    public async Task SetBrightnessAsync(int percent)
    {
        Brightness = percent;
        _settings.Brightness = percent;
        await SendAsync(new SetBrightness(percent));
    }

    /// <summary>Última cópia do que está no aparelho (RGB565, 1016x592), ou null.</summary>
    public byte[]? Preview { get; private set; }

    public event Action? Changed;
    public event Action? PreviewChanged;

    /// <summary>Chegou imagem nova de um dispositivo do serviço (a chave dele; vazia = o principal).</summary>
    public event Action<string>? DevicePreviewChanged;

    // A última imagem de cada dispositivo a mais, para os espelhos em janela.
    private readonly Dictionary<string, byte[]> _extraPreview = [];

    /// <summary>A última imagem do dispositivo (chave vazia = o principal), ou null.</summary>
    public byte[]? PreviewOf(string key)
    {
        if (key.Length == 0)
            return Preview;
        lock (_extraPreview)
            return _extraPreview.GetValueOrDefault(key);
    }

    /// <summary>A tela do dispositivo está com este usuário.</summary>
    public bool IsOwnerOf(string key) =>
        key.Length == 0 ? Status == AgentStatus.Owner : _extraState.TryGetValue(key, out var state) && state.IsOwner;

    /// <summary>Por que a tela do dispositivo não está com este usuário (vazio quando está).</summary>
    public string ReasonOf(string key)
    {
        if (key.Length == 0)
            return Reason;
        if (IsOwnerOf(key))
            return string.Empty;
        if (!Devices.Any(d => d.Key == key))
            return "Este dispositivo não está conectado.";
        return _extraState.TryGetValue(key, out var state) && state.Status is { Connected: false }
            ? "Este dispositivo não está conectado."
            : "A tela deste dispositivo está com outra sessão ou o PC está bloqueado.";
    }

    /// <summary>Toque emulado num dispositivo do serviço (vale só com a tela dele com este usuário).</summary>
    public Task TouchAsync(string key, TouchContact contact, int x, int y) =>
        key.Length == 0 ? TouchAsync(contact, x, y)
        : IsOwnerOf(key) ? SendAsync(new ForDevice(key, new EmulatedTouch(contact, x, y)))
        : Task.CompletedTask;

    /// <summary>Destino dos pixels do painel: o serviço, pelo canal atual.</summary>
    public IDisplaySink Sink => new ConnectionSink(this);

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    public async Task SendAsync(IpcMessage message)
    {
        if (_connection is { } connection)
        {
            try
            {
                await connection.SendAsync(message);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _logger.LogDebug("Envio ao serviço falhou: {Message}", ex.Message);
            }
        }
    }

    /// <summary>
    /// Troca o aparelho ativo da máquina (USB ou virtual). O serviço aceita do dono da tela ou, sem dono, de
    /// qualquer um; se recusar, o <see cref="Device"/> não muda.
    /// </summary>
    public Task SelectDeviceAsync(DeviceKind kind) => SendAsync(new SelectDevice(kind));

    /// <summary>
    /// Mostra ou não as sessões abertas na tela do serviço (PC bloqueado). Null até o serviço contar como está.
    /// Vale para a máquina e segue a regra do aparelho: o serviço aceita do dono da tela ou, sem dono, de qualquer um.
    /// </summary>
    public bool? ShowSessionsOnServiceScreen { get; private set; }

    public Task SetShowSessionsOnServiceScreenAsync(bool show) => SendAsync(new ServiceScreenSettings(show));

    private NetworkEndpoint? _networkEndpoint;

    /// <summary>
    /// A porta da rede que o serviço atende para todos os usuários (a do link e do QR), ou por que não atende. null =
    /// sem serviço.
    /// </summary>
    public NetworkGatewayStatus? NetworkGateway { get; private set; }

    public event Action? NetworkGatewayChanged;

    /// <summary>
    /// Conta ao serviço onde este manager serve os aparelhos na rede (porta do loopback, 0 = parou) e os links dele.
    /// Vai de novo sozinho a cada reconexão com o serviço.
    /// </summary>
    public Task SetNetworkEndpointAsync(NetworkEndpoint endpoint)
    {
        _networkEndpoint = endpoint;
        return SendAsync(endpoint);
    }

    public Task TouchAsync(TouchContact contact, int x, int y) =>
        Status == AgentStatus.Owner ? SendAsync(new EmulatedTouch(contact, x, y)) : Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null)
        {
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
            }
        }
        // Os painéis a mais usam os plugins do principal: saem antes dele.
        foreach (var extra in _extras.Values.ToList())
            await DisposeExtraAsync(extra);
        _extras.Clear();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ConnectAndServeAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or EndOfStreamException or InvalidDataException)
            {
                _logger.LogDebug("Sem conexão com o serviço: {Message}", ex.Message);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            _connection = null;
            ShowSessionsOnServiceScreen = null;
            if (NetworkGateway is not null)
            {
                NetworkGateway = null;
                NetworkGatewayChanged?.Invoke();
            }
            Devices = [];
            await SyncExtrasAsync(CancellationToken.None);
            if (Primary.IsActive)
                await Primary.ActivateAsync(false, CancellationToken.None);
            Set(AgentStatus.NoService, "Serviço OpenWigiDash não encontrado. Ele está instalado e rodando?");
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ConnectAndServeAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", IpcConnection.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(TimeSpan.FromSeconds(5), cancellationToken);
        await using var connection = new IpcConnection(pipe);
        await connection.SendAsync(new Hello(IpcConnection.ProtocolVersion, Environment.UserName), cancellationToken);
        await connection.SendAsync(new SubscribePreview(true), cancellationToken);
        await connection.SendAsync(await AccountProfile.LoadAsync(_logger), cancellationToken);
        _connection = connection;
        if (_networkEndpoint is { Port: > 0 } endpoint)
            await connection.SendAsync(endpoint, cancellationToken);

        while (await connection.ReceiveAsync(cancellationToken) is { } message)
        {
            switch (message)
            {
                case Welcome welcome:
                    SessionId = welcome.SessionId;
                    Device = welcome.Device;
                    Set(welcome.Device.Connected ? AgentStatus.Waiting : AgentStatus.NoDevice,
                        welcome.Device.Connected ? "Aguardando a tela" : NoDeviceReason);
                    break;
                case Ownership ownership:
                    await Primary.ActivateAsync(ownership.IsOwner, cancellationToken);
                    Set(ownership.IsOwner ? AgentStatus.Owner : Device.Connected ? AgentStatus.Waiting : AgentStatus.NoDevice,
                        ownership.Reason);
                    break;
                case DeviceStatus status:
                    Device = status;
                    if (!status.Connected)
                        Set(AgentStatus.NoDevice, status.Reconnecting ? ReconnectingReason : NoDeviceReason);
                    else
                        Changed?.Invoke();
                    break;
                case Gesture gesture:
                    _ = Primary.HandleGestureAsync(gesture.Event, cancellationToken);
                    break;
                case BrightnessReport brightness:
                    // O aparelho pode ter voltado ao padrão dele (religado, outro usuário mexeu): vale a escolha deste usuário.
                    if (_settings.Brightness is { } chosen && chosen != brightness.Percent)
                    {
                        _logger.LogInformation("Brilho do aparelho em {Device}%; reaplicando os {Chosen}% escolhidos", brightness.Percent, chosen);
                        await connection.SendAsync(new SetBrightness(chosen), cancellationToken);
                        Brightness = chosen;
                    }
                    else
                    {
                        Brightness = brightness.Percent;
                    }
                    Changed?.Invoke();
                    break;
                case ServiceScreenSettings screen:
                    ShowSessionsOnServiceScreen = screen.ShowSessions;
                    Changed?.Invoke();
                    break;
                case NetworkGatewayStatus gateway:
                    NetworkGateway = gateway;
                    NetworkGatewayChanged?.Invoke();
                    break;
                case TurnOffMonitors:
                    if (MonitorPower.TurnOff())
                        _logger.LogInformation("Monitores desligados pelo botão da tela bloqueada");
                    else
                        _logger.LogWarning("O Windows recusou desligar os monitores (erro {Error})", Marshal.GetLastPInvokeError());
                    break;
                case DeviceList list:
                    Devices = list.Devices;
                    await SyncExtrasAsync(cancellationToken);
                    Changed?.Invoke();
                    break;
                case ForDevice envelope:
                    await HandleExtraAsync(envelope, cancellationToken);
                    break;
                case PreviewFrame frame:
                    Preview = frame.Pixels;
                    PreviewChanged?.Invoke();
                    DevicePreviewChanged?.Invoke(string.Empty);
                    break;
                case IpcError error:
                    Set(AgentStatus.NoService, $"O serviço recusou a conexão: {error.Message}");
                    return;
            }
        }
    }

    private const string ReconnectingReason = "A conexão USB com o WigiDash caiu; o serviço está tentando de novo.";

    private const string NoDeviceReason = "WigiDash desconectado. Sem o aparelho? Escolha o Emulador de WigiDash em Configurações.";

    private void Set(AgentStatus status, string reason)
    {
        Status = status;
        Reason = reason;
        Changed?.Invoke();
    }

    /// <summary>
    /// Cria os painéis dos dispositivos a mais que apareceram (com o perfil de cada um) e descarta os que sumiram.
    /// Dispositivo que ainda não tem id (WigiDash a mais que não conectou) fica sem painel até ter.
    /// </summary>
    private async Task SyncExtrasAsync(CancellationToken cancellationToken)
    {
        await _extrasGate.WaitAsync(cancellationToken);
        try
        {
            var wanted = Devices.Where(d => d.Key != string.Empty && d.HardwareId != Guid.Empty).ToDictionary(d => d.Key);
            foreach (var (key, extra) in _extras.ToList())
            {
                if (wanted.TryGetValue(key, out var entry) && entry.HardwareId == extra.Entry.HardwareId)
                {
                    _extras[key] = extra with { Entry = entry };
                    continue;
                }
                _extras.Remove(key);
                lock (_extraPreview)
                    _extraPreview.Remove(key);
                await DisposeExtraAsync(extra);
            }
            foreach (var key in _extraState.Keys.Where(k => !Devices.Any(d => d.Key == k)).ToList())
                _extraState.Remove(key);
            if (!_extras.ContainsKey(EditingKey) && LocalOf(EditingKey) is null)
                LoseEditing(EditingKey);

            foreach (var entry in wanted.Values.Where(e => !_extras.ContainsKey(e.Key)))
            {
                try
                {
                    var extra = await CreateExtraAsync(entry, cancellationToken);
                    _extras[entry.Key] = extra;
                    RestoreEditing(entry.Key);
                    // A imagem dele, para espelhar numa janela (o serviço só manda com a tela com este usuário).
                    if (_connection is { } connection)
                        await connection.SendAsync(new ForDevice(entry.Key, new SubscribePreview(true)), cancellationToken);
                    if (_extraState.TryGetValue(entry.Key, out var state) && state.IsOwner)
                        await extra.Host.ActivateAsync(true, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Não deu para abrir o painel do dispositivo {Key}", entry.Key);
                }
            }
        }
        finally
        {
            _extrasGate.Release();
        }
    }

    private async Task<ExtraDashboard> CreateExtraAsync(DeviceEntry entry, CancellationToken cancellationToken)
    {
        var store = ManagerPaths.Profiles;
        var deviceId = entry.HardwareId.ToString("D");
        // Dispositivo novo ganha um perfil vazio, preso ao id, para voltar o mesmo depois. Perfil que veio de outro tipo
        // de dispositivo (trocado em Conexões) fica com a forma da WigiDash.
        var profile = store.Resolve(deviceId,
            _ => new DeviceProfile { Name = entry.Kind == IpcDeviceKind.Virtual ? "Emulador" : "WigiDash", Kind = ProfileKind.WigiDash },
            p => p.Kind == ProfileKind.WigiDash ? p : p with { Kind = ProfileKind.WigiDash, Width = 0, Height = 0, Columns = 0, Rows = 0 });

        var template = Primary.Options with { SharedPlugins = Primary.Plugins };
        var host = new DashboardHost(store.OptionsFor(profile, template), new ConnectionSink(this, entry.Key), _loggerFactory);
        await host.StartAsync(cancellationToken);
        _logger.LogInformation("Painel do dispositivo {Key} aberto com o perfil {Profile}", entry.Key, profile.Name);
        return new ExtraDashboard(entry, profile, host);
    }

    // O id de perfil dos dispositivos locais: a janela usa a própria chave, o aparelho na rede o id do pareamento.
    private static string LocalProfileId(string key) =>
        key.StartsWith("net-", StringComparison.Ordinal) && Guid.TryParseExact(key[4..], "N", out var pairing) ? pairing.ToString("D") : key;

    /// <summary>Nome do perfil da WigiDash principal (o que está na biblioteca agora).</summary>
    public static string PrimaryProfileName =>
        ProfileStore.Match(ManagerPaths.Profiles.Load(), ProfileStore.PrimaryDeviceId)?.Name ?? ProfileStore.Default.Name;

    /// <summary>
    /// O perfil da WigiDash a mais <paramref name="deviceId"/> (o id de hardware) mudou: fecha o painel dela e abre de novo
    /// com o perfil novo.
    /// </summary>
    public async Task ReloadExtraAsync(string deviceId)
    {
        ExtraDashboard? closed = null;
        await _extrasGate.WaitAsync();
        try
        {
            foreach (var (key, extra) in _extras)
            {
                if (!string.Equals(extra.Entry.HardwareId.ToString("D"), deviceId, StringComparison.OrdinalIgnoreCase))
                    continue;
                _extras.Remove(key);
                closed = extra;
                break;
            }
        }
        finally
        {
            _extrasGate.Release();
        }
        if (closed is null)
            return;
        await DisposeExtraAsync(closed);
        await SyncExtrasAsync(CancellationToken.None);
        Changed?.Invoke();
    }

    private async Task DisposeExtraAsync(ExtraDashboard extra)
    {
        try
        {
            await extra.Host.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao fechar o painel do dispositivo {Key}", extra.Entry.Key);
        }
    }

    /// <summary>Mensagem do serviço sobre um dispositivo a mais: posse, estado e toques vão ao painel dele.</summary>
    private async Task HandleExtraAsync(ForDevice envelope, CancellationToken cancellationToken)
    {
        _extraState.TryGetValue(envelope.Device, out var state);
        _extras.TryGetValue(envelope.Device, out var extra);
        switch (envelope.Message)
        {
            case Welcome welcome:
                _extraState[envelope.Device] = state with { Status = welcome.Device };
                break;
            case DeviceStatus status:
                _extraState[envelope.Device] = state with { Status = status };
                break;
            case Ownership ownership:
                _extraState[envelope.Device] = state with { IsOwner = ownership.IsOwner };
                if (extra is not null)
                    await extra.Host.ActivateAsync(ownership.IsOwner, cancellationToken);
                break;
            case Gesture gesture when extra is not null:
                _ = extra.Host.HandleGestureAsync(gesture.Event, cancellationToken);
                return;
            case PreviewFrame frame:
                lock (_extraPreview)
                    _extraPreview[envelope.Device] = frame.Pixels;
                DevicePreviewChanged?.Invoke(envelope.Device);
                return;
            default:
                return;
        }
        Changed?.Invoke();
    }

    private sealed class ConnectionSink(AgentClient client, string device = "") : IDisplaySink
    {
        public async ValueTask WriteAsync(int page, int byteOffset, ReadOnlyMemory<byte> rgb565, CancellationToken cancellationToken)
        {
            if (client._connection is { } c)
                await c.SendAsync(Wrap(new Frame(page, byteOffset, rgb565.ToArray())), cancellationToken);
        }

        public async ValueTask ShowAsync(int page, Transition transition, CancellationToken cancellationToken)
        {
            if (client._connection is { } c)
                await c.SendAsync(Wrap(new ShowPage(page, transition)), cancellationToken);
        }

        private IpcMessage Wrap(IpcMessage message) => device.Length == 0 ? message : new ForDevice(device, message);
    }
}

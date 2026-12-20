using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenWigi.Device.Gestures;
using OpenWigi.Device.Protocol;
using OpenWigi.Host;
using OpenWigi.Host.Profiles;
using OpenWigi.Host.Remote;
using OpenWigi.Sdk;

namespace OpenWigi.Manager.Services;

/// <summary>Um celular ou PC pareado: abre a página com o <see cref="Token"/> e vira um dispositivo com perfil próprio.</summary>
/// <param name="Columns">Colunas da grade escolhidas em Conexões; 0 (com <paramref name="Rows"/>) = as que cabem na tela.</param>
/// <param name="ShowWhenLocked">Com o PC bloqueado, continua mostrando o painel (sem toque) em vez da tela de bloqueio.</param>
/// <param name="ThisPc">Tela deste próprio PC, num deck do OpenWigiDash Viewer aqui (o antigo dispositivo virtual).</param>
public sealed record NetworkPairing(Guid Id, string Name, string Token, int Columns = 0, int Rows = 0, bool ShowWhenLocked = false,
    bool ThisPc = false);

/// <summary>
/// Celular e outros PCs na mesma rede como dispositivos. O manager serve uma página (HTTP, sem nada a instalar do outro
/// lado) que abre um WebSocket: o PC desenha numa grade do tamanho da tela de lá e manda as linhas que mudaram; a página
/// manda os toques de volta. Cada aparelho pareado tem um código próprio e um perfil próprio.
/// </summary>
public sealed class NetworkDevices : IAsyncDisposable
{
    public const int DefaultPort = 47800;

    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(33);

    // Fechamento de quem perdeu o link para outra aba ou aparelho: a página para de reconectar sozinha (senão as duas
    // abas se derrubam sem fim) e oferece "Usar aqui".
    private const WebSocketCloseStatus ReplacedStatus = (WebSocketCloseStatus)4000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly AgentClient _agent;
    private readonly DashboardHost _primary;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Session> _sessions = [];
    private List<NetworkPairing> _pairings;
    private TcpListener? _listener;
    private CancellationTokenSource? _stop;

    public NetworkDevices(AgentClient agent, DashboardHost primary, ILoggerFactory loggers)
    {
        _agent = agent;
        _primary = primary;
        _loggers = loggers;
        _logger = loggers.CreateLogger<NetworkDevices>();
        _path = Path.Combine(ManagerPaths.Data, "network-devices.json");
        _pairings = Load();
        _agent.NetworkGatewayChanged += () => Changed?.Invoke();
    }

    /// <summary>
    /// A porta que vai no link e no QR: a que o serviço atende na rede para todos os usuários do PC. Este manager serve
    /// só no loopback (<see cref="LocalPort"/>) e o serviço repassa a ele as conexões dos links dele.
    /// </summary>
    public int Port => _agent.NetworkGateway is { Port: > 0 } gateway ? gateway.Port : DefaultPort;

    /// <summary>Onde este manager serve, em 127.0.0.1 (0 = parado).</summary>
    public int LocalPort { get; private set; }

    public bool Running => _listener is not null;

    private string? _listenError;

    /// <summary>Por que os aparelhos da rede não alcançam este PC agora (sem serviço, porta da rede em uso), ou null.</summary>
    public string? Error => _listenError ?? (Running ? _agent.NetworkGateway switch
    {
        null => "Sem o serviço OpenWigiDash os aparelhos da rede não alcançam este PC: é ele que atende a porta da rede. " +
            "Ele está instalado e rodando?",
        { Listening: false } gateway => gateway.Error ?? "O serviço OpenWigiDash não está atendendo a porta da rede.",
        _ => null,
    } : null);

    /// <summary>Conta ao serviço a porta local e os links (SHA-256 do código), para ele repassar as conexões.</summary>
    private void Announce()
    {
        List<string> hashes;
        lock (_gate)
        {
            hashes = [.. _pairings.Select(p => HashOf(p.Token))];
            // O código de pareamento também é um "link" para o serviço: o pedido do Viewer com ele chega a este manager.
            if (_code is { } code && code.Expires > DateTimeOffset.UtcNow)
                hashes.Add(HashOf(code.Code));
        }
        _ = _agent.SetNetworkEndpointAsync(new OpenWigi.Ipc.NetworkEndpoint(LocalPort, hashes));
    }

    private static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Quanto tempo vale o código de pareamento (o serviço também limita as tentativas erradas).</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

    private (string Code, Guid Id, DateTimeOffset Expires)? _code;

    /// <summary>
    /// Um código novo de 6 dígitos para esse aparelho: quem digita no OpenWigiDash Viewer recebe o link dele. Vale
    /// <see cref="CodeLifetime"/> e uma vez só; um código novo derruba o anterior.
    /// </summary>
    public string NewCode(Guid id)
    {
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        lock (_gate)
            _code = (code, id, DateTimeOffset.UtcNow + CodeLifetime);
        Announce();
        Changed?.Invoke();
        return code;
    }

    /// <summary>O código que vale agora para esse aparelho, e até quando; null = nenhum (usado, vencido ou trocado).</summary>
    public (string Code, DateTimeOffset Expires)? CodeOf(Guid id)
    {
        lock (_gate)
            return _code is { } code && code.Id == id && code.Expires > DateTimeOffset.UtcNow ? (code.Code, code.Expires) : null;
    }

    public void ClearCode()
    {
        lock (_gate)
        {
            if (_code is null)
                return;
            _code = null;
        }
        Announce();
        Changed?.Invoke();
    }

    /// <summary>Usa o código: o aparelho dele, se o código vale (e aí ele deixa de valer).</summary>
    internal NetworkPairing? TakeCode(string? given)
    {
        NetworkPairing? pairing = null;
        lock (_gate)
        {
            if (_code is not { } code)
                return null;
            var expired = code.Expires <= DateTimeOffset.UtcNow;
            if (!expired && given is { Length: 6 }
                && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(code.Code), Encoding.UTF8.GetBytes(given)))
                pairing = _pairings.FirstOrDefault(p => p.Id == code.Id);
            if (!expired && pairing is null)
                return null;
            _code = null;
        }
        Announce();
        Changed?.Invoke();
        return pairing;
    }

    public event Action? Changed;

    public IReadOnlyList<NetworkPairing> Pairings
    {
        get
        {
            lock (_gate)
                return [.. _pairings];
        }
    }

    /// <summary>Por onde o aparelho conectado está: "Navegador" ou "Viewer"; null = desconectado.</summary>
    public string? ClientOf(Guid id)
    {
        lock (_gate)
            return _sessions.TryGetValue(id, out var session) ? session.Client : null;
    }

    // A página do navegador manda o User-Agent dele no WebSocket; o OpenWigiDash Viewer (ClientWebSocket do .NET) não manda.
    internal static string ClientFrom(HttpRequestHead head) =>
        head.Headers.TryGetValue("user-agent", out var agent) && agent.Contains("Mozilla", StringComparison.OrdinalIgnoreCase)
            ? "Navegador" : "Viewer";

    public bool IsConnected(Guid id)
    {
        lock (_gate)
            return _sessions.ContainsKey(id);
    }

    /// <summary>Os endereços deste PC na rede local (IPv4), os de placa com gateway primeiro.</summary>
    public static IReadOnlyList<string> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Select(n => (Props: n.GetIPProperties(), Iface: n))
            .OrderByDescending(n => n.Props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(n => n.Props.UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
            .Select(a => a.Address.ToString())
            .Distinct()
            .ToList();

    /// <summary>O link que o aparelho abre (no QR), num endereço deste PC.</summary>
    public string LinkFor(NetworkPairing pairing, string address) => $"http://{address}:{Port}/?t={Uri.EscapeDataString(pairing.Token)}";

    /// <summary>O link para o Viewer deste mesmo PC (pelo serviço, em 127.0.0.1).</summary>
    public string LocalLinkFor(NetworkPairing pairing) => LinkFor(pairing, "127.0.0.1");

    /// <param name="thisPc">Para um deck do OpenWigiDash Viewer neste próprio PC (o link vai por 127.0.0.1).</param>
    public NetworkPairing Pair(string name, bool thisPc = false)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');
        var fallback = thisPc ? "Tela deste PC" : "Dispositivo na rede";
        var pairing = new NetworkPairing(Guid.NewGuid(), string.IsNullOrWhiteSpace(name) ? fallback : name.Trim(), token, ThisPc: thisPc);
        lock (_gate)
        {
            _pairings.Add(pairing);
            Save();
        }
        Announce();
        Changed?.Invoke();
        return pairing;
    }

    /// <summary>Esquece o aparelho: o código para de valer e a conexão dele cai. O perfil fica.</summary>
    public async Task ForgetAsync(Guid id)
    {
        Session? session;
        lock (_gate)
        {
            _pairings.RemoveAll(p => p.Id == id);
            Save();
            _sessions.Remove(id, out session);
        }
        Announce();
        if (session is not null)
            await session.CloseAsync();
        Changed?.Invoke();
    }

    /// <summary>
    /// Renomeia o aparelho: o pareamento, o perfil dele (seletor do editor) e, se estiver conectado, a lista de
    /// dispositivos na hora. O título da aba no navegador muda na próxima vez que a página abrir.
    /// </summary>
    public void Rename(Guid id, string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return;
        Session? session;
        string oldName;
        lock (_gate)
        {
            var index = _pairings.FindIndex(p => p.Id == id);
            if (index < 0)
                return;
            oldName = _pairings[index].Name;
            _pairings[index] = _pairings[index] with { Name = name };
            Save();
            _sessions.TryGetValue(id, out session);
        }
        ProfileLibrary.FollowDeviceRename(id.ToString("D"), oldName, name);
        if (session?.Host is { } host)
            _agent.RegisterLocal(session.LocalKey, name, session.ProfileName, host);
        Changed?.Invoke();
    }

    /// <summary>Muda a grade do aparelho (0 x 0 = automática). A conexão dele cai e volta sozinha já com a grade nova.</summary>
    /// <summary>
    /// O PC está bloqueado (ou a sessão deste usuário saiu do console): os aparelhos mostram a tela de bloqueio, ou o
    /// painel sem toque se pediram (<see cref="NetworkPairing.ShowWhenLocked"/>). O App avisa pela troca de sessão do Windows.
    /// </summary>
    public bool Locked { get; private set; }

    public void SetLocked(bool locked)
    {
        if (Locked == locked)
            return;
        Locked = locked;
        _logger.LogInformation("Dispositivos na rede: PC {State}", locked ? "bloqueado" : "desbloqueado");
        Changed?.Invoke();
    }

    /// <summary>Com o PC bloqueado, mostra o painel sem toque (true) ou a tela de bloqueio (false). Vale na hora.</summary>
    public void SetShowWhenLocked(Guid id, bool show)
    {
        Session? session;
        lock (_gate)
        {
            var index = _pairings.FindIndex(p => p.Id == id);
            if (index < 0)
                return;
            _pairings[index] = _pairings[index] with { ShowWhenLocked = show };
            Save();
            _sessions.TryGetValue(id, out session);
        }
        session?.SetShowWhenLocked(show);
        Changed?.Invoke();
    }

    public async Task SetGridAsync(Guid id, int columns, int rows)
    {
        Session? session;
        lock (_gate)
        {
            var index = _pairings.FindIndex(p => p.Id == id);
            if (index < 0)
                return;
            _pairings[index] = _pairings[index] with { Columns = columns, Rows = rows };
            Save();
            _sessions.Remove(id, out session);
        }
        if (session is not null)
            await session.CloseAsync();
        Changed?.Invoke();
    }

    /// <summary>O perfil do aparelho mudou: a conexão dele cai e volta sozinha já com o perfil novo.</summary>
    public async Task ReloadAsync(Guid id)
    {
        Session? session;
        lock (_gate)
            _sessions.Remove(id, out session);
        if (session is not null)
            await session.CloseAsync();
        Changed?.Invoke();
    }

    /// <summary>
    /// Abre o servidor dos aparelhos na rede deste usuário em 127.0.0.1, numa porta livre, e avisa o serviço, que atende
    /// a porta da rede (<see cref="Port"/>) e repassa as conexões. Dois usuários do Windows com o manager aberto não
    /// brigam pela porta.
    /// </summary>
    public Task StartAsync()
    {
        if (_listener is not null)
            return Task.CompletedTask;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _listener = listener;
            LocalPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listenError = null;
            _stop = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoopAsync(listener, _stop.Token));
            _logger.LogInformation("Dispositivos na rede: servindo em 127.0.0.1:{Port} (o serviço atende a rede)", LocalPort);
            Announce();
        }
        catch (SocketException ex)
        {
            _listenError = $"Não deu para abrir o servidor dos aparelhos na rede: {ex.Message}";
            _logger.LogWarning("Dispositivos na rede: {Error}", _listenError);
        }
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _stop?.Cancel();
        _listener?.Stop();
        var wasRunning = _listener is not null;
        _listener = null;
        LocalPort = 0;
        if (wasRunning)
            Announce();
        List<Session> sessions;
        lock (_gate)
        {
            sessions = [.. _sessions.Values];
            _sessions.Clear();
        }
        foreach (var session in sessions)
            await session.CloseAsync();
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                break;
            }
            _ = Task.Run(() => ServeAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var _ = client;
        client.NoDelay = true;
        var stream = client.GetStream();
        HttpRequestHead? head;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            head = await HttpRequestHead.ReadAsync(stream, timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            return;
        }
        if (head is null || head.Method != "GET")
            return;

        try
        {
            if (head.Path == "/ws" && head.IsWebSocket)
                await ServeWebSocketAsync(stream, head, cancellationToken);
            else if (head.Path == "/check")
            {
                // O manager de outro PC confere o link antes de adicionar a tela: o código vale? Responde o nome deste PC.
                if (PairingOf(head.QueryValue("t")) is null)
                    await RespondAsync(stream, "403 Forbidden", "text/plain; charset=utf-8", "Código inválido"u8.ToArray(), cancellationToken);
                else
                    await RespondAsync(stream, "200 OK", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(Environment.MachineName), cancellationToken);
            }
            else if (head.Path == "/pair")
            {
                // O OpenWigiDash Viewer trocou o código digitado pelo link: responde o código do link e os nomes.
                if (TakeCode(head.QueryValue("t")) is { } coded)
                    await RespondAsync(stream, "200 OK", "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(
                        new PairAnswer(coded.Token, coded.Name, Environment.MachineName, Port)), cancellationToken);
                else
                    await RespondAsync(stream, "404 Not Found", "text/plain; charset=utf-8",
                        "Código errado ou vencido. Gere outro no OpenWigiDash."u8.ToArray(), cancellationToken);
            }
            else if (Icon(head.Path) is { } icon)
                await RespondAsync(stream, "200 OK", icon.Type, icon.Bytes, cancellationToken);
            else if (head.Path is "/" or "/index.html")
            {
                // O título da aba é o nome que o aparelho ganhou no pareamento (em Conexões).
                var title = PairingOf(head.QueryValue("t")) is { } paired
                    ? $"{System.Net.WebUtility.HtmlEncode(paired.Name)} · OpenWigiDash"
                    : "OpenWigiDash";
                await RespondAsync(stream, "200 OK", "text/html; charset=utf-8",
                    Encoding.UTF8.GetBytes(Page.Replace("<title>OpenWigiDash</title>", $"<title>{title}</title>", StringComparison.Ordinal)),
                    cancellationToken);
            }
            else
                await RespondAsync(stream, "404 Not Found", "text/plain; charset=utf-8", "Não encontrado"u8.ToArray(), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            _logger.LogDebug("Dispositivo na rede: conexão caiu ({Message})", ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Dispositivo na rede: falha na conexão");
        }
    }

    // O ícone do OpenWigiDash para a aba do navegador e o atalho na tela inicial (embutidos no manager).
    private static (string Type, byte[] Bytes)? Icon(string path)
    {
        var (resource, type) = path switch
        {
            "/favicon.ico" => ("openwigidash.ico", "image/x-icon"),
            "/icon.svg" => ("openwigidash.svg", "image/svg+xml"),
            "/icon-256.png" => ("openwigidash-256.png", "image/png"),
            _ => ((string?)null, (string?)null),
        };
        if (resource is null || type is null)
            return null;
        using var stream = typeof(NetworkDevices).Assembly.GetManifestResourceStream($"OpenWigi.Manager.Web.{resource}");
        if (stream is null)
            return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return (type, copy.ToArray());
    }

    /// <summary>Resposta de <c>/pair</c>: o Viewer monta o link com o endereço que usou e a porta.</summary>
    internal sealed record PairAnswer(
        [property: System.Text.Json.Serialization.JsonPropertyName("token")] string Token,
        [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
        [property: System.Text.Json.Serialization.JsonPropertyName("pc")] string Pc,
        [property: System.Text.Json.Serialization.JsonPropertyName("port")] int Port);

    /// <summary>O aparelho pareado com esse código, ou null.</summary>
    public NetworkPairing? PairingOf(string? token)
    {
        var given = Encoding.UTF8.GetBytes(token ?? string.Empty);
        lock (_gate)
            return _pairings.FirstOrDefault(p => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p.Token), given));
    }

    private static async Task RespondAsync(Stream stream, string status, string type, byte[] body, CancellationToken cancellationToken)
    {
        var header = $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }

    private async Task ServeWebSocketAsync(Stream stream, HttpRequestHead head, CancellationToken cancellationToken)
    {
        if (PairingOf(head.QueryValue("t")) is not { } pairing)
        {
            await RespondAsync(stream, "403 Forbidden", "text/plain; charset=utf-8", "Código inválido"u8.ToArray(), cancellationToken);
            return;
        }

        var width = Math.Clamp(int.TryParse(head.QueryValue("w"), out var w) ? w : 1016, 64, 4096);
        var height = Math.Clamp(int.TryParse(head.QueryValue("h"), out var h) ? h : 592, 64, 4096);
        var accept = HttpRequestHead.AcceptKey(head.Headers["sec-websocket-key"]);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"),
            cancellationToken);
        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = TimeSpan.FromSeconds(20),
        });

        Session session;
        try
        {
            session = await Session.OpenAsync(this, pairing, new PixelSize(width, height), socket, ClientFrom(head), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // O painel do aparelho não abriu: a página fica sabendo o porquê (e espera mais a cada tentativa), em vez de
            // ver a conexão abrir e cair sem explicação.
            _logger.LogError(ex, "Dispositivo na rede: o painel de {Name} não abriu", pairing.Name);
            StartupLog.Write($"Dispositivo na rede: o painel de {pairing.Name} não abriu: {ex}");
            var reason = $"O painel não abriu: {ex.Message}";
            if (Encoding.UTF8.GetByteCount(reason) > 120)
                reason = reason[..Math.Min(reason.Length, 40)] + "…";
            await socket.CloseOutputAsync(WebSocketCloseStatus.InternalServerError, reason, cancellationToken);
            return;
        }
        Session? replaced;
        lock (_gate)
        {
            _sessions.Remove(pairing.Id, out replaced);
            _sessions[pairing.Id] = session;
        }
        // O mesmo aparelho abriu de novo (outra aba, ou voltou do bloqueio): a conexão velha sai.
        if (replaced is not null)
            await replaced.CloseAsync(ReplacedStatus, "Aberto em outra aba ou aparelho");
        Changed?.Invoke();
        try
        {
            await session.RunAsync(cancellationToken);
        }
        finally
        {
            lock (_gate)
                if (_sessions.TryGetValue(pairing.Id, out var current) && ReferenceEquals(current, session))
                    _sessions.Remove(pairing.Id);
            await session.CloseAsync();
            Changed?.Invoke();
        }
    }

    private List<NetworkPairing> Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<List<NetworkPairing>>(File.ReadAllText(_path), Json) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Não deu para ler os aparelhos pareados: {Message}", ex.Message);
        }
        return [];
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_pairings, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Não deu para gravar os aparelhos pareados: {Message}", ex.Message);
        }
    }

    /// <summary>Uma conexão de um aparelho: o painel do perfil dele, a imagem que vai e os toques que voltam.</summary>
    private sealed class Session
    {
        private readonly NetworkDevices _owner;
        private readonly NetworkPairing _pairing;
        private readonly WebSocket _socket;
        private readonly PageBuffer _buffer;
        private readonly GestureRecognizer _gestures = new();
        private readonly Lock _touchGate = new();
        private readonly CancellationTokenSource _closing = new();
        // Um envio por vez no WebSocket: os quadros do laço e o fechamento (que leva o motivo à página).
        private readonly SemaphoreSlim _sendGate = new(1, 1);
        private (TouchContact Contact, int X, int Y)? _injected;
        private DashboardHost? _host;
        private int _closed;

        private Session(NetworkDevices owner, NetworkPairing pairing, WebSocket socket, PageBuffer buffer)
        {
            _owner = owner;
            _pairing = pairing;
            _socket = socket;
            _buffer = buffer;
        }

        private string Key => $"net-{_pairing.Id:N}";

        public string LocalKey => Key;

        public DashboardHost? Host => _host;

        public string ProfileName { get; private set; } = string.Empty;

        private volatile bool _showWhenLocked;
        private string? _lockShown;

        public void SetShowWhenLocked(bool show) => _showWhenLocked = show;

        /// <summary>"Navegador" ou "Viewer" (ver <see cref="ClientFrom"/>).</summary>
        public string Client { get; private init; } = "Navegador";

        public static async Task<Session> OpenAsync(NetworkDevices owner, NetworkPairing pairing, PixelSize size, WebSocket socket,
            string client, CancellationToken cancellationToken)
        {
            var store = ManagerPaths.Profiles;
            var deviceId = pairing.Id.ToString("D");
            // Tela deste PC (deck do Viewer aqui): o antigo dispositivo virtual, um monitor.
            var kind = pairing.ThisPc ? DeviceKind.Monitor : DeviceKind.Phone;
            // Primeira vez: perfil vazio com o nome do aparelho. Depois acompanha a tela de lá (girou, outra janela) e a
            // grade escolhida em Conexões: a automática (0 x 0) sai do tamanho novo, a escolhida fica, com as células
            // esticadas. O nome do perfil é dele.
            var profile = store.Resolve(deviceId,
                _ => new DeviceProfile { Name = pairing.Name, Kind = kind },
                p => p with { Kind = kind, Width = size.Width, Height = size.Height, Columns = pairing.Columns, Rows = pairing.Rows });

            var session = new Session(owner, pairing, socket, new PageBuffer(profile.Screen))
            {
                _showWhenLocked = pairing.ShowWhenLocked,
                Client = client,
            };
            var options = store.OptionsFor(profile, owner._primary.Options with { SharedPlugins = owner._primary.Plugins });
            session._host = new DashboardHost(options, session._buffer, owner._loggers);
            await session._host.StartAsync(cancellationToken);
            await session._host.ActivateAsync(true, cancellationToken);
            session.ProfileName = profile.Name;
            owner._agent.RegisterLocal(session.Key, pairing.Name, profile.Name, session._host);
            owner._logger.LogInformation("{Name} conectou pela rede ({Size})", pairing.Name, profile.Screen);
            return session;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
            var receive = ReceiveLoopAsync(linked.Token);
            using var timer = new PeriodicTimer(Tick);
            try
            {
                while (_socket.State == WebSocketState.Open && await timer.WaitForNextTickAsync(linked.Token))
                {
                    var locked = _owner.Locked;
                    PollTouch(locked);
                    if (locked && !_showWhenLocked)
                    {
                        // Tela de bloqueio no lugar do painel: vai de novo só quando o minuto muda.
                        var now = DateTime.Now;
                        if (_lockShown != now.ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture))
                        {
                            _lockShown = now.ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture);
                            var size = _buffer.Size;
                            await SendAsync((0, size.Height, LockScreenRenderer.Render(size, now)), linked.Token);
                        }
                    }
                    else
                    {
                        if (_lockShown is not null)
                        {
                            // Desbloqueou: o painel inteiro vai de novo por cima da tela de bloqueio.
                            _lockShown = null;
                            _buffer.MarkAllDirty();
                        }
                        if (_buffer.TakeDirty() is { } band)
                            await SendAsync(band, linked.Token);
                    }
                    if (receive.IsCompleted)
                        break;
                }
            }
            catch (OperationCanceledException)
            {
            }
            await _closing.CancelAsync();
            try
            {
                await receive;
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
            {
            }
        }

        // Cabeçalho de 8 bytes (linha do topo, linhas, largura e altura da tela, u16 little-endian) e as linhas em RGB565.
        private async Task SendAsync((int Top, int Rows, byte[] Pixels) band, CancellationToken cancellationToken)
        {
            var message = new byte[8 + band.Pixels.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(0), (ushort)band.Top);
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(2), (ushort)band.Rows);
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(4), (ushort)_buffer.Size.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(6), (ushort)_buffer.Size.Height);
            band.Pixels.CopyTo(message, 8);
            await _sendGate.WaitAsync(cancellationToken);
            try
            {
                await _socket.SendAsync(message, WebSocketMessageType.Binary, true, cancellationToken);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        // Toques em texto: "d x y" enquanto o dedo está na tela, "u x y" ao soltar, em pixels da tela de lá.
        private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
        {
            var buffer = new byte[256];
            while (_socket.State == WebSocketState.Open)
            {
                var result = await _socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                    return;
                if (result.MessageType != WebSocketMessageType.Text || !result.EndOfMessage)
                    continue;
                var parts = Encoding.ASCII.GetString(buffer, 0, result.Count).Split(' ');
                if (parts.Length != 3 || !int.TryParse(parts[1], out var x) || !int.TryParse(parts[2], out var y))
                    continue;
                var contact = parts[0] == "u" ? TouchContact.Up : TouchContact.Down;
                lock (_touchGate)
                    _injected = (contact, Math.Clamp(x, 0, _buffer.Size.Width - 1), Math.Clamp(y, 0, _buffer.Size.Height - 1));
            }
        }

        // Como a WigiDash virtual: o Down vale até chegar o Up, e o Up vale uma leitura só.
        private void PollTouch(bool locked)
        {
            TouchSample sample;
            lock (_touchGate)
            {
                // PC bloqueado: toque nenhum chega aos widgets (nem com o painel à mostra).
                if (locked)
                {
                    _injected = null;
                    return;
                }
                sample = _injected is { } injected
                    ? new TouchSample(injected.Contact, injected.X, injected.Y, 0, false)
                    : new TouchSample(TouchContact.None, 0, 0, 0, false);
                if (_injected is { Contact: TouchContact.Up })
                    _injected = null;
            }
            if (_host is { } host)
                foreach (var gesture in _gestures.Process(sample))
                    _ = host.HandleGestureAsync(gesture, CancellationToken.None);
        }

        public async Task CloseAsync(WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure, string? reason = null)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 1)
                return;
            // O fechamento vai ANTES de cancelar os laços: cancelar um envio ou recebimento pendente aborta o WebSocket,
            // e aí a página só via a conexão cair (1006), sem o motivo. Sem o 4000 ("aberto em outra aba") as duas abas
            // reconectavam e se derrubavam sem fim.
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                try
                {
                    await _sendGate.WaitAsync(timeout.Token);
                    try
                    {
                        if (_socket.State == WebSocketState.Open)
                            await _socket.CloseOutputAsync(status, reason, timeout.Token);
                    }
                    finally
                    {
                        _sendGate.Release();
                    }
                }
                catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
                {
                }
            }
            // A página responde o fechamento; o laço de recebimento vê e termina sozinho. Espera um pouco por isso.
            for (var i = 0; i < 40 && _socket.State == WebSocketState.CloseSent; i++)
                await Task.Delay(50);
            await _closing.CancelAsync();
            _owner._agent.UnregisterLocal(Key);
            if (_host is not null)
                await _host.DisposeAsync();
            _owner._logger.LogInformation("{Name} saiu da rede", _pairing.Name);
        }
    }

    // A página que o aparelho abre. Sem nada de fora: canvas, WebSocket e toques.
    private const string Page = """
<!doctype html>
<html lang="pt-BR">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover">
<meta name="mobile-web-app-capable" content="yes">
<meta name="apple-mobile-web-app-capable" content="yes">
<meta name="theme-color" content="#000000">
<title>OpenWigiDash</title>
<link rel="icon" href="/icon.svg" type="image/svg+xml">
<link rel="alternate icon" href="/favicon.ico" sizes="16x16 32x32 48x48">
<link rel="apple-touch-icon" href="/icon-256.png">
<style>
html,body{margin:0;height:100%;background:#000;overflow:hidden;touch-action:none;-webkit-user-select:none;user-select:none}
canvas{position:fixed;inset:0;width:100%;height:100%;object-fit:contain;transition:filter .4s,opacity .4s}
body.off canvas{filter:grayscale(1) brightness(.35) blur(1px);pointer-events:none}
#s{position:fixed;left:50%;top:50%;transform:translate(-50%,-50%) scale(1);color:#c9cbd3;font:15px system-ui,sans-serif;background:#16171dee;padding:22px 26px 18px;border-radius:14px;text-align:center;max-width:min(80%,360px);box-shadow:0 10px 40px #000a;transition:opacity .3s,transform .3s}
body:not(.off) #s{opacity:0;transform:translate(-50%,-50%) scale(.92);pointer-events:none}
#s .ring{width:42px;height:42px;margin:0 auto 14px;border-radius:50%;border:4px solid #ffffff1a;border-top-color:#5b8def;animation:spin 1s linear infinite}
#s.bad .ring{border-top-color:#e0a03c}
#s.stop .ring{animation:none;border-color:#e0573c}
#s b{display:block;font-size:16px;color:#fff;margin-bottom:4px}
#s small{display:block;color:#8d909c;font-size:13px;min-height:1.2em}
#s .bar{height:3px;background:#ffffff14;border-radius:2px;margin:14px 0 12px;overflow:hidden}
#s .bar i{display:block;height:100%;width:0;background:#5b8def;border-radius:2px}
#s button{font:14px system-ui,sans-serif;background:#5b8def;color:#fff;border:0;border-radius:8px;padding:8px 16px}
#s button:disabled{opacity:.5}
@keyframes spin{to{transform:rotate(360deg)}}
#ok{position:fixed;left:50%;top:14px;transform:translate(-50%,-60px);font:13px system-ui,sans-serif;background:#1f7a4a;color:#fff;border-radius:16px;padding:6px 14px;transition:transform .35s;pointer-events:none}
#ok.show{transform:translate(-50%,0)}
#f{position:fixed;right:10px;bottom:10px;opacity:.6;font:13px system-ui,sans-serif;background:#121318;color:#c9cbd3;border:1px solid #444;border-radius:6px;padding:6px 10px;transition:opacity .3s}
body.off #f{opacity:.15;pointer-events:none}
</style>
</head>
<body class="off">
<canvas id="c"></canvas>
<div id="s"><div class="ring"></div><b id="st">Conectando ao PC…</b><small id="sd"></small><div class="bar"><i id="sb"></i></div><button id="sr">Tentar agora</button></div>
<div id="ok">Conectado</div>
<button id="f">Tela cheia</button>
<script>
const t = new URLSearchParams(location.search).get('t');
const $ = id => document.getElementById(id);
const c = $('c'), g = c.getContext('2d'), s = $('s'), f = $('f'), st = $('st'), sd = $('sd'), sb = $('sb'), sr = $('sr'), ok = $('ok');
let ws = null, down = false, retry = null, tick = null, tries = 0, opened = false, everOpened = false, adjusting = false;

// Desconectado: a tela fica apagada (sem toque), o cartão mostra a tentativa e a contagem até a próxima.
function offline(title, detail, kind) {
  document.body.classList.add('off');
  s.className = kind || '';
  st.textContent = title;
  sd.textContent = detail || '';
}

function online() {
  document.body.classList.remove('off');
  if (everOpened && !adjusting) { ok.classList.add('show'); setTimeout(() => ok.classList.remove('show'), 1600); }
  everOpened = true; adjusting = false; tries = 0;
}

// Espera 1, 2, 4, 8 e depois 10 s entre as tentativas, com a barra andando até a próxima.
function schedule(problem) {
  clearTimeout(retry); clearInterval(tick);
  tries++;
  const wait = Math.min(10, 2 ** Math.min(tries - 1, 3)) * 1000, start = Date.now();
  const hint = !navigator.onLine ? 'Este aparelho está sem rede.'
    : tries >= 4 ? 'O PC está ligado, com o OpenWigiDash aberto e na mesma rede? Se ele esqueceu este aparelho, pareie de novo.'
    : 'O PC pode estar reiniciando ou fora da rede.';
  if (problem) offline('O PC recusou a conexão', `Tentativa ${tries} · ${problem}`, 'bad');
  else offline('Sem conexão com o PC', `Tentativa ${tries} · ${hint}`, tries >= 4 ? 'bad' : '');
  sr.disabled = false;
  sb.style.transition = 'none'; sb.style.width = '0';
  tick = setInterval(() => { sb.style.transition = 'width .25s linear'; sb.style.width = Math.min(100, (Date.now() - start) / wait * 100) + '%'; }, 250);
  retry = setTimeout(connect, wait);
}

// Outra aba ou aparelho abriu este link: esta para, sem reconectar sozinha, até a pessoa pedir.
let isTaken = false;
function taken() {
  clearTimeout(retry); clearInterval(tick); retry = null; tries = 0; isTaken = true;
  offline('Aberto em outra aba ou aparelho', 'Este link só mostra o painel num lugar por vez.', 'stop');
  sr.textContent = 'Usar aqui'; sr.disabled = false; sb.style.width = '0';
}

sr.onclick = () => { clearTimeout(retry); clearInterval(tick); isTaken = false; sr.textContent = 'Tentar agora'; connect(); };
addEventListener('online', () => { if (!opened && !isTaken) sr.onclick(); });
document.addEventListener('visibilitychange', () => { if (!document.hidden && !opened && !isTaken) sr.onclick(); });

function size() {
  const r = Math.min(window.devicePixelRatio || 1, 1.5);
  return [Math.round(innerWidth * r), Math.round(innerHeight * r)];
}

function connect() {
  retry = null; clearInterval(tick);
  if (!t) { offline('Link incompleto', 'Abra o link de pareamento do OpenWigiDash (o do QR, com o código).', 'stop'); sr.style.display = 'none'; return; }
  if (adjusting) offline('Ajustando a tela…', 'O PC está refazendo a grade para o tamanho novo.');
  else offline(tries ? 'Reconectando…' : 'Conectando ao PC…', `${location.host}${tries ? ' · tentativa ' + (tries + 1) : ''}`, tries >= 4 ? 'bad' : '');
  sr.disabled = true; sb.style.transition = 'none'; sb.style.width = '0';
  const [w, h] = size();
  ws = new WebSocket(`ws://${location.host}/ws?t=${encodeURIComponent(t)}&w=${w}&h=${h}`);
  ws.binaryType = 'arraybuffer';
  // Só conta como conectado quando chega a primeira imagem: a conexão pode abrir e o PC recusar logo em seguida.
  ws.onopen = () => { opened = true; };
  let first = true;
  ws.onmessage = e => {
    if (first) { first = false; online(); }
    const v = new DataView(e.data);
    const top = v.getUint16(0, true), rows = v.getUint16(2, true), W = v.getUint16(4, true), H = v.getUint16(6, true);
    if (c.width !== W || c.height !== H) { c.width = W; c.height = H; }
    const d = g.createImageData(W, rows), p = d.data, src = new Uint16Array(e.data, 8, W * rows);
    for (let i = 0, j = 0; i < src.length; i++, j += 4) {
      const x = src[i];
      p[j] = ((x >> 8) & 0xF8) | (x >> 13);
      p[j + 1] = ((x >> 3) & 0xFC) | ((x >> 9) & 3);
      p[j + 2] = ((x << 3) & 0xF8) | ((x >> 2) & 7);
      p[j + 3] = 255;
    }
    g.putImageData(d, 0, top);
  };
  ws.onclose = e => {
    const wasOpen = opened;
    opened = false;
    if (down) down = false;
    if (adjusting && wasOpen && !first) { connect(); return; }
    adjusting = false;
    if (e.code === 4000) { taken(); return; }
    if (!retry) schedule(e.code === 1011 && e.reason ? e.reason : null);
  };
}

function point(e) {
  const r = c.getBoundingClientRect();
  const sc = Math.min(r.width / c.width, r.height / c.height);
  const ox = (r.width - c.width * sc) / 2, oy = (r.height - c.height * sc) / 2;
  const x = Math.max(0, Math.min(c.width - 1, Math.round((e.clientX - r.left - ox) / sc)));
  const y = Math.max(0, Math.min(c.height - 1, Math.round((e.clientY - r.top - oy) / sc)));
  return [x, y];
}

function send(kind, e) {
  if (ws && ws.readyState === 1 && c.width > 0) { const [x, y] = point(e); ws.send(kind + ' ' + x + ' ' + y); }
}

c.addEventListener('pointerdown', e => { down = true; c.setPointerCapture(e.pointerId); send('d', e); });
c.addEventListener('pointermove', e => { if (down) send('d', e); });
c.addEventListener('pointerup', e => { if (down) { down = false; send('u', e); } });
c.addEventListener('pointercancel', e => { if (down) { down = false; send('u', e); } });
c.addEventListener('contextmenu', e => e.preventDefault());
f.onclick = () => {
  const el = document.documentElement;
  if (el.requestFullscreen) el.requestFullscreen().catch(() => {});
  f.style.display = 'none';
};
let resizing = null;
addEventListener('resize', () => {
  clearTimeout(resizing);
  // Girou ou mudou a janela: reconecta com o tamanho novo, e o PC refaz a grade.
  resizing = setTimeout(() => { if (ws && ws.readyState === 1) { adjusting = true; ws.close(); } }, 800);
});
connect();
</script>
</body>
</html>
""";
}

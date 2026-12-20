using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using OpenWigi.Ipc;

namespace OpenWigi.Service.Agents;

/// <summary>
/// A porta dos aparelhos na rede (navegador e manager de outro PC), uma só para a máquina. Cada manager serve os
/// aparelhos dele em <c>127.0.0.1</c>, numa porta qualquer, e conta ao serviço qual é e os links que pareou
/// (<see cref="NetworkEndpoint"/>). O serviço lê o começo de cada pedido, acha o dono do código <c>t</c> e passa a
/// conexão inteira para ele, byte a byte. Assim dois usuários do Windows com o manager aberto não brigam pela porta.
/// </summary>
public sealed class NetworkGateway(IOptions<ServiceOptions> options, ILogger<NetworkGateway> logger) : BackgroundService
{
    /// <summary>Tamanho máximo do cabeçalho do pedido.</summary>
    public const int MaxHeadBytes = 8 * 1024;

    private static readonly TimeSpan HeadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, AgentSession> _agents = [];
    private readonly Dictionary<Guid, Route> _routes = [];
    private NetworkGatewayStatus _status = new(false, options.Value.NetworkPort, null);

    private sealed record Route(int Port, HashSet<string> Hashes, int SessionId, DateTimeOffset Since);

    public NetworkGatewayStatus Status
    {
        get
        {
            lock (_gate)
                return _status;
        }
    }

    /// <summary>Um agente conectou: recebe como está a porta agora e cada mudança dela.</summary>
    public Task AttachAsync(AgentSession agent, CancellationToken cancellationToken)
    {
        NetworkGatewayStatus status;
        lock (_gate)
        {
            _agents[agent.Id] = agent;
            status = _status;
        }
        return agent.Channel.SendAsync(status, cancellationToken);
    }

    public void Detach(AgentSession agent)
    {
        lock (_gate)
        {
            _agents.Remove(agent.Id);
            _routes.Remove(agent.Id);
        }
    }

    /// <summary>O manager do agente serve na porta <see cref="NetworkEndpoint.Port"/> do loopback (0 = parou).</summary>
    public void Register(AgentSession agent, NetworkEndpoint endpoint)
    {
        lock (_gate)
        {
            if (endpoint.Port is <= 0 or > 65535)
                _routes.Remove(agent.Id);
            else
                _routes[agent.Id] = new Route(endpoint.Port,
                    endpoint.TokenHashes.Select(h => h.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal),
                    agent.SessionId, DateTimeOffset.UtcNow);
        }
        logger.LogInformation("Aparelhos na rede: {Agent} {State}", agent,
            endpoint.Port > 0 ? $"serve na porta local {endpoint.Port} ({endpoint.TokenHashes.Count} link(s))" : "parou");
    }

    /// <summary>O SHA-256 do código, em hexadecimal minúsculo (o mesmo que o manager manda).</summary>
    public static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// A porta local do manager que atende o pedido com este código. Sem código (ícones, página sem link) vale
    /// qualquer manager, de preferência o da sessão do console. null = ninguém.
    /// </summary>
    internal int? PortFor(string? token, int? consoleSession = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(token))
                return _routes.Values
                    .OrderByDescending(r => r.SessionId == consoleSession)
                    .ThenByDescending(r => r.Since)
                    .Select(r => (int?)r.Port)
                    .FirstOrDefault();
            var hash = HashOf(token);
            return _routes.Values
                .Where(r => r.Hashes.Contains(hash))
                .OrderByDescending(r => r.Since)
                .Select(r => (int?)r.Port)
                .FirstOrDefault();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var port = options.Value.NetworkPort;
        if (port < 0)
        {
            SetStatus(new NetworkGatewayStatus(false, 0, "Desligado na configuração do serviço."));
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var listener = new TcpListener(IPAddress.Any, port);
            try
            {
                listener.Start();
            }
            catch (SocketException ex)
            {
                listener.Dispose();
                logger.LogWarning("Aparelhos na rede: não deu para abrir a porta {Port}: {Message}", port, ex.Message);
                SetStatus(new NetworkGatewayStatus(false, port, $"O serviço não conseguiu abrir a porta {port}: {ex.Message}"));
                try
                {
                    await Task.Delay(RetryDelay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }

            var actual = ((IPEndPoint)listener.LocalEndpoint).Port;
            logger.LogInformation("Aparelhos na rede: atendendo na porta {Port}", actual);
            SetStatus(new NetworkGatewayStatus(true, actual, null));
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(stoppingToken);
                    _ = Task.Run(() => ServeAsync(client, stoppingToken), CancellationToken.None);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException ex)
            {
                logger.LogWarning("Aparelhos na rede: a porta caiu ({Message}); abrindo de novo", ex.Message);
            }
            finally
            {
                listener.Stop();
                listener.Dispose();
            }
        }
    }

    private void SetStatus(NetworkGatewayStatus status)
    {
        List<AgentSession> agents;
        lock (_gate)
        {
            if (_status == status)
                return;
            _status = status;
            agents = [.. _agents.Values];
        }
        foreach (var agent in agents)
            _ = SendQuietlyAsync(agent, status);
    }

    private async Task SendQuietlyAsync(AgentSession agent, IpcMessage message)
    {
        try
        {
            await agent.Channel.SendAsync(message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            logger.LogDebug("Aviso da porta da rede a {Agent} falhou: {Message}", agent, ex.Message);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stoppingToken)
    {
        using var connection = client;
        client.NoDelay = true;
        var stream = client.GetStream();
        try
        {
            byte[]? head;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                timeout.CancelAfter(HeadTimeout);
                head = await ReadHeadAsync(stream, timeout.Token);
            }
            if (head is null)
                return;

            var token = TokenOf(head);
            if (PortFor(token, ConsoleSession()) is not { } port)
            {
                await RespondUnavailableAsync(stream, token is null, stoppingToken);
                return;
            }

            using var upstream = new TcpClient { NoDelay = true };
            try
            {
                await upstream.ConnectAsync(IPAddress.Loopback, port, stoppingToken);
            }
            catch (SocketException)
            {
                await RespondUnavailableAsync(stream, token is null, stoppingToken);
                return;
            }
            var up = upstream.GetStream();
            await up.WriteAsync(head, stoppingToken);

            using var done = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var toManager = CopyAsync(stream, up, done.Token);
            var toDevice = CopyAsync(up, stream, done.Token);
            await Task.WhenAny(toManager, toDevice);
            done.Cancel();
            await Task.WhenAll(toManager, toDevice);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            logger.LogDebug("Aparelho na rede: conexão caiu ({Message})", ex.Message);
        }
    }

    private static int? ConsoleSession()
    {
        var id = Sessions.SessionNative.WTSGetActiveConsoleSessionId();
        return id == Sessions.SessionNative.NoSession ? null : (int)id;
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        try
        {
            await from.CopyToAsync(to, 64 * 1024, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            // O outro lado vê o fim da conexão e fecha também.
            try
            {
                if (to is NetworkStream network)
                    network.Socket.Shutdown(SocketShutdown.Send);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>
    /// Lê até o fim do cabeçalho (linha em branco). O que veio junto depois dele também fica no retorno e segue para o
    /// manager. null = a conexão fechou antes ou o cabeçalho passou do tamanho.
    /// </summary>
    internal static async Task<byte[]?> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHeadBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
                return null;
            var from = Math.Max(0, length - 3);
            length += read;
            if (buffer.AsSpan(from, length - from).IndexOf("\r\n\r\n"u8) >= 0)
                return buffer[..length];
        }
        return null;
    }

    /// <summary>O código <c>t</c> da linha do pedido (<c>GET /ws?t=... HTTP/1.1</c>), ou null.</summary>
    internal static string? TokenOf(byte[] head)
    {
        var end = head.AsSpan().IndexOf("\r\n"u8);
        if (end < 0)
            return null;
        var parts = Encoding.ASCII.GetString(head, 0, end).Split(' ');
        if (parts.Length != 3)
            return null;
        var target = parts[1];
        var question = target.IndexOf('?');
        if (question < 0)
            return null;
        foreach (var pair in target[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals > 0 && pair[..equals] == "t")
                return Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' ')) is { Length: > 0 } token ? token : null;
        }
        return null;
    }

    private static async Task RespondUnavailableAsync(Stream stream, bool withoutLink, CancellationToken cancellationToken)
    {
        var text = withoutLink
            ? "Nenhum OpenWigiDash deste PC está atendendo aparelhos na rede agora. Abra o OpenWigiDash e ligue " +
              "\"Dispositivos na rede\" em Conexões."
            : "Este link não está ativo agora. O OpenWigiDash de quem pareou este aparelho pode estar fechado (ou a " +
              "sessão dele saiu), ou o aparelho foi esquecido em Conexões. A página tenta de novo sozinha.";
        var body = Encoding.UTF8.GetBytes(text);
        var header = $"HTTP/1.1 503 Service Unavailable\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
    }
}

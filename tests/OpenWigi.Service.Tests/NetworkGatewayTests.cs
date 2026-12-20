using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenWigi.Ipc;
using OpenWigi.Service.Agents;

namespace OpenWigi.Service.Tests;

public sealed class NetworkGatewayTests : IAsyncLifetime
{
    private readonly NetworkGateway _gateway = new(Options.Create(new ServiceOptions { NetworkPort = 0 }), NullLogger<NetworkGateway>.Instance);
    private readonly SessionBrokerTests.FakeChannel _channel = new();

    public async Task InitializeAsync()
    {
        await _gateway.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && !_gateway.Status.Listening; i++)
            await Task.Delay(20);
        Assert.True(_gateway.Status.Listening);
    }

    public async Task DisposeAsync()
    {
        await _gateway.StopAsync(CancellationToken.None);
        _gateway.Dispose();
    }

    [Theory]
    [InlineData("GET /ws?t=abc&w=100 HTTP/1.1\r\n\r\n", "abc")]
    [InlineData("GET /?w=1&t=a%2Bb HTTP/1.1\r\n\r\n", "a+b")]
    [InlineData("GET /icon.png HTTP/1.1\r\n\r\n", null)]
    [InlineData("GET /?t= HTTP/1.1\r\n\r\n", null)]
    [InlineData("lixo\r\n\r\n", null)]
    public void Le_o_codigo_da_linha_do_pedido(string head, string? token)
    {
        Assert.Equal(token, NetworkGateway.TokenOf(Encoding.ASCII.GetBytes(head)));
    }

    [Theory]
    [InlineData("123456", true)]
    [InlineData("000000", true)]
    [InlineData("12345", false)]
    [InlineData("12a456", false)]
    [InlineData("abcdefghijklmnopqrstuvwx", false)]
    [InlineData(null, false)]
    public void Reconhece_o_codigo_de_pareamento(string? token, bool code)
    {
        Assert.Equal(code, NetworkGateway.IsPairingCode(token));
    }

    [Fact]
    public void Codigo_errado_bloqueia_o_endereco_depois_de_5_tentativas_por_10_minutos()
    {
        var now = DateTimeOffset.UtcNow;
        var celular = IPAddress.Parse("192.168.0.50");
        for (var i = 0; i < NetworkGateway.CodeTriesPerAddress; i++)
        {
            Assert.False(_gateway.CodeBlocked(celular, now));
            _gateway.CodeFailed(celular, now);
        }
        Assert.True(_gateway.CodeBlocked(celular, now));
        Assert.False(_gateway.CodeBlocked(IPAddress.Parse("192.168.0.51"), now));
        Assert.False(_gateway.CodeBlocked(celular, now + NetworkGateway.CodeWindow));
    }

    [Fact]
    public void Codigo_errado_de_muitos_enderecos_bloqueia_todos()
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < NetworkGateway.CodeTriesTotal; i++)
            _gateway.CodeFailed(IPAddress.Parse($"10.0.{i / 200}.{i % 200 + 1}"), now);
        Assert.True(_gateway.CodeBlocked(IPAddress.Parse("192.168.0.99"), now));
    }

    [Fact]
    public async Task Codigo_errado_responde_404_e_conta_a_tentativa()
    {
        Assert.StartsWith("HTTP/1.1 404", await GetAsync("/pair?t=123456"));
        for (var i = 1; i < NetworkGateway.CodeTriesPerAddress; i++)
            await GetAsync("/pair?t=123456");
        Assert.StartsWith("HTTP/1.1 429", await GetAsync("/pair?t=123456"));
    }

    [Fact]
    public void Resposta_da_busca_tem_nome_e_porta()
    {
        Assert.Equal("OWD1|PC-DO-VICTOR|47800", Encoding.UTF8.GetString(NetworkGateway.DiscoveryAnswer("PC-DO-VICTOR", 47800)));
    }

    [Fact]
    public async Task Pedido_vai_para_o_manager_dono_do_link()
    {
        using var victor = StartManager();
        using var filha = StartManager();
        _gateway.Register(Agent(1), new NetworkEndpoint(PortOf(victor), [NetworkGateway.HashOf("codigo-victor")]));
        _gateway.Register(Agent(2), new NetworkEndpoint(PortOf(filha), [NetworkGateway.HashOf("codigo-filha")]));

        var serveVictor = ServeOnceAsync(victor, "victor");
        var serveFilha = ServeOnceAsync(filha, "filha");

        Assert.EndsWith("filha", await GetAsync("/check?t=codigo-filha"));
        Assert.EndsWith("victor", await GetAsync("/check?t=codigo-victor"));
        Assert.StartsWith("GET /check?t=codigo-victor HTTP/1.1", await serveVictor);
        Assert.StartsWith("GET /check?t=codigo-filha HTTP/1.1", await serveFilha);
    }

    [Fact]
    public async Task Link_que_ninguem_atende_responde_503()
    {
        using var victor = StartManager();
        _gateway.Register(Agent(1), new NetworkEndpoint(PortOf(victor), [NetworkGateway.HashOf("codigo-victor")]));

        Assert.StartsWith("HTTP/1.1 503", await GetAsync("/ws?t=esquecido"));
    }

    [Fact]
    public void Manager_que_saiu_deixa_de_atender()
    {
        var agent = Agent(1);
        _gateway.Register(agent, new NetworkEndpoint(5000, [NetworkGateway.HashOf("abc")]));
        Assert.Equal(5000, _gateway.PortFor("abc"));

        _gateway.Detach(agent);

        Assert.Null(_gateway.PortFor("abc"));
    }

    [Fact]
    public void Sem_codigo_prefere_o_manager_do_console()
    {
        _gateway.Register(Agent(3), new NetworkEndpoint(5003, []));
        _gateway.Register(Agent(1), new NetworkEndpoint(5001, []));

        Assert.Equal(5003, _gateway.PortFor(null, consoleSession: 3));
        Assert.Equal(5001, _gateway.PortFor(null, consoleSession: 1));
    }

    [Fact]
    public async Task Agente_recebe_a_porta_ao_conectar()
    {
        await _gateway.AttachAsync(new AgentSession(1, _channel, DateTimeOffset.UtcNow), CancellationToken.None);

        var status = Assert.IsType<NetworkGatewayStatus>(Assert.Single(_channel.Sent));
        Assert.True(status.Listening);
        Assert.Equal(_gateway.Status.Port, status.Port);
    }

    private AgentSession Agent(int session) => new(session, _channel, DateTimeOffset.UtcNow);

    private static TcpListener StartManager()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    // O manager de mentira: lê o pedido e responde o próprio nome.
    private static async Task<string> ServeOnceAsync(TcpListener listener, string name)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var head = await NetworkGateway.ReadHeadAsync(stream, CancellationToken.None);
        var body = Encoding.UTF8.GetBytes(name);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(body);
        return Encoding.ASCII.GetString(head!);
    }

    private async Task<string> GetAsync(string target)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _gateway.Status.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: pc\r\n\r\n"));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await reader.ReadToEndAsync(timeout.Token);
    }
}

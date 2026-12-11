using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using OpenWigi.Device.Protocol;
using OpenWigi.Ipc;
using OpenWigi.Service.Agents;
using OpenWigi.Service.Device;

namespace OpenWigi.Service.Tests;

public sealed class DeviceFleetTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openwigi-fleet-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private readonly SessionBrokerTests.FakeDisplay _primaryDisplay = new();
    private readonly SessionBrokerTests.FakeSessions _sessions = new() { Console = 1 };
    private readonly Dictionary<Guid, SessionBrokerTests.FakeDisplay> _virtuals = [];
    private readonly List<SessionBrokerTests.FakeDisplay> _usb = [];
    private readonly ExtraVirtualStore _store;
    private readonly DeviceFleet _fleet;
    private readonly SessionBroker _primary;
    private int _usbCount = 1;

    public DeviceFleetTests()
    {
        var options = Options.Create(new ServiceOptions());
        _store = new ExtraVirtualStore(Path.Combine(_root, "virtual-devices.txt"), NullLogger<ExtraVirtualStore>.Instance);
        _primary = new SessionBroker(_primaryDisplay, _sessions, options, _time, NullLogger<SessionBroker>.Instance);
        _fleet = new DeviceFleet(_primary, _primaryDisplay, _sessions, options, _time, NullLoggerFactory.Instance, _store,
            usbCount: () => _usbCount,
            createUsb: () =>
            {
                var display = new SessionBrokerTests.FakeDisplay();
                _usb.Add(display);
                return display;
            },
            createVirtual: id => _virtuals[id] = new SessionBrokerTests.FakeDisplay { Status = new(true, id, "virtual", DeviceKind.Virtual) });
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _fleet.ShutdownAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<(AgentSession Agent, SessionBrokerTests.FakeChannel Channel)> ConnectAsync()
    {
        var channel = new SessionBrokerTests.FakeChannel();
        var agent = new AgentSession(1, channel, _time.GetUtcNow()) { UserName = "victo" };
        await _fleet.RegisterAsync(agent);
        return (agent, channel);
    }

    private static List<IpcMessage> Sent(SessionBrokerTests.FakeChannel channel)
    {
        lock (channel.Sent)
            return [.. channel.Sent];
    }

    [Fact]
    public async Task Sem_nada_a_mais_o_agente_ve_so_o_principal_sem_envelope()
    {
        await _fleet.ReconcileAsync();
        var (_, channel) = await ConnectAsync();

        var sent = Sent(channel);
        var list = Assert.IsType<DeviceList>(sent[0]);
        Assert.Equal(DeviceFleet.PrimaryKey, Assert.Single(list.Devices).Key);
        Assert.IsType<Welcome>(sent[1]);
        Assert.DoesNotContain(sent, m => m is ForDevice);
    }

    [Fact]
    public async Task Virtual_a_mais_aparece_na_lista_e_fala_por_envelope()
    {
        var (agent, channel) = await ConnectAsync();

        _fleet.Handle(agent, new SetExtraVirtualDevices(2));
        await _fleet.ReconcileAsync();

        var list = Assert.IsType<DeviceList>(Sent(channel).Last(m => m is DeviceList));
        Assert.Equal(["", "virtual-1", "virtual-2"], list.Devices.Select(d => d.Key));
        Assert.Equal(DeviceFleet.VirtualId(1), list.Devices[1].HardwareId);
        // O mesmo agente ganha a posse da virtual também (mesma sessão, mesma hora).
        Assert.Contains(Sent(channel), m => m is ForDevice { Device: "virtual-1", Message: Ownership { IsOwner: true } });

        _fleet.Handle(agent, new ForDevice("virtual-1", new Frame(0, 0, new byte[16])));
        _fleet.Handle(agent, new Frame(1, 0, new byte[16]));

        // (A página 2 pode aparecer: a tela do serviço, desenhada antes de o agente entrar na virtual.)
        Assert.Contains(0, _virtuals[DeviceFleet.VirtualId(1)].Frames);
        Assert.DoesNotContain(0, _virtuals[DeviceFleet.VirtualId(2)].Frames);
        Assert.Equal([1], _primaryDisplay.Frames);
    }

    [Fact]
    public async Task Diminuir_as_virtuais_desliga_as_ultimas()
    {
        var (agent, channel) = await ConnectAsync();
        _fleet.Handle(agent, new SetExtraVirtualDevices(3));
        await _fleet.ReconcileAsync();

        _fleet.Handle(agent, new SetExtraVirtualDevices(1));
        await _fleet.ReconcileAsync();

        Assert.Equal(["", "virtual-1"], _fleet.Devices.Select(d => d.Key));
        Assert.Equal(["", "virtual-1"], Assert.IsType<DeviceList>(Sent(channel).Last(m => m is DeviceList)).Devices.Select(d => d.Key));
    }

    [Fact]
    public async Task Cada_WigiDash_a_mais_no_USB_ganha_um_dispositivo()
    {
        _usbCount = 3;
        await _fleet.ReconcileAsync();
        var (agent, _) = await ConnectAsync();

        Assert.Equal(["", "usb-1", "usb-2"], _fleet.Devices.Select(d => d.Key));
        _fleet.Handle(agent, new ForDevice("usb-2", new ShowPage(1, Transition.None)));
        Assert.Contains(1, _usb[1].Shown);
        Assert.DoesNotContain(1, _usb[0].Shown);

        // O aparelho sair do cabo não tira o dispositivo: ele fica desconectado e espera o próximo.
        _usbCount = 1;
        await _fleet.ReconcileAsync();
        Assert.Equal(3, _fleet.Devices.Count);
    }

    [Fact]
    public async Task Envelope_para_dispositivo_que_nao_existe_e_ignorado()
    {
        var (agent, _) = await ConnectAsync();

        _fleet.Handle(agent, new ForDevice("virtual-9", new Frame(0, 0, new byte[16])));

        Assert.Empty(_primaryDisplay.Frames);
    }

    [Fact]
    public void Caminho_do_USB_fica_com_o_mesmo_host_ate_sumir()
    {
        var claims = new UsbClaims();
        object a = new(), b = new();

        Assert.Equal("p1", claims.Claim(a, ["p1", "p2"]));
        Assert.Equal("p2", claims.Claim(b, ["p1", "p2"]));
        Assert.Equal("p1", claims.Claim(a, ["P1", "p2"]));
        Assert.Null(claims.Claim(new object(), ["p1", "p2"]));

        // p1 saiu do cabo: perde o dono, e quem pede de novo pega o que estiver livre.
        Assert.Equal("p2", claims.Claim(b, ["p2", "p3"]));
        Assert.Equal("p3", claims.Claim(a, ["p2", "p3"]));
        claims.Release(a);
        Assert.Equal(1, claims.Count);
    }
}

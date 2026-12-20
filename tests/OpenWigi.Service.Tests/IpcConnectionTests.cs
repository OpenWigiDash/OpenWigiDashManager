using System.IO.Pipelines;
using OpenWigi.Device.Gestures;
using OpenWigi.Device.Protocol;
using OpenWigi.Ipc;

namespace OpenWigi.Service.Tests;

public class IpcConnectionTests
{
    public static TheoryData<IpcMessage> Messages() =>
    [
        new Hello(IpcConnection.ProtocolVersion, "victo"),
        new ShowPage(1, Transition.WipeWest),
        new SetBrightness(42),
        new WakeDisplay(),
        new SleepDisplay(),
        new Welcome(2, new DeviceStatus(true, Guid.NewGuid(), "WigiDash-1.0")),
        new Ownership(true, "Sessão ativa no console"),
        DeviceStatus.Disconnected,
        new Gesture(new GestureEvent(GestureKind.LongPress, 10, 20, TimeSpan.FromMilliseconds(600), 1)),
        new IpcError("falhou"),
        new SubscribePreview(true),
        new EmulatedTouch(TouchContact.Down, 500, 300),
        new SelectDevice(DeviceKind.Virtual),
        new DeviceStatus(true, Guid.NewGuid(), "virtual", DeviceKind.Virtual, UsbPresent: true),
        DeviceStatus.Disconnected with { Reconnecting = true },
        new DeviceStatus(true, Guid.NewGuid(), "WigiDash-1.0", Reconnecting: true),
        new ServiceScreenSettings(false),
        new TurnOffMonitors(),
        new SetExtraVirtualDevices(2),
        new ForDevice("virtual-1", new ShowPage(0, Transition.None)),
        new ForDevice("usb-1", new Ownership(false, "Outra sessão")),
        new NetworkGatewayStatus(true, 47800, null),
        new NetworkGatewayStatus(false, 47800, "Porta em uso"),
    ];

    [Fact]
    public void Links_da_rede_sobrevivem_a_codificacao()
    {
        string[] hashes = ["ab12", "cd34"];

        var decoded = Assert.IsType<NetworkEndpoint>(IpcConnection.Decode(IpcConnection.Encode(new NetworkEndpoint(51234, hashes))));
        var stopped = Assert.IsType<NetworkEndpoint>(IpcConnection.Decode(IpcConnection.Encode(new NetworkEndpoint(0, []))));

        Assert.Equal(51234, decoded.Port);
        Assert.Equal(hashes, decoded.TokenHashes);
        Assert.Equal(0, stopped.Port);
        Assert.Empty(stopped.TokenHashes);
    }

    [Fact]
    public void Lista_de_dispositivos_sobrevive_a_codificacao()
    {
        DeviceEntry[] devices =
        [
            new("", DeviceKind.Usb, Guid.NewGuid(), true, 1016, 592),
            new("virtual-1", DeviceKind.Virtual, Guid.Empty, false, 1280, 400),
        ];

        var decoded = Assert.IsType<DeviceList>(IpcConnection.Decode(IpcConnection.Encode(new DeviceList(devices))));

        Assert.Equal(devices, decoded.Devices);
    }

    [Fact]
    public void Envelope_dentro_de_envelope_nao_vale()
    {
        Assert.Throws<ArgumentException>(() => IpcConnection.Encode(new ForDevice("a", new ForDevice("b", new WakeDisplay()))));
    }

    [Fact]
    public void Perfil_do_usuario_sobrevive_a_codificacao()
    {
        var picture = new byte[UserProfile.PictureBytes];
        Random.Shared.NextBytes(picture);

        var decoded = Assert.IsType<UserProfile>(IpcConnection.Decode(IpcConnection.Encode(new UserProfile("Victor Perez", picture))));
        var empty = Assert.IsType<UserProfile>(IpcConnection.Decode(IpcConnection.Encode(new UserProfile("victo", []))));

        Assert.Equal("Victor Perez", decoded.DisplayName);
        Assert.Equal(picture, decoded.Picture);
        Assert.Empty(empty.Picture);
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void Mensagens_sobrevivem_a_codificacao(IpcMessage message)
    {
        Assert.Equal(message, IpcConnection.Decode(IpcConnection.Encode(message)));
    }

    [Fact]
    public async Task Quadro_inteiro_passa_pelo_canal()
    {
        var pixels = new byte[WigiDashProtocol.FrameBytes];
        Random.Shared.NextBytes(pixels);

        var pipe = new Pipe();
        await using var writer = new IpcConnection(pipe.Writer.AsStream());
        await using var reader = new IpcConnection(pipe.Reader.AsStream());

        var send = writer.SendAsync(new Frame(1, 2032, pixels));
        var received = Assert.IsType<Frame>(await reader.ReceiveAsync());
        await send;

        Assert.Equal((1, 2032), (received.Page, received.ByteOffset));
        Assert.Equal(pixels, received.Pixels);
    }

    [Fact]
    public async Task Canal_fechado_devolve_null()
    {
        var pipe = new Pipe();
        await using var reader = new IpcConnection(pipe.Reader.AsStream());
        await pipe.Writer.CompleteAsync();
        Assert.Null(await reader.ReceiveAsync());
    }
}

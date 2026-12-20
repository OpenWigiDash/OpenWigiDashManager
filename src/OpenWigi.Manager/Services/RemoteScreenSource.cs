using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenWigi.Device.Protocol;
using OpenWigi.Sdk;

namespace OpenWigi.Manager.Services;

/// <summary>
/// A tela que outro PC manda pela rede (<see cref="NetworkDevices"/> de lá), para a janela no monitor deste: o mesmo
/// WebSocket da página do navegador. Os widgets rodam no outro PC; aqui só chega a imagem e daqui só sai o toque.
/// Cai e volta sozinho.
/// </summary>
public sealed class RemoteScreenSource : IScreenSource, IAsyncDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly Uri _socketUri;
    private readonly string _host;
    private readonly ILogger _logger;
    private readonly byte[] _pixels;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private ClientWebSocket? _socket;
    private bool _hasImage;

    private RemoteScreenSource(Uri socketUri, PixelSize size, ILogger logger)
    {
        _socketUri = socketUri;
        _host = socketUri.Authority;
        _logger = logger;
        Size = size;
        _pixels = new byte[size.Width * size.Height * 2];
        Reason = $"Conectando a {_host}…";
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>
    /// Começa a conectar pelo link de pareamento (<c>http://ip:porta/?t=código</c>), pedindo uma tela de
    /// <paramref name="size"/>. null = o link não serve.
    /// </summary>
    public static RemoteScreenSource? Create(string? link, PixelSize size, ILoggerFactory loggers) =>
        SocketUri(link, size) is { } uri ? new RemoteScreenSource(uri, size, loggers.CreateLogger<RemoteScreenSource>()) : null;

    /// <summary>O endereço do WebSocket a partir do link de pareamento, com o tamanho da tela; null se não é um link válido.</summary>
    public static Uri? SocketUri(string? link, PixelSize size)
    {
        if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(link.Trim(), UriKind.Absolute, out var page)
            || page.Scheme is not ("http" or "https"))
            return null;
        string? token = null;
        foreach (var pair in page.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (pair.StartsWith("t=", StringComparison.Ordinal))
                token = Uri.UnescapeDataString(pair[2..]);
        if (string.IsNullOrEmpty(token))
            return null;
        var scheme = page.Scheme == "https" ? "wss" : "ws";
        return new Uri($"{scheme}://{page.Authority}/ws?t={Uri.EscapeDataString(token)}&w={size.Width}&h={size.Height}");
    }

    public PixelSize Size { get; }
    public bool Live { get; private set; }
    public string Reason { get; private set; }
    public event Action? Changed;
    public event Action? PixelsChanged;

    public byte[]? Pixels
    {
        get
        {
            lock (_gate)
                return _hasImage ? (byte[])_pixels.Clone() : null;
        }
    }

    public async Task TouchAsync(TouchContact contact, int x, int y)
    {
        if (_socket is not { State: WebSocketState.Open } socket)
            return;
        var text = Encoding.ASCII.GetBytes($"{(contact == TouchContact.Up ? 'u' : 'd')} {x} {y}");
        await _send.WaitAsync();
        try
        {
            await socket.SendAsync(text, WebSocketMessageType.Text, true, _stop.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            _send.Release();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                await socket.ConnectAsync(_socketUri, cancellationToken);
                _socket = socket;
                SetState(true, string.Empty);
                _logger.LogInformation("Tela de {Host} conectada", _host);
                await ReceiveAsync(socket, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException)
            {
                _logger.LogDebug("Tela de {Host}: {Message}", _host, ex.Message);
            }
            _socket = null;
            SetState(false, $"Sem conexão com {_host}. Tentando de novo…");
            try
            {
                await Task.Delay(RetryDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // Cada mensagem: 8 bytes (topo, linhas, largura, altura; u16 little-endian) e as linhas em RGB565.
    private async Task ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var chunk = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(chunk, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
                return;
            message.Write(chunk, 0, result.Count);
            if (!result.EndOfMessage)
                continue;
            if (result.MessageType == WebSocketMessageType.Binary)
                Apply(message.GetBuffer().AsSpan(0, (int)message.Length));
            message.SetLength(0);
        }
    }

    private void Apply(ReadOnlySpan<byte> message)
    {
        if (message.Length < 8)
            return;
        var top = BinaryPrimitives.ReadUInt16LittleEndian(message);
        var rows = BinaryPrimitives.ReadUInt16LittleEndian(message[2..]);
        var width = BinaryPrimitives.ReadUInt16LittleEndian(message[4..]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(message[6..]);
        // Tela de outro tamanho (o perfil de lá ainda não acompanhou esta janela): espera a próxima.
        if (width != Size.Width || height != Size.Height || top + rows > height || message.Length - 8 < rows * width * 2)
            return;
        lock (_gate)
        {
            message.Slice(8, rows * width * 2).CopyTo(_pixels.AsSpan(top * width * 2));
            _hasImage = true;
        }
        PixelsChanged?.Invoke();
    }

    private void SetState(bool live, string reason)
    {
        Live = live;
        Reason = reason;
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
        }
        _send.Dispose();
    }
}

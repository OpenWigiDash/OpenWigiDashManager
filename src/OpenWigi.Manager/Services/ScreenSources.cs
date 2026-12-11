using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenWigi.Device.Gestures;
using OpenWigi.Device.Protocol;
using OpenWigi.Host;
using OpenWigi.Host.Display;
using OpenWigi.Host.Profiles;
using OpenWigi.Sdk;

namespace OpenWigi.Manager.Services;

/// <summary>O que a janela no monitor mostra e para onde vão os toques dela.</summary>
public interface IScreenSource
{
    /// <summary>Tamanho da tela em pixels (a imagem e as coordenadas do toque).</summary>
    PixelSize Size { get; }

    /// <summary>A página mostrada, em RGB565 (<see cref="Size"/>), ou null se ainda não há imagem.</summary>
    byte[]? Pixels { get; }

    /// <summary>A tela está viva (com este usuário). Sem isso a janela mostra <see cref="Reason"/> por cima.</summary>
    bool Live { get; }

    string Reason { get; }

    event Action? Changed;
    event Action? PixelsChanged;

    Task TouchAsync(TouchContact contact, int x, int y);
}

/// <summary>
/// Espelho de uma WigiDash do serviço (a principal ou uma a mais, USB ou virtual): a prévia que o serviço manda, e o
/// toque vira toque emulado no aparelho.
/// </summary>
public sealed class AgentScreenSource : IScreenSource, IDisposable
{
    private readonly AgentClient _agent;
    private readonly string _key;

    /// <param name="key">Chave do dispositivo (<see cref="OpenWigi.Ipc.DeviceEntry.Key"/>; vazia = a principal).</param>
    public AgentScreenSource(AgentClient agent, string key = "")
    {
        _agent = agent;
        _key = key;
        _agent.Changed += OnChanged;
        _agent.DevicePreviewChanged += OnPixels;
    }

    public PixelSize Size => GridGeometry.WigiDash.Screen;
    public byte[]? Pixels => _agent.PreviewOf(_key);
    public bool Live => _agent.IsOwnerOf(_key);
    public string Reason => _agent.ReasonOf(_key);
    public event Action? Changed;
    public event Action? PixelsChanged;

    public Task TouchAsync(TouchContact contact, int x, int y) => _agent.TouchAsync(_key, contact, x, y);

    private void OnChanged() => Changed?.Invoke();

    private void OnPixels(string key)
    {
        if (key == _key)
            PixelsChanged?.Invoke();
    }

    public void Dispose()
    {
        _agent.Changed -= OnChanged;
        _agent.DevicePreviewChanged -= OnPixels;
    }
}

/// <summary>
/// Um dispositivo que existe só no manager: a janela no monitor como tela própria. Tem perfil e painel próprios, com a
/// grade do tamanho da janela; recebe as páginas do compositor e transforma o toque em gestos, como a WigiDash virtual
/// do serviço (leitura a cada ~33 ms).
/// </summary>
public sealed class LocalDevice : IScreenSource, IDisplaySink, IAsyncDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(33);

    private readonly Lock _gate = new();
    private readonly Lock _pollGate = new();
    private readonly byte[][] _pages;
    private readonly GestureRecognizer _gestures = new();
    private readonly Timer _poll;
    private (TouchContact Contact, int X, int Y)? _injected;
    private int _shown;
    private bool _dirty;
    private bool _hasImage;

    private LocalDevice(string key, DeviceProfile profile)
    {
        Key = key;
        Profile = profile;
        Size = profile.Screen;
        _pages = Enumerable.Range(0, WigiDashProtocol.PageCount).Select(_ => new byte[Size.Width * Size.Height * 2]).ToArray();
        _poll = new Timer(_ => Poll(), null, PollInterval, PollInterval);
    }

    /// <summary>Chave do dispositivo no seletor do editor e id do perfil (<see cref="ScreenWindow.MonitorKey"/>).</summary>
    public string Key { get; }

    public DeviceProfile Profile { get; }
    public DashboardHost Host { get; private set; } = null!;
    public PixelSize Size { get; }
    public bool Live => true;
    public string Reason => string.Empty;

    public event Action? Changed
    {
        add { }
        remove { }
    }

    public event Action? PixelsChanged;

    public byte[]? Pixels
    {
        get
        {
            lock (_gate)
                return _hasImage ? (byte[])_pages[_shown].Clone() : null;
        }
    }

    /// <summary>
    /// Abre o painel do monitor com o perfil dele, do tamanho <paramref name="size"/> (o da janela, em pixels físicos):
    /// o perfil é criado na primeira vez e acompanha a janela quando ela muda de tamanho.
    /// </summary>
    /// <param name="columns">Colunas e linhas escolhidas em Conexões; 0 x 0 = as que cabem na janela.</param>
    public static async Task<LocalDevice> StartAsync(DashboardHost primary, string key, string name, PixelSize size,
        int columns, int rows, ILoggerFactory loggers, CancellationToken cancellationToken = default)
    {
        var store = new ProfileStore(primary.Options.DataDirectory);
        var profiles = store.Load().ToList();
        if (ProfileStore.Match(profiles, DeviceKind.Monitor, key) is not { } profile)
        {
            profile = new DeviceProfile
            {
                Name = name,
                Kind = DeviceKind.Monitor,
                DeviceId = key,
                Width = Math.Max(64, size.Width),
                Height = Math.Max(40, size.Height),
                Columns = columns,
                Rows = rows,
            };
            profiles.Add(profile);
            store.Save(profiles);
        }
        else if (profile.Width != size.Width || profile.Height != size.Height || profile.Columns != columns || profile.Rows != rows
                 || profile.Name != name)
        {
            // A janela mudou de tamanho ou a grade foi escolhida: a automática sai do tamanho novo, a escolhida fica.
            var resized = profile with { Width = Math.Max(64, size.Width), Height = Math.Max(40, size.Height), Columns = columns, Rows = rows, Name = name };
            profiles[profiles.IndexOf(profile)] = resized;
            store.Save(profiles);
            profile = resized;
        }

        var device = new LocalDevice(key, profile);
        var options = store.OptionsFor(profile, primary.Options with { SharedPlugins = primary.Plugins });
        device.Host = new DashboardHost(options, device, loggers);
        await device.Host.StartAsync(cancellationToken);
        await device.Host.ActivateAsync(true, cancellationToken);
        return device;
    }

    public ValueTask WriteAsync(int page, int byteOffset, ReadOnlyMemory<byte> rgb565, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (page < 0 || page >= _pages.Length || byteOffset < 0 || byteOffset + rgb565.Length > _pages[page].Length)
                return ValueTask.CompletedTask;
            rgb565.Span.CopyTo(_pages[page].AsSpan(byteOffset));
            if (page == _shown)
                _dirty = true;
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask ShowAsync(int page, Transition transition, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (page >= 0 && page < _pages.Length)
            {
                _shown = page;
                _hasImage = true;
                _dirty = true;
            }
        }
        return ValueTask.CompletedTask;
    }

    public Task TouchAsync(TouchContact contact, int x, int y)
    {
        lock (_gate)
            _injected = contact == TouchContact.None ? null : (contact, x, y);
        return Task.CompletedTask;
    }

    // Igual à WigiDash virtual: o Down vale até chegar o Up, e o Up vale uma leitura só. A imagem vai à janela no
    // mesmo ritmo, e só quando mudou.
    private void Poll()
    {
        TouchSample sample;
        bool dirty;
        lock (_gate)
        {
            sample = _injected is { } injected
                ? new TouchSample(injected.Contact, injected.X, injected.Y, 0, false)
                : new TouchSample(TouchContact.None, 0, 0, 0, false);
            if (_injected is { Contact: TouchContact.Up })
                _injected = null;
            dirty = _dirty && _hasImage;
            _dirty = false;
        }

        lock (_pollGate)
        {
            if (Host is { } host)
                foreach (var gesture in _gestures.Process(sample))
                    _ = host.HandleGestureAsync(gesture, CancellationToken.None);
        }
        if (dirty)
            PixelsChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await _poll.DisposeAsync();
        if (Host is not null)
            await Host.DisposeAsync();
    }
}

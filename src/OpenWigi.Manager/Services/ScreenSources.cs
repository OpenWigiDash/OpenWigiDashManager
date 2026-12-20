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

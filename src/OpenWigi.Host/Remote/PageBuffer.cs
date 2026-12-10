using OpenWigi.Device.Protocol;
using OpenWigi.Host.Display;
using OpenWigi.Sdk;

namespace OpenWigi.Host.Remote;

/// <summary>
/// As páginas de um dispositivo que não é a WigiDash (janela, celular, outro PC): recebe o que o compositor escreve e
/// guarda qual página está à mostra e quais linhas dela mudaram desde a última vez que alguém levou a imagem.
/// </summary>
public sealed class PageBuffer : IDisplaySink
{
    private readonly Lock _gate = new();
    private readonly byte[][] _pages;
    private int _shown;
    private bool _hasImage;
    private int _dirtyTop = int.MaxValue;
    private int _dirtyBottom = -1;

    public PageBuffer(PixelSize size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size.Width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(size.Height, 1);
        Size = size;
        _pages = Enumerable.Range(0, WigiDashProtocol.PageCount).Select(_ => new byte[size.Width * size.Height * 2]).ToArray();
    }

    public PixelSize Size { get; }
    public int Stride => Size.Width * 2;

    /// <summary>Alguma página já foi mostrada.</summary>
    public bool HasImage
    {
        get
        {
            lock (_gate)
                return _hasImage;
        }
    }

    /// <summary>Uma cópia da página à mostra (RGB565), ou null antes da primeira.</summary>
    public byte[]? Snapshot()
    {
        lock (_gate)
            return _hasImage ? (byte[])_pages[_shown].Clone() : null;
    }

    /// <summary>
    /// As linhas da página à mostra que mudaram desde a última chamada (<c>Top</c> e as linhas inteiras, em RGB565), e
    /// zera a marca. null = nada mudou.
    /// </summary>
    public (int Top, int Rows, byte[] Pixels)? TakeDirty()
    {
        lock (_gate)
        {
            if (!_hasImage || _dirtyBottom < _dirtyTop)
                return null;
            var top = _dirtyTop;
            var rows = _dirtyBottom - _dirtyTop + 1;
            var pixels = _pages[_shown].AsSpan(top * Stride, rows * Stride).ToArray();
            _dirtyTop = int.MaxValue;
            _dirtyBottom = -1;
            return (top, rows, pixels);
        }
    }

    /// <summary>Marca a página inteira para ir de novo (quem recebe acabou de conectar).</summary>
    public void MarkAllDirty()
    {
        lock (_gate)
        {
            _dirtyTop = 0;
            _dirtyBottom = Size.Height - 1;
        }
    }

    public ValueTask WriteAsync(int page, int byteOffset, ReadOnlyMemory<byte> rgb565, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (page < 0 || page >= _pages.Length || byteOffset < 0 || rgb565.IsEmpty || byteOffset + rgb565.Length > _pages[page].Length)
                return ValueTask.CompletedTask;
            rgb565.Span.CopyTo(_pages[page].AsSpan(byteOffset));
            if (page == _shown)
            {
                _dirtyTop = Math.Min(_dirtyTop, byteOffset / Stride);
                _dirtyBottom = Math.Max(_dirtyBottom, (byteOffset + rgb565.Length - 1) / Stride);
            }
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask ShowAsync(int page, Transition transition, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (page < 0 || page >= _pages.Length)
                return ValueTask.CompletedTask;
            _shown = page;
            _hasImage = true;
            _dirtyTop = 0;
            _dirtyBottom = Size.Height - 1;
        }
        return ValueTask.CompletedTask;
    }
}

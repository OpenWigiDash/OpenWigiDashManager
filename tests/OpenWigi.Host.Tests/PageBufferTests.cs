using OpenWigi.Device.Protocol;
using OpenWigi.Host.Remote;
using OpenWigi.Sdk;

namespace OpenWigi.Host.Tests;

public class PageBufferTests
{
    private readonly PageBuffer _buffer = new(new PixelSize(10, 6));

    [Fact]
    public async Task Antes_de_mostrar_uma_pagina_nao_ha_imagem()
    {
        await _buffer.WriteAsync(0, 0, new byte[20], default);

        Assert.Null(_buffer.Snapshot());
        Assert.Null(_buffer.TakeDirty());
    }

    [Fact]
    public async Task Mostrar_marca_a_pagina_inteira_e_escrever_so_as_linhas_tocadas()
    {
        await _buffer.ShowAsync(0, Transition.None, default);
        var all = _buffer.TakeDirty()!.Value;
        Assert.Equal((0, 6, 120), (all.Top, all.Rows, all.Pixels.Length));
        Assert.Null(_buffer.TakeDirty());

        // Linha 2 (byte 40) até o meio da linha 3.
        await _buffer.WriteAsync(0, 40, Enumerable.Repeat((byte)7, 30).ToArray(), default);
        var band = _buffer.TakeDirty()!.Value;
        Assert.Equal((2, 2), (band.Top, band.Rows));
        Assert.Equal(7, band.Pixels[0]);
    }

    [Fact]
    public async Task Escrita_na_pagina_escondida_nao_suja_a_mostrada()
    {
        await _buffer.ShowAsync(0, Transition.None, default);
        _buffer.TakeDirty();

        await _buffer.WriteAsync(1, 0, new byte[20], default);

        Assert.Null(_buffer.TakeDirty());
    }

    [Fact]
    public async Task Escrita_fora_da_pagina_e_ignorada()
    {
        await _buffer.ShowAsync(0, Transition.None, default);
        _buffer.TakeDirty();

        await _buffer.WriteAsync(0, 110, new byte[20], default);
        await _buffer.WriteAsync(5, 0, new byte[2], default);

        Assert.Null(_buffer.TakeDirty());
    }
}

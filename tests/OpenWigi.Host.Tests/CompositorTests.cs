using System.Buffers.Binary;
using OpenWigi.Device.Protocol;
using OpenWigi.Host.Display;
using OpenWigi.Host.Layout;
using OpenWigi.Sdk;

namespace OpenWigi.Host.Tests;

public class CompositorTests
{
    [Fact]
    public void Blit_converte_bgra_e_posiciona_no_lugar_do_widget()
    {
        var screen = new byte[WigiDashProtocol.FrameBytes];
        var frame = WidgetFrame.Solid(new PixelSize(2, 2), 255, 0, 0);
        Compositor.Blit(screen, new PixelRect(10, 20, 2, 2), frame, PixelRect.FromSize(frame.Size));

        Assert.Equal(0xF800, Pixel(screen, 10, 20));
        Assert.Equal(0, Pixel(screen, 12, 20));
    }

    [Fact]
    public void Regiao_suja_limita_o_que_e_copiado()
    {
        var screen = new byte[WigiDashProtocol.FrameBytes];
        var size = new PixelSize(4, 4);
        var full = WidgetFrame.Solid(size, 255, 255, 255);
        var dirty = new WidgetFrame(size, FramePixelFormat.Bgra32, full.Pixels, dirty: new PixelRect(0, 0, 1, 1));
        Compositor.Blit(screen, new PixelRect(0, 0, 4, 4), dirty, dirty.ChangedRegion);

        Assert.Equal(0xFFFF, Pixel(screen, 0, 0));
        Assert.Equal(0, Pixel(screen, 1, 0));
    }

    [Fact]
    public async Task Flush_manda_so_as_linhas_sujas()
    {
        var sink = new RecordingSink();
        var compositor = new Compositor(sink);
        var bounds = new WidgetPlacement { Column = 2, Row = 4, Size = WidgetSize.Small }.Bounds;

        compositor.Draw(bounds, WidgetFrame.Solid(WidgetSize.Small.CellSpan, 0, 255, 0));
        await compositor.FlushAsync(CancellationToken.None);
        await compositor.FlushAsync(CancellationToken.None); // nada novo: não manda de novo

        var write = Assert.Single(sink.Writes);
        Assert.Equal(bounds.Y * Compositor.RowBytes, write.Offset);
        Assert.Equal(143 * Compositor.RowBytes, write.Length);
    }

    [Fact]
    public async Task Tela_de_outro_tamanho_usa_a_propria_linha_e_altura()
    {
        var sink = new RecordingSink();
        var screen = new PixelSize(1280, 400);
        var compositor = new Compositor(sink, screen);
        Assert.Equal(2560, compositor.Stride);

        // Perto do canto de baixo à direita: fora da tela da WigiDash na largura, dentro desta.
        compositor.Draw(new PixelRect(1200, 380, 10, 10), WidgetFrame.Solid(new PixelSize(10, 10), 255, 0, 0));
        await compositor.FlushAsync(CancellationToken.None);
        var write = Assert.Single(sink.Writes);
        Assert.Equal(380 * 2560, write.Offset);
        Assert.Equal(10 * 2560, write.Length);

        // Desenho que passa da borda de baixo é cortado na altura desta tela.
        sink.Writes.Clear();
        compositor.Draw(new PixelRect(0, 395, 10, 10), WidgetFrame.Solid(new PixelSize(10, 10), 255, 0, 0));
        await compositor.FlushAsync(CancellationToken.None);
        Assert.Equal((395 * 2560, 5 * 2560), (sink.Writes[0].Offset, sink.Writes[0].Length));

        sink.Writes.Clear();
        await compositor.ShowPageAsync([], Transition.None, CancellationToken.None);
        Assert.Equal(screen.Width * screen.Height * 2, sink.Writes[0].Length);
    }

    [Fact]
    public async Task Faixas_longe_uma_da_outra_vao_em_envios_separados()
    {
        var sink = new RecordingSink();
        var compositor = new Compositor(sink);
        var top = WidgetGrid.CellBounds(0, 0, WidgetSize.Mini);
        var bottom = WidgetGrid.CellBounds(9, 7, WidgetSize.Mini);

        compositor.Draw(top, WidgetFrame.Solid(new PixelSize(top.Width, top.Height), 255, 0, 0));
        compositor.Draw(bottom, WidgetFrame.Solid(new PixelSize(bottom.Width, bottom.Height), 255, 0, 0));
        Assert.Equal([(4, 73), (518, 588)], compositor.DirtyBands);
        await compositor.FlushAsync(CancellationToken.None);

        Assert.Equal([(4 * Compositor.RowBytes, 69 * Compositor.RowBytes), (518 * Compositor.RowBytes, 70 * Compositor.RowBytes)],
            sink.Writes.Select(w => (w.Offset, w.Length)));
    }

    [Fact]
    public void Faixas_perto_ou_sobrepostas_viram_uma_so()
    {
        var compositor = new Compositor(new RecordingSink());
        var row0 = WidgetGrid.CellBounds(0, 0, WidgetSize.Mini); // 4..73
        var row1 = WidgetGrid.CellBounds(0, 1, WidgetSize.Mini); // 77..147, 4 linhas depois
        var row4 = WidgetGrid.CellBounds(0, 4, WidgetSize.Mini); // 298..367

        compositor.Draw(row4, WidgetFrame.Solid(new PixelSize(row4.Width, row4.Height), 1, 1, 1));
        compositor.Draw(row0, WidgetFrame.Solid(new PixelSize(row0.Width, row0.Height), 1, 1, 1));
        compositor.Draw(row1, WidgetFrame.Solid(new PixelSize(row1.Width, row1.Height), 1, 1, 1));

        Assert.Equal([(4, 147), (298, 367)], compositor.DirtyBands);
    }

    [Fact]
    public async Task Moldura_pinta_fundo_borda_e_corta_o_canto_do_conteudo()
    {
        var sink = new RecordingSink();
        var compositor = new Compositor(sink);
        var frame = TileFrame.Framed;
        var shape = new TileShape(WidgetGrid.CellBounds(2, 2, WidgetSize.Small), frame);
        var content = shape.Content;
        var white = WidgetFrame.Solid(new PixelSize(content.Width, content.Height), 255, 255, 255);

        await compositor.ShowPageAsync(frame.Background, [(shape, white)], Transition.None, CancellationToken.None);
        var screen = sink.LastFullPage!;

        var cell = shape.Cell;
        Assert.Equal(frame.Background.ToRgb565(), Pixel(screen, cell.X, cell.Y));                    // respiro
        Assert.Equal(frame.Background.ToRgb565(), Pixel(screen, cell.X + 3, cell.Y + 3));            // canto de fora cortado
        Assert.Equal(frame.BorderColor.ToRgb565(), Pixel(screen, cell.X + 3, cell.Y + 60));          // borda reta
        Assert.Equal(0xFFFF, Pixel(screen, content.X + content.Width / 2, content.Y + content.Height / 2));
        Assert.Equal(frame.BorderColor.ToRgb565(), Pixel(screen, content.X, content.Y));             // canto do conteúdo
        Assert.Equal(0xFFFF, Pixel(screen, content.X + 20, content.Y));                              // reta do conteúdo

        // Um quadro novo do widget não apaga o arredondado.
        compositor.Draw(shape, white);
        await compositor.FlushAsync(CancellationToken.None);
        Assert.Equal(frame.BorderColor.ToRgb565(), Pixel(sink.Merged(compositor.FrontPage), content.X, content.Y));
    }

    [Fact]
    public async Task Sem_moldura_o_conteudo_ocupa_a_celula_inteira()
    {
        var sink = new RecordingSink();
        var compositor = new Compositor(sink);
        var shape = new TileShape(WidgetGrid.CellBounds(0, 0, WidgetSize.Small), TileFrame.None);
        Assert.Equal(shape.Cell, shape.Content);

        var white = WidgetFrame.Solid(WidgetSize.Small.CellSpan, 255, 255, 255);
        await compositor.ShowPageAsync(TileFrame.None.Background, [(shape, white)], Transition.None, CancellationToken.None);
        Assert.Equal(0xFFFF, Pixel(sink.LastFullPage!, shape.Cell.X, shape.Cell.Y));
        Assert.Equal(0xFFFF, Pixel(sink.LastFullPage!, shape.Cell.Right - 1, shape.Cell.Bottom - 1));
        Assert.Equal(0, Pixel(sink.LastFullPage!, 0, 0)); // folga da borda: fundo da página
    }

    [Fact]
    public async Task Quadro_que_chega_durante_o_envio_da_pagina_nao_se_perde()
    {
        // Na abertura, os widgets redesenham (logo do servidor, avatares) enquanto a página inteira ainda
        // está indo para o aparelho; o quadro novo tem que aparecer na página que entra.
        var sink = new RecordingSink();
        var compositor = new Compositor(sink);
        var shape = new TileShape(WidgetGrid.CellBounds(2, 2, WidgetSize.Small), TileFrame.None);
        var red = WidgetFrame.Solid(WidgetSize.Small.CellSpan, 255, 0, 0);
        var green = WidgetFrame.Solid(WidgetSize.Small.CellSpan, 0, 255, 0);
        var gate = new TaskCompletionSource();
        sink.FullPageGate = gate.Task;

        var showing = compositor.ShowPageAsync(TileFrame.None.Background, [(shape, red)], Transition.None, CancellationToken.None);
        compositor.Draw(shape, green);
        gate.SetResult();
        await showing;
        await compositor.FlushAsync(CancellationToken.None);

        var screen = sink.Merged(compositor.FrontPage);
        Assert.Equal(0x07E0, Pixel(screen, shape.Cell.X + 10, shape.Cell.Y + 10));
    }

    [Fact]
    public void Mistura_de_cores_vai_de_uma_a_outra()
    {
        Assert.Equal(0xFFFF, Compositor.Mix(0xFFFF, 0x0000, 1f));
        Assert.Equal(0x0000, Compositor.Mix(0xFFFF, 0x0000, 0f));
        var half = Compositor.Mix(0xF800, 0x0000, 0.5f);
        Assert.InRange(half >> 11, 15, 16);
    }

    [Fact]
    public void Grade_fecha_a_tela_do_aparelho()
    {
        Assert.Equal(new PixelSize(WigiDashProtocol.Width, WigiDashProtocol.Height), WidgetGrid.Screen);
    }

    [Fact]
    public void Layout_acha_espaco_livre_sem_sobrepor()
    {
        var page = new LayoutPage { Widgets = [new WidgetPlacement { Column = 0, Row = 0, Size = WidgetSize.Large }] };
        Assert.Equal((4, 0), page.FindFreeCell(WidgetSize.Wide));
        Assert.Null(new LayoutPage { Widgets = [new WidgetPlacement { Size = WidgetSize.FullScreen }] }.FindFreeCell(WidgetSize.Mini));
    }

    [Fact]
    public void Layout_da_grade_5x4_e_convertido_sem_mudar_nada_de_lugar()
    {
        var dir = Path.Combine(Path.GetTempPath(), "openwigi-layout-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "layout.json");
            File.WriteAllText(path, """
                {
                  "pages": [ { "name": "P", "widgets": [
                    { "column": 1, "row": 2, "size": "2x1" },
                    { "column": 4, "row": 3 }
                  ] } ]
                }
                """);
            var store = new LayoutStore(path);
            Assert.True(store.NeedsMigration());
            var layout = store.Load();

            var widgets = layout.Pages[0].Widgets;
            Assert.Equal((2, 4, WidgetSize.Wide), (widgets[0].Column, widgets[0].Row, widgets[0].Size));
            Assert.Equal(new PixelRect(207, 298, 400, 143), widgets[0].Bounds); // o mesmo lugar da grade 5x4
            Assert.Equal((8, 6, WidgetSize.Small), (widgets[1].Column, widgets[1].Row, widgets[1].Size));
            Assert.Equal(TileFrame.Default, layout.Pages[0].Frame);

            store.Save(layout);
            Assert.False(store.NeedsMigration());
            var again = store.Load();
            Assert.Equal((2, 4), (again.Pages[0].Widgets[0].Column, again.Pages[0].Widgets[0].Row));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Moldura_da_pagina_vai_e_volta_do_layout_json_com_cores_em_hex()
    {
        var dir = Path.Combine(Path.GetTempPath(), "openwigi-layout-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "layout.json");
            var store = new LayoutStore(path);
            var frame = new TileFrame { Spacing = 1, Border = 0, Rounded = false, BorderColor = new(1, 2, 3), Background = new(250, 128, 0) };
            store.Save(new DashboardLayout { Pages = [new LayoutPage { Name = "P", Frame = frame }] });

            var json = File.ReadAllText(path);
            Assert.Contains("\"#FA8000\"", json);
            Assert.Contains("\"grid\": 2", json);
            Assert.DoesNotContain("inset", json, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(frame, store.Load().Pages[0].Frame);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static ushort Pixel(byte[] screen, int x, int y) =>
        BinaryPrimitives.ReadUInt16LittleEndian(screen.AsSpan(y * Compositor.RowBytes + x * 2));

    [Fact]
    public async Task Tile_pressionado_encolhe_escurece_e_volta_igual()
    {
        var sink = new RecordingSink();
        var compositor = new Compositor(sink);
        var cell = new PixelRect(100, 100, 100, 80);
        var shape = new TileShape(cell, TileFrame.Framed);
        var frame = WidgetFrame.Solid(TileFrame.Framed.ContentSize(new PixelSize(cell.Width, cell.Height)), 255, 255, 255);
        await compositor.ShowPageAsync(TileFrame.Framed.Background, [(shape, frame)], Transition.None, CancellationToken.None);
        var normal = sink.LastFullPage!;
        var page = compositor.FrontPage;

        compositor.Press(shape, frame);
        await compositor.FlushAsync(CancellationToken.None);
        var pressed = sink.Merged(page);

        // Centro: branco escurecido. Beirada da célula, que antes era borda: agora é fundo da página.
        var center = Pixel(pressed, cell.X + cell.Width / 2, cell.Y + cell.Height / 2);
        Assert.True(Red(center) < 31 && Red(center) > 20, $"centro {center:X4}");
        var edge = (cell.X + TileFrame.Framed.Spacing + 1, cell.Y + cell.Height / 2);
        Assert.Equal(TileFrame.Framed.Background.ToRgb565(), Pixel(pressed, edge.Item1, edge.Item2));
        Assert.NotEqual(Pixel(normal, edge.Item1, edge.Item2), Pixel(pressed, edge.Item1, edge.Item2));

        compositor.Unpress(frame);
        await compositor.FlushAsync(CancellationToken.None);
        Assert.Equal(normal, sink.Merged(page));
        Assert.Null(compositor.Pressed);
    }

    [Fact]
    public async Task Quadro_novo_com_o_dedo_em_cima_continua_afundado()
    {
        var sink = new RecordingSink();
        var compositor = new Compositor(sink);
        var cell = new PixelRect(100, 100, 100, 80);
        var shape = new TileShape(cell, TileFrame.Framed);
        var size = TileFrame.Framed.ContentSize(new PixelSize(cell.Width, cell.Height));
        await compositor.ShowPageAsync(TileFrame.Framed.Background, [(shape, WidgetFrame.Solid(size, 255, 255, 255))], Transition.None, CancellationToken.None);

        compositor.Press(shape, WidgetFrame.Solid(size, 255, 255, 255));
        compositor.Draw(shape, WidgetFrame.Solid(size, 0, 0, 255));
        await compositor.FlushAsync(CancellationToken.None);
        var pressed = sink.Merged(compositor.FrontPage);

        Assert.Equal(TileFrame.Framed.Background.ToRgb565(), Pixel(pressed, cell.X + TileFrame.Framed.Spacing + 1, cell.Y + cell.Height / 2));
        var center = Pixel(pressed, cell.X + cell.Width / 2, cell.Y + cell.Height / 2);
        Assert.True((center & 0x1F) is > 20 and < 31 && (center >> 5) == 0, $"centro {center:X4}");
    }

    [Fact]
    public async Task Pagina_nova_entra_sem_tile_afundado()
    {
        var compositor = new Compositor(new RecordingSink());
        var shape = new TileShape(new PixelRect(100, 100, 100, 80), TileFrame.Framed);
        compositor.Press(shape, null);
        Assert.NotNull(compositor.Pressed);

        await compositor.ShowPageAsync(TileFrame.Framed.Background, [(shape, null)], Transition.None, CancellationToken.None);
        Assert.Null(compositor.Pressed);
    }

    [Fact]
    public void Tela_cheia_nao_afunda()
    {
        var compositor = new Compositor(new RecordingSink());
        compositor.Press(new TileShape(PixelRect.FromSize(Compositor.WigiDashScreen)), null);
        Assert.Null(compositor.Pressed);
    }

    private static int Red(ushort pixel) => pixel >> 11;

    private sealed class RecordingSink : IDisplaySink
    {
        private readonly Dictionary<int, byte[]> _pages = [];

        public List<(int Page, int Offset, int Length)> Writes { get; } = [];
        public byte[]? LastFullPage { get; private set; }

        /// <summary>Segura o envio de página inteira até completar (para simular o USB lento).</summary>
        public Task? FullPageGate { get; set; }

        public async ValueTask WriteAsync(int page, int byteOffset, ReadOnlyMemory<byte> rgb565, CancellationToken cancellationToken)
        {
            if (FullPageGate is { } gate && byteOffset == 0 && rgb565.Length == WigiDashProtocol.FrameBytes)
                await gate;
            Writes.Add((page, byteOffset, rgb565.Length));
            if (!_pages.TryGetValue(page, out var buffer))
                _pages[page] = buffer = new byte[WigiDashProtocol.FrameBytes];
            rgb565.Span.CopyTo(buffer.AsSpan(byteOffset));
            if (byteOffset == 0 && rgb565.Length == WigiDashProtocol.FrameBytes)
                LastFullPage = rgb565.ToArray();
        }

        /// <summary>A página do aparelho com tudo que já foi escrito nela.</summary>
        public byte[] Merged(int page) => _pages[page];

        public ValueTask ShowAsync(int page, Transition transition, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}

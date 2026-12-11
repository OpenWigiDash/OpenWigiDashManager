using System.Buffers.Binary;
using OpenWigi.Device.Display;
using OpenWigi.Device.Protocol;
using OpenWigi.Sdk;

namespace OpenWigi.Host.Display;

/// <summary>Para onde vão os pixels compostos: o serviço (via IPC) ou um falso nos testes.</summary>
public interface IDisplaySink
{
    /// <summary>Escreve um trecho de uma página do hardware, a partir de <paramref name="byteOffset"/>.</summary>
    ValueTask WriteAsync(int page, int byteOffset, ReadOnlyMemory<byte> rgb565, CancellationToken cancellationToken);

    ValueTask ShowAsync(int page, Transition transition, CancellationToken cancellationToken);
}

/// <summary>
/// Onde e como um widget aparece na tela: as células que ocupa e a moldura da página. Sem moldura
/// (<see cref="Frame"/> null, como em tela cheia) o conteúdo ocupa as células inteiras.
/// </summary>
public readonly record struct TileShape(PixelRect Cell, TileFrame? Frame = null)
{
    /// <summary>A célula menos o respiro: o que a borda contorna.</summary>
    public PixelRect Tile => Frame is { Spacing: var s and > 0 }
        ? new PixelRect(Cell.X + s, Cell.Y + s, Cell.Width - 2 * s, Cell.Height - 2 * s)
        : Cell;

    /// <summary>Área de conteúdo: o quadro do widget vai aqui.</summary>
    public PixelRect Content => Frame is { } frame ? frame.ContentBounds(Cell) : Cell;

    public int OuterRadius => Frame?.OuterRadius(new PixelSize(Tile.Width, Tile.Height)) ?? 0;

    /// <summary>Raio do canto do conteúdo: o de fora menos a borda, para a borda ter largura igual na curva.</summary>
    public int InnerRadius => Math.Max(0, OuterRadius - (Frame?.Border ?? 0));

    /// <summary>Cor que aparece no canto cortado do conteúdo: a da borda, ou o fundo se não há borda.</summary>
    public WidgetColor InnerOutside => Frame is { } frame && frame.Border > 0 ? frame.BorderColor : Frame?.Background ?? default;
}

/// <summary>
/// Monta a tela em RGB565 a partir dos quadros dos widgets e manda só as linhas que mudaram.
/// Usa duas páginas do hardware (0 e 1): a página do layout que está na tela vive numa, e a próxima
/// é montada na outra antes da troca, para a animação mostrar conteúdo pronto. A página 2 é do serviço.
/// </summary>
/// <remarks>
/// A moldura (fundo, borda e cantos) é pintada ao montar a página. O quadro de um widget só cobre a área
/// de conteúdo, e depois de copiado os cantos dele são cortados de novo, então atualização parcial não
/// apaga o arredondado.
/// </remarks>
public sealed class Compositor(IDisplaySink sink, PixelSize screenSize)
{
    /// <summary>Tela da WigiDash (1016x592), o tamanho de quem não diz outro.</summary>
    public static PixelSize WigiDashScreen { get; } = new(WigiDashProtocol.Width, WigiDashProtocol.Height);

    /// <summary>Bytes de uma linha da tela da WigiDash. Para o tamanho deste compositor, use <see cref="Stride"/>.</summary>
    public const int RowBytes = WigiDashProtocol.Width * 2;

    public Compositor(IDisplaySink sink) : this(sink, WigiDashScreen)
    {
    }

    /// <summary>Tamanho da tela que este compositor monta.</summary>
    public PixelSize Screen { get; } = screenSize.Width > 0 && screenSize.Height > 0
        ? screenSize
        : throw new ArgumentOutOfRangeException(nameof(screenSize), screenSize, "A tela precisa ter largura e altura.");

    /// <summary>Bytes de uma linha da tela (RGB565).</summary>
    public int Stride => Screen.Width * 2;

    /// <summary>Faixas sujas separadas por menos linhas que isto vão num envio só (cada envio tem custo fixo).</summary>
    public const int MergeGap = 8;

    private static readonly int[] HardwarePages = [0, 1];
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, float[]> Coverages = new();

    private readonly Surface[] _buffers = [Surface.Create(screenSize), Surface.Create(screenSize)];
    private readonly Lock _gate = new();
    private readonly List<(int Top, int Bottom)> _dirty = []; // ordenadas, sem sobreposição; Bottom exclusivo
    private int _front;           // índice em HardwarePages da página que está na tela

    // Desenhos que chegam enquanto uma página inteira está a caminho do aparelho: vão para a página da
    // frente (que está saindo) e são refeitos na nova quando ela entra, senão se perdem até o próximo quadro.
    private List<Func<Surface, PixelRect>>? _lateDraws;

    // Tile com o dedo em cima: desenhado encolhido e escurecido até soltar. Só um por vez (um dedo).
    private TileShape? _pressed;

    /// <summary>Quanto o tile pressionado encolhe (lado novo / lado normal), centrado na célula.</summary>
    public const float PressScale = 0.94f;

    /// <summary>Quanto sobra da cor do tile pressionado (o resto vira preto).</summary>
    public const float PressShade = 0.8f;

    /// <summary>Tile que está pressionado agora, se algum (para os testes).</summary>
    internal TileShape? Pressed
    {
        get
        {
            lock (_gate)
                return _pressed;
        }
    }

    /// <summary>Fundo da página que está na tela: o que <see cref="Clear"/> pinta.</summary>
    public WidgetColor Background { get; set; } = new(0, 0, 0);

    /// <summary>Página do hardware que está na tela.</summary>
    public int FrontPage => HardwarePages[_front];

    /// <summary>Faixas de linhas que ainda não foram enviadas (para os testes).</summary>
    internal IReadOnlyList<(int Top, int Bottom)> DirtyBands
    {
        get
        {
            lock (_gate)
                return _dirty.ToArray();
        }
    }

    /// <summary>Copia o quadro do widget para a área de conteúdo dele e marca as linhas sujas.</summary>
    public void Draw(TileShape shape, WidgetFrame frame)
    {
        lock (_gate)
        {
            if (_pressed is { } pressed && pressed.Cell == shape.Cell)
            {
                // O widget redesenhou com o dedo ainda em cima (um botão que muda ao toque): continua afundado.
                PaintPressed(_buffers[_front], shape, frame);
                MarkDirty(shape.Cell.Y, shape.Cell.Bottom);
                _lateDraws?.Add(screen =>
                {
                    PaintPressed(screen, shape, frame);
                    return shape.Cell;
                });
                return;
            }
            var changed = DrawOn(_buffers[_front], shape, frame);
            MarkDirty(changed.Y, changed.Bottom);
            _lateDraws?.Add(screen => DrawOn(screen, shape, frame));
        }
    }

    private static PixelRect DrawOn(Surface screen, TileShape shape, WidgetFrame frame)
    {
        var content = shape.Content;
        var region = frame.ChangedRegion;
        Blit(screen, content, frame, region);
        var changed = new PixelRect(content.X + region.X, content.Y + region.Y, region.Width, region.Height);
        RoundCorners(screen, content, shape.InnerRadius, shape.InnerOutside, changed);
        return changed;
    }

    /// <summary>Copia o quadro para um retângulo sem moldura.</summary>
    public void Draw(PixelRect bounds, WidgetFrame frame) => Draw(new TileShape(bounds), frame);

    /// <summary>
    /// Mostra o tile afundado (encolhido e escurecido) enquanto o dedo está nele. Sem moldura (tela cheia)
    /// não há efeito: o widget ocupa a tela toda.
    /// </summary>
    public void Press(TileShape shape, WidgetFrame? frame)
    {
        if (shape.Frame is null)
            return;
        lock (_gate)
        {
            if (_pressed is { } old && old.Cell != shape.Cell)
                return; // outro tile já está afundado: o primeiro toque vale até soltar
            _pressed = shape;
            PaintPressed(_buffers[_front], shape, frame);
            MarkDirty(shape.Cell.Y, shape.Cell.Bottom);
            _lateDraws?.Add(screen =>
            {
                PaintPressed(screen, shape, frame);
                return shape.Cell;
            });
        }
    }

    /// <summary>Dedo saiu: redesenha o tile pressionado no tamanho normal com <paramref name="frame"/>.</summary>
    public void Unpress(WidgetFrame? frame)
    {
        lock (_gate)
        {
            if (_pressed is not { } shape)
                return;
            _pressed = null;
            PaintNormal(_buffers[_front], shape, frame);
            MarkDirty(shape.Cell.Y, shape.Cell.Bottom);
            _lateDraws?.Add(screen =>
            {
                PaintNormal(screen, shape, frame);
                return shape.Cell;
            });
        }
    }

    private static void PaintNormal(Surface screen, TileShape shape, WidgetFrame? frame)
    {
        Fill(screen, shape.Cell, shape.Frame?.Background ?? default);
        PaintTile(screen, shape, frame);
    }

    // Monta o tile normal (escurecido) numa superfície do tamanho da célula e copia reduzido para o meio
    // da célula, com o fundo da página em volta.
    private static void PaintPressed(Surface screen, TileShape shape, WidgetFrame? frame)
    {
        var cell = shape.Cell;
        if (cell.Width <= 0 || cell.Height <= 0)
            return;
        var background = shape.Frame?.Background ?? default;
        var local = Surface.Create(new PixelSize(cell.Width, cell.Height));
        Fill(local, PixelRect.FromSize(new PixelSize(cell.Width, cell.Height)), background);
        PaintTile(local, shape with { Cell = new PixelRect(0, 0, cell.Width, cell.Height) }, frame, PressShade);

        Fill(screen, cell, background);
        var width = Math.Max(1, (int)MathF.Round(cell.Width * PressScale));
        var height = Math.Max(1, (int)MathF.Round(cell.Height * PressScale));
        var target = new PixelRect(cell.X + (cell.Width - width) / 2, cell.Y + (cell.Height - height) / 2, width, height);
        Downscale(local, screen, target);
    }

    // Reduz a superfície inteira para dentro de target (bilinear: a redução é pequena, não precisa de mais).
    private static void Downscale(Surface source, Surface screen, PixelRect target)
    {
        var sx = (float)source.Width / target.Width;
        var sy = (float)source.Height / target.Height;
        for (var y = 0; y < target.Height; y++)
        {
            var screenY = target.Y + y;
            if (screenY < 0 || screenY >= screen.Height)
                continue;
            var fy = Math.Clamp((y + 0.5f) * sy - 0.5f, 0, source.Height - 1);
            var y0 = (int)fy;
            var y1 = Math.Min(y0 + 1, source.Height - 1);
            var wy = fy - y0;
            for (var x = 0; x < target.Width; x++)
            {
                var screenX = target.X + x;
                if (screenX < 0 || screenX >= screen.Width)
                    continue;
                var fx = Math.Clamp((x + 0.5f) * sx - 0.5f, 0, source.Width - 1);
                var x0 = (int)fx;
                var x1 = Math.Min(x0 + 1, source.Width - 1);
                var wx = fx - x0;
                var top = Mix(PixelAt(source, x0, y0), PixelAt(source, x1, y0), 1 - wx);
                var bottom = Mix(PixelAt(source, x0, y1), PixelAt(source, x1, y1), 1 - wx);
                BinaryPrimitives.WriteUInt16LittleEndian(screen.Pixels.AsSpan(screenY * screen.Stride + screenX * 2, 2), Mix(top, bottom, 1 - wy));
            }
        }
    }

    private static ushort PixelAt(Surface surface, int x, int y) =>
        BinaryPrimitives.ReadUInt16LittleEndian(surface.Pixels.AsSpan(y * surface.Stride + x * 2, 2));

    private static void Darken(Surface screen, PixelRect bounds, float shade)
    {
        for (var y = Math.Max(0, bounds.Y); y < Math.Min(screen.Height, bounds.Bottom); y++)
            for (var x = Math.Max(0, bounds.X); x < Math.Min(screen.Width, bounds.Right); x++)
            {
                var span = screen.Pixels.AsSpan(y * screen.Stride + x * 2, 2);
                BinaryPrimitives.WriteUInt16LittleEndian(span, Mix(BinaryPrimitives.ReadUInt16LittleEndian(span), 0, shade));
            }
    }

    private static WidgetColor Shade(WidgetColor color, float shade) =>
        new((byte)MathF.Round(color.R * shade), (byte)MathF.Round(color.G * shade), (byte)MathF.Round(color.B * shade));

    /// <summary>Pinta o fundo numa área (widget removido, espaço vazio).</summary>
    public void Clear(PixelRect bounds)
    {
        lock (_gate)
        {
            if (_pressed is { } pressed && Overlaps(pressed.Cell, bounds))
                _pressed = null; // o widget saiu dali: não há mais o que soltar
            Fill(_buffers[_front], bounds, Background);
            MarkDirty(bounds.Y, bounds.Bottom);
            _lateDraws?.Add(screen =>
            {
                Fill(screen, bounds, Background);
                return bounds;
            });
        }
    }

    /// <summary>
    /// Manda ao aparelho as linhas que mudaram desde o último envio: uma escrita por faixa, então dois
    /// widgets longe um do outro não levam junto as linhas do meio.
    /// </summary>
    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        List<(int Offset, byte[] Chunk)> chunks;
        int page;
        lock (_gate)
        {
            if (_dirty.Count == 0)
                return;
            var front = _buffers[_front];
            var stride = front.Stride;
            chunks = _dirty.Select(b => (b.Top * stride, front.Pixels.AsSpan(b.Top * stride, (b.Bottom - b.Top) * stride).ToArray())).ToList();
            page = HardwarePages[_front];
            _dirty.Clear();
        }
        foreach (var (offset, chunk) in chunks)
            await sink.WriteAsync(page, offset, chunk, cancellationToken);
    }

    /// <summary>
    /// Monta uma página inteira na página de trás do hardware, manda e mostra com a animação.
    /// <paramref name="widgets"/> traz o lugar e o último quadro de cada widget da página nova.
    /// </summary>
    public async ValueTask ShowPageAsync(WidgetColor background, IEnumerable<(TileShape Shape, WidgetFrame? Frame)> widgets,
        Transition transition, CancellationToken cancellationToken)
    {
        Surface back;
        int backIndex;
        lock (_gate)
        {
            backIndex = 1 - _front;
            back = _buffers[backIndex];
            Fill(back, PixelRect.FromSize(Screen), background);
            foreach (var (shape, frame) in widgets)
                PaintTile(back, shape, frame);
            _lateDraws = [];
            _pressed = null; // página nova entra sem nada afundado
        }

        try
        {
            await sink.WriteAsync(HardwarePages[backIndex], 0, back.Pixels.ToArray(), cancellationToken);
            await sink.ShowAsync(HardwarePages[backIndex], transition, cancellationToken);
            lock (_gate)
            {
                _front = backIndex;
                Background = background;
                _dirty.Clear();
                // O que mudou durante o envio ainda não está na página nova: refaz por cima, na ordem em
                // que chegou, e marca para o próximo FlushAsync mandar.
                foreach (var draw in _lateDraws!)
                {
                    var changed = draw(back);
                    MarkDirty(changed.Y, changed.Bottom);
                }
            }
        }
        finally
        {
            lock (_gate)
                _lateDraws = null;
        }
    }

    /// <summary>Página sem moldura (fundo preto), como antes: para quem só tem retângulos.</summary>
    public ValueTask ShowPageAsync(IEnumerable<(PixelRect Bounds, WidgetFrame? Frame)> widgets, Transition transition,
        CancellationToken cancellationToken) =>
        ShowPageAsync(new WidgetColor(0, 0, 0), widgets.Select(w => (new TileShape(w.Bounds), w.Frame)), transition, cancellationToken);

    /// <summary>Reenvia a página da frente inteira e mostra (o dono da tela mudou ou o aparelho reconectou).</summary>
    public async ValueTask RepaintAsync(CancellationToken cancellationToken)
    {
        byte[] copy;
        lock (_gate)
        {
            copy = _buffers[_front].Pixels.ToArray();
            _dirty.Clear();
        }
        await sink.WriteAsync(FrontPage, 0, copy, cancellationToken);
        await sink.ShowAsync(FrontPage, Transition.None, cancellationToken);
    }

    private void MarkDirty(int top, int bottom)
    {
        top = Math.Max(0, top);
        bottom = Math.Min(Screen.Height, bottom);
        if (bottom <= top)
            return;
        var index = 0;
        while (index < _dirty.Count && _dirty[index].Bottom + MergeGap <= top)
            index++;
        // Junta com todas as faixas que encostam (ou quase) na nova.
        while (index < _dirty.Count && _dirty[index].Top <= bottom + MergeGap - 1)
        {
            top = Math.Min(top, _dirty[index].Top);
            bottom = Math.Max(bottom, _dirty[index].Bottom);
            _dirty.RemoveAt(index);
        }
        _dirty.Insert(index, (top, bottom));
    }

    // Fundo já pintado: borda (com o canto de fora suavizado contra o fundo), conteúdo, e o canto do
    // conteúdo suavizado contra a borda.
    // shade < 1 escurece borda e conteúdo (tile pressionado), sem escurecer o fundo da página nos cantos.
    private static void PaintTile(Surface screen, TileShape shape, WidgetFrame? frame, float shade = 1f)
    {
        var content = shape.Content;
        var hasBorder = shape.Frame is { Border: > 0 };
        if (shape.Frame is { } tileFrame)
        {
            var tile = shape.Tile;
            if (hasBorder)
                Fill(screen, tile, Shade(tileFrame.BorderColor, shade));
            RoundCorners(screen, tile, shape.OuterRadius, tileFrame.Background, tile);
        }
        if (frame is null)
            return;
        Blit(screen, content, frame, PixelRect.FromSize(frame.Size));
        if (shade < 1f)
            Darken(screen, content, shade);
        var innerOutside = hasBorder ? Shade(shape.InnerOutside, shade) : shape.InnerOutside;
        RoundCorners(screen, content, shape.InnerRadius, innerOutside, content);
    }

    private static bool Overlaps(PixelRect a, PixelRect b) =>
        a.X < b.Right && b.X < a.Right && a.Y < b.Bottom && b.Y < a.Bottom;

    /// <summary>
    /// Corta os cantos de <paramref name="rect"/> num arco de raio <paramref name="radius"/>, misturando a
    /// borda do arco com <paramref name="outside"/> conforme a fração do pixel que fica fora. Só mexe nos
    /// pixels dentro de <paramref name="clip"/>.
    /// </summary>
    internal static void RoundCorners(Surface screen, PixelRect rect, int radius, WidgetColor outside, PixelRect clip)
    {
        radius = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2);
        if (radius <= 0)
            return;
        var coverage = Coverages.GetOrAdd(radius, CornerCoverage);
        var color = outside.ToRgb565();
        for (var j = 0; j < radius; j++)
            for (var i = 0; i < radius; i++)
            {
                var inside = coverage[j * radius + i];
                if (inside >= 1f)
                    continue;
                BlendAt(screen, rect.X + i, rect.Y + j, color, inside, clip);
                BlendAt(screen, rect.Right - 1 - i, rect.Y + j, color, inside, clip);
                BlendAt(screen, rect.X + i, rect.Bottom - 1 - j, color, inside, clip);
                BlendAt(screen, rect.Right - 1 - i, rect.Bottom - 1 - j, color, inside, clip);
            }
    }

    // Fração de cada pixel do canto de cima à esquerda que fica dentro do arco (4x4 amostras por pixel).
    private static float[] CornerCoverage(int radius)
    {
        const int samples = 4;
        var table = new float[radius * radius];
        var r2 = (double)radius * radius;
        for (var j = 0; j < radius; j++)
            for (var i = 0; i < radius; i++)
            {
                var hits = 0;
                for (var sy = 0; sy < samples; sy++)
                    for (var sx = 0; sx < samples; sx++)
                    {
                        var dx = radius - (i + (sx + 0.5) / samples);
                        var dy = radius - (j + (sy + 0.5) / samples);
                        if (dx * dx + dy * dy <= r2)
                            hits++;
                    }
                table[j * radius + i] = hits / (float)(samples * samples);
            }
        return table;
    }

    private static void BlendAt(Surface screen, int x, int y, ushort outside, float inside, PixelRect clip)
    {
        if (!clip.Contains(x, y) || x < 0 || x >= screen.Width || y < 0 || y >= screen.Height)
            return;
        var span = screen.Pixels.AsSpan(y * screen.Stride + x * 2, 2);
        var pixel = BinaryPrimitives.ReadUInt16LittleEndian(span);
        BinaryPrimitives.WriteUInt16LittleEndian(span, Mix(pixel, outside, inside));
    }

    /// <summary>Mistura duas cores RGB565: <paramref name="amount"/> de <paramref name="a"/> e o resto de <paramref name="b"/>.</summary>
    internal static ushort Mix(ushort a, ushort b, float amount)
    {
        int Channel(int shift, int mask) =>
            (int)MathF.Round(((a >> shift) & mask) * amount + ((b >> shift) & mask) * (1 - amount));
        return (ushort)((Channel(11, 0x1F) << 11) | (Channel(5, 0x3F) << 5) | Channel(0, 0x1F));
    }

    /// <summary>Copia <paramref name="region"/> do quadro para a tela, cortando o que sair dela.</summary>
    internal static void Blit(Surface screen, PixelRect bounds, WidgetFrame frame, PixelRect region)
    {
        var width = Math.Min(region.Width, Math.Min(frame.Size.Width, bounds.Width) - region.X);
        var height = Math.Min(region.Height, Math.Min(frame.Size.Height, bounds.Height) - region.Y);
        var pixels = frame.Pixels.Span;
        var bpp = WidgetFrame.BytesPerPixel(frame.Format);

        for (var y = 0; y < height; y++)
        {
            var screenY = bounds.Y + region.Y + y;
            if (screenY < 0 || screenY >= screen.Height)
                continue;
            var source = pixels.Slice((region.Y + y) * frame.Stride + region.X * bpp);
            for (var x = 0; x < width; x++)
            {
                var screenX = bounds.X + region.X + x;
                if (screenX < 0 || screenX >= screen.Width)
                    continue;
                var target = screen.Pixels.AsSpan(screenY * screen.Stride + screenX * 2, 2);
                if (frame.Format == FramePixelFormat.Rgb565)
                    source.Slice(x * 2, 2).CopyTo(target);
                else
                    BinaryPrimitives.WriteUInt16LittleEndian(target, Rgb565.Pack(source[x * 4 + 2], source[x * 4 + 1], source[x * 4]));
            }
        }
    }

    private static void Fill(Surface screen, PixelRect bounds, WidgetColor color)
    {
        var value = color.ToRgb565();
        for (var y = Math.Max(0, bounds.Y); y < Math.Min(screen.Height, bounds.Bottom); y++)
            for (var x = Math.Max(0, bounds.X); x < Math.Min(screen.Width, bounds.Right); x++)
                BinaryPrimitives.WriteUInt16LittleEndian(screen.Pixels.AsSpan(y * screen.Stride + x * 2, 2), value);
    }
}

/// <summary>Uma tela em RGB565 na memória: os bytes e a largura, de onde saem a linha e a altura.</summary>
internal readonly record struct Surface(byte[] Pixels, int Width)
{
    public int Stride => Width * 2;
    public int Height => Pixels.Length / Stride;

    public static Surface Create(PixelSize size) => new(new byte[size.Width * size.Height * 2], size.Width);

    /// <summary>Um buffer do tamanho da tela da WigiDash (o que os testes antigos usam).</summary>
    public static implicit operator Surface(byte[] pixels) => new(pixels, WigiDashProtocol.Width);
}

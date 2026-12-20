namespace OpenWigi.Sdk;

/// <summary>Tamanho em pixels.</summary>
public readonly record struct PixelSize(int Width, int Height)
{
    public override string ToString() => $"{Width}x{Height}";
}

/// <summary>Retângulo em pixels, relativo ao canto superior esquerdo do widget.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static PixelRect FromSize(PixelSize size) => new(0, 0, size.Width, size.Height);

    public bool Contains(int x, int y) => x >= X && y >= Y && x < Right && y < Bottom;

    public bool Contains(PixelRect other) =>
        other.X >= X && other.Y >= Y && other.Right <= Right && other.Bottom <= Bottom;

    /// <summary>Menor retângulo que cobre os dois (vazio não conta).</summary>
    public PixelRect Union(PixelRect other)
    {
        if (IsEmpty)
            return other;
        if (other.IsEmpty)
            return this;
        var x = Math.Min(X, other.X);
        var y = Math.Min(Y, other.Y);
        return new PixelRect(x, y, Math.Max(Right, other.Right) - x, Math.Max(Bottom, other.Bottom) - y);
    }
}

/// <summary>
/// A grade de uma tela: colunas e linhas de células dentro de <see cref="Screen"/>, com <see cref="Gap"/> px
/// entre elas e uma folga até a borda. Cada dispositivo tem a sua: a WigiDash usa <see cref="WigiDash"/>
/// (10x8 em 1016x592), uma janela no monitor ou um celular usam a que couber no tamanho deles (<see cref="Fit"/>).
/// </summary>
/// <remarks>
/// A largura útil (a tela menos as folgas e os espaços) é dividida entre as colunas em pixels inteiros, com a
/// sobra espalhada por igual; o mesmo vale para as linhas. Na WigiDash isso dá colunas de 97 px e linhas de
/// 69 e 70 px alternadas, os mesmos números de sempre. Plugin não deve contar com esses números: o tamanho
/// para desenhar é sempre o <see cref="IWidgetContext.PixelSize"/>.
/// </remarks>
public sealed class GridGeometry
{
    /// <summary>Maior número de colunas ou linhas de uma grade (e de um <see cref="WidgetSize"/>).</summary>
    public const int MaxCells = 32;

    /// <summary>Largura de célula que <see cref="Fit"/> procura: a da WigiDash.</summary>
    public const int DefaultCellWidth = 97;

    /// <summary>Altura de célula que <see cref="Fit"/> procura: a menor da WigiDash.</summary>
    public const int DefaultCellHeight = 69;

    /// <summary>A grade da WigiDash: 10x8 meias células em 1016x592, 4 px entre elas, folga de 5 px nas laterais e 4 px em cima e embaixo.</summary>
    public static GridGeometry WigiDash { get; } = new(new PixelSize(1016, 592), 10, 8, gap: 4, marginX: 5, marginY: 4);

    private readonly int _usableWidth;
    private readonly int _usableHeight;

    public GridGeometry(PixelSize screen, int columns, int rows, int gap = 4, int marginX = 5, int marginY = 4)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, MaxCells);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, MaxCells);
        ArgumentOutOfRangeException.ThrowIfNegative(gap);
        ArgumentOutOfRangeException.ThrowIfNegative(marginX);
        ArgumentOutOfRangeException.ThrowIfNegative(marginY);
        _usableWidth = screen.Width - 2 * marginX - (columns - 1) * gap;
        _usableHeight = screen.Height - 2 * marginY - (rows - 1) * gap;
        if (_usableWidth < columns || _usableHeight < rows)
            throw new ArgumentOutOfRangeException(nameof(screen), screen, $"Uma grade {columns}x{rows} não cabe em {screen}.");
        Screen = screen;
        Columns = columns;
        Rows = rows;
        Gap = gap;
        MarginX = marginX;
        MarginY = marginY;
    }

    /// <summary>
    /// A grade com o maior número de células de pelo menos <paramref name="cellWidth"/> x <paramref name="cellHeight"/>
    /// que cabe em <paramref name="screen"/> (no mínimo 1x1, no máximo <see cref="MaxCells"/>). As células crescem
    /// um pouco para a grade ocupar a tela inteira.
    /// </summary>
    public static GridGeometry Fit(PixelSize screen, int cellWidth = DefaultCellWidth, int cellHeight = DefaultCellHeight,
        int gap = 4, int margin = 4)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cellWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(cellHeight, 1);
        var columns = Math.Clamp((screen.Width - 2 * margin + gap) / (cellWidth + gap), 1, MaxCells);
        var rows = Math.Clamp((screen.Height - 2 * margin + gap) / (cellHeight + gap), 1, MaxCells);
        return new GridGeometry(screen, columns, rows, gap, margin, margin);
    }

    public PixelSize Screen { get; }
    public int Columns { get; }
    public int Rows { get; }

    /// <summary>Espaço fixo entre duas células vizinhas.</summary>
    public int Gap { get; }

    /// <summary>Folga entre a grade e as bordas esquerda e direita da tela.</summary>
    public int MarginX { get; }

    /// <summary>Folga entre a grade e as bordas de cima e de baixo da tela.</summary>
    public int MarginY { get; }

    /// <summary>Parte da tela coberta pelas células: a tela menos a folga das bordas.</summary>
    public PixelRect Area => new(MarginX, MarginY, Screen.Width - 2 * MarginX, Screen.Height - 2 * MarginY);

    /// <summary>O tamanho que ocupa a grade inteira.</summary>
    public WidgetSize FullScreen => new(Columns, Rows);

    /// <summary>X do começo da coluna, contando de 0.</summary>
    public int ColumnX(int column) => MarginX + Share(column, _usableWidth, Columns) + column * Gap;

    public int ColumnWidth(int column) => Share(column + 1, _usableWidth, Columns) - Share(column, _usableWidth, Columns);

    /// <summary>Y do começo da linha, contando de 0.</summary>
    public int RowY(int row) => MarginY + Share(row, _usableHeight, Rows) + row * Gap;

    public int RowHeight(int row) => Share(row + 1, _usableHeight, Rows) - Share(row, _usableHeight, Rows);

    /// <summary>Um widget de <paramref name="size"/> com canto em (coluna, linha) cabe na grade.</summary>
    public bool Fits(int column, int row, WidgetSize size) =>
        column >= 0 && row >= 0 && column + size.Columns <= Columns && row + size.Rows <= Rows;

    /// <summary>Retângulo na tela ocupado por um widget de <paramref name="size"/> com canto em (coluna, linha).</summary>
    public PixelRect CellBounds(int column, int row, WidgetSize size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(column + size.Columns, Columns, nameof(column));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(row + size.Rows, Rows, nameof(row));
        var x = ColumnX(column);
        var y = RowY(row);
        var lastColumn = column + size.Columns - 1;
        var lastRow = row + size.Rows - 1;
        return new PixelRect(x, y,
            ColumnX(lastColumn) + ColumnWidth(lastColumn) - x,
            RowY(lastRow) + RowHeight(lastRow) - y);
    }

    public override string ToString() => $"{Columns}x{Rows} em {Screen}";

    // Pixels das primeiras <index> partes quando <total> é dividido em <parts> partes inteiras.
    private static int Share(int index, int total, int parts) => (int)((long)index * total / parts);
}

/// <summary>
/// A grade da WigiDash (<see cref="GridGeometry.WigiDash"/>): 10 colunas por 8 linhas de meias células dentro
/// dos 1016x592, com 4 px entre elas e a mesma folga entre a grade e a borda da tela (5 px nas laterais, 4 px
/// no topo e no rodapé). As colunas têm 97 px. As linhas alternam 69 px (pares) e 70 px (ímpares), então um
/// widget com número par de linhas tem sempre a mesma altura em qualquer posição (2x2 meias células dão 198x143).
/// </summary>
/// <remarks>
/// Outros dispositivos têm outra grade. Plugin não deve contar com esses números: o tamanho para desenhar é
/// sempre o <see cref="IWidgetContext.PixelSize"/>. Os valores são <c>static readonly</c> de propósito: <c>const</c>
/// seria copiado para dentro do plugin na compilação.
/// </remarks>
public static class WidgetGrid
{
    public static readonly int Columns = GridGeometry.WigiDash.Columns;
    public static readonly int Rows = GridGeometry.WigiDash.Rows;

    /// <summary>Espaço fixo entre duas células vizinhas.</summary>
    public static readonly int Gap = GridGeometry.WigiDash.Gap;

    /// <summary>Folga entre a grade e as bordas esquerda e direita da tela.</summary>
    public static readonly int MarginX = GridGeometry.WigiDash.MarginX;

    /// <summary>Folga entre a grade e as bordas de cima e de baixo da tela.</summary>
    public static readonly int MarginY = GridGeometry.WigiDash.MarginY;

    public static readonly int ColumnWidth = GridGeometry.WigiDash.ColumnWidth(0);

    public static PixelSize Screen => GridGeometry.WigiDash.Screen;

    /// <summary>Parte da tela coberta pelas células: a tela menos a folga das bordas.</summary>
    public static PixelRect Area => GridGeometry.WigiDash.Area;

    /// <summary>X do começo da coluna, contando de 0.</summary>
    public static int ColumnX(int column) => GridGeometry.WigiDash.ColumnX(column);

    /// <summary>Y do começo da linha, contando de 0.</summary>
    public static int RowY(int row) => GridGeometry.WigiDash.RowY(row);

    /// <summary>Altura da linha: 69 nas pares, 70 nas ímpares.</summary>
    public static int RowHeight(int row) => GridGeometry.WigiDash.RowHeight(row);

    /// <summary>Retângulo na tela ocupado por um widget de <paramref name="size"/> com canto em (coluna, linha).</summary>
    public static PixelRect CellBounds(int column, int row, WidgetSize size) => GridGeometry.WigiDash.CellBounds(column, row, size);
}

/// <summary>
/// Tamanho de um widget em células da grade do dispositivo (1x1 até <see cref="GridGeometry.MaxCells"/>). Na WigiDash
/// são meias células da <see cref="WidgetGrid"/>, até 10x8.
/// </summary>
public readonly record struct WidgetSize
{
    public WidgetSize(int columns, int rows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, GridGeometry.MaxCells);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, GridGeometry.MaxCells);
        Columns = columns;
        Rows = rows;
    }

    public int Columns { get; }
    public int Rows { get; }

    /// <summary>
    /// Pixels que as células cobrem começando numa linha par, contando o espaço entre elas. Com número
    /// ímpar de linhas, começar numa linha ímpar dá 1 px a mais de altura. Não é o tamanho do quadro:
    /// desenhe em <see cref="IWidgetContext.PixelSize"/>, que já desconta a moldura da página.
    /// </summary>
    public PixelSize CellSpan
    {
        get
        {
            var grid = GridGeometry.WigiDash;
            if (grid.Fits(0, 0, this))
            {
                var bounds = grid.CellBounds(0, 0, this);
                return new PixelSize(bounds.Width, bounds.Height);
            }
            // Maior que a WigiDash: a mesma conta, colunas de 97 px e linhas de 69 e 70 px alternadas.
            return new PixelSize(Columns * 97 + (Columns - 1) * grid.Gap, Rows * 69 + Rows / 2 + (Rows - 1) * grid.Gap);
        }
    }

    /// <summary>Botão pequeno: uma meia célula (97x69).</summary>
    public static WidgetSize Mini { get; } = new(1, 1);
    /// <summary>O tile 1x1 da grade antiga 5x4 (198x143).</summary>
    public static WidgetSize Small { get; } = new(2, 2);
    public static WidgetSize Wide { get; } = new(4, 2);
    public static WidgetSize Large { get; } = new(4, 4);
    public static WidgetSize FullScreen { get; } = new(WidgetGrid.Columns, WidgetGrid.Rows);

    public override string ToString() => $"{Columns}x{Rows}";

    /// <summary>Lê "4x2" (o mesmo formato do <see cref="ToString"/>).</summary>
    public static WidgetSize Parse(string text)
    {
        var parts = text.Split('x', 'X');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var columns) || !int.TryParse(parts[1], out var rows))
            throw new FormatException($"Tamanho de widget inválido: '{text}'. Use colunas x linhas, ex.: 4x2.");
        return new WidgetSize(columns, rows);
    }
}

/// <summary>
/// Moldura dos tiles de uma página, escolhida pela pessoa no manager entre valores fixos. O host pinta
/// a moldura; o plugin só desenha a área de conteúdo (<see cref="IWidgetContext.PixelSize"/>), que é a
/// célula menos <see cref="Inset"/> de cada lado. Tela cheia não tem moldura.
/// </summary>
public sealed record TileFrame
{
    /// <summary>Respiro em volta de cada tile, além dos 4 px fixos da grade e da folga das bordas.</summary>
    public static IReadOnlyList<int> SpacingOptions { get; } = [0, 1, 2, 3];

    /// <summary>Larguras de borda possíveis.</summary>
    public static IReadOnlyList<int> BorderOptions { get; } = [0, 1, 2, 3, 4];

    /// <summary>Raio do canto de fora quando <see cref="Rounded"/>; o host reduz em tiles pequenos.</summary>
    public static readonly int CornerRadius = 12;

    /// <summary>Todas as folgas (<see cref="Inset"/>) que um widget pode receber, para testar o desenho.</summary>
    public static IReadOnlyList<int> InsetOptions { get; } =
        SpacingOptions.SelectMany(s => BorderOptions, (s, b) => s + b).Distinct().Order().ToArray();

    private readonly int _spacing;
    private readonly int _border;

    public int Spacing
    {
        get => _spacing;
        init => _spacing = SpacingOptions.Contains(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(Spacing), value, "Use um valor de TileFrame.SpacingOptions.");
    }

    public int Border
    {
        get => _border;
        init => _border = BorderOptions.Contains(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(Border), value, "Use um valor de TileFrame.BorderOptions.");
    }

    public bool Rounded { get; init; }
    public WidgetColor BorderColor { get; init; } = new(74, 74, 85);

    /// <summary>Cor do fundo da página: o que aparece entre os tiles e nos cantos arredondados.</summary>
    public WidgetColor Background { get; init; } = new(40, 36, 58);

    /// <summary>Quanto a área de conteúdo encolhe de cada lado.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int Inset => Spacing + Border;

    /// <summary>Área de conteúdo de uma célula de <paramref name="cell"/> pixels.</summary>
    public PixelSize ContentSize(PixelSize cell) => new(cell.Width - 2 * Inset, cell.Height - 2 * Inset);

    /// <summary>Área de conteúdo, na tela, de uma célula em <paramref name="cell"/>.</summary>
    public PixelRect ContentBounds(PixelRect cell) =>
        new(cell.X + Inset, cell.Y + Inset, cell.Width - 2 * Inset, cell.Height - 2 * Inset);

    /// <summary>Raio do canto de fora para um tile (célula menos o respiro) de <paramref name="tile"/> pixels.</summary>
    public int OuterRadius(PixelSize tile) =>
        Rounded ? Math.Min(CornerRadius, Math.Min(tile.Width, tile.Height) / 4) : 0;

    /// <summary>
    /// Padrão das páginas, igual ao visual de antes da moldura: tiles colados na grade, fundo preto e
    /// cantos arredondados. O conteúdo ocupa a célula inteira (folga 0).
    /// </summary>
    public static TileFrame Default { get; } = new() { Spacing = 0, Border = 0, Rounded = true, Background = new(0, 0, 0) };

    /// <summary>Moldura completa sugerida: 3 px de respiro, borda de 2 px, cantos arredondados e fundo roxo escuro.</summary>
    public static TileFrame Framed { get; } = new() { Spacing = 3, Border = 2, Rounded = true };

    /// <summary>Sem moldura: tiles colados na grade, fundo preto (o visual da grade antiga sem cantos).</summary>
    public static TileFrame None { get; } = new() { Spacing = 0, Border = 0, Rounded = false, Background = new(0, 0, 0) };
}

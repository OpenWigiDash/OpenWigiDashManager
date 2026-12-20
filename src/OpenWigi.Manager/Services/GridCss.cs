using System.Globalization;
using OpenWigi.Sdk;

namespace OpenWigi.Manager.Services;

/// <summary>
/// A grade CSS (.owd-grid) nas proporções da tela de um dispositivo: margens, células e espaços em pixels do aparelho,
/// como o app.css faz para a WigiDash. As células começam na linha e na coluna 2.
/// </summary>
public static class GridCss
{
    public static string Style(GridGeometry g)
    {
        var cellWidth = (g.Screen.Width - 2.0 * g.MarginX - (g.Columns - 1) * g.Gap) / g.Columns;
        var cellHeight = (g.Screen.Height - 2.0 * g.MarginY - (g.Rows - 1) * g.Gap) / g.Rows;
        return $"grid-template-columns: {N(g.MarginX - g.Gap)}fr repeat({g.Columns}, {N(cellWidth)}fr) {N(g.MarginX - g.Gap)}fr; " +
            $"grid-template-rows: {N(g.MarginY - g.Gap)}fr repeat({g.Rows}, {N(cellHeight)}fr) {N(g.MarginY - g.Gap)}fr; " +
            $"gap: {N(g.Gap * 100.0 / g.Screen.Height)}% {N(g.Gap * 100.0 / g.Screen.Width)}%; " +
            $"aspect-ratio: {g.Screen.Width} / {g.Screen.Height}; --owd-px: calc(100cqw / {g.Screen.Width});";
    }

    /// <summary>
    /// A proporção da tela do dispositivo, para o editor caber o Canvas inteiro na altura livre (o celular em pé fica
    /// estreito e alto; a WigiDash, larga). Sem isso a largura era a da WigiDash e um Canvas em pé crescia e rolava.
    /// </summary>
    public static string AspectStyle(GridGeometry g) =>
        $"--owd-aspect: {g.Screen.Width} / {g.Screen.Height}; --owd-screen-w: {g.Screen.Width};";

    // A caixa da miniatura é 162 x 94 (ou menor em janela baixa, na mesma faixa): tela mais larga que isso enche a
    // largura, mais alta enche a altura.
    private const double ThumbBoxAspect = 162.0 / 94;

    /// <summary>Lado de célula (em pixels do aparelho) abaixo do qual o toque e o texto ficam difíceis.</summary>
    public const double SmallCell = 56;

    /// <summary>A célula da grade em pixels do aparelho (sem o espaço entre elas).</summary>
    public static (double Width, double Height) CellSize(GridGeometry g) =>
        ((g.Screen.Width - 2.0 * g.MarginX - (g.Columns - 1) * g.Gap) / g.Columns,
         (g.Screen.Height - 2.0 * g.MarginY - (g.Rows - 1) * g.Gap) / g.Rows);

    /// <summary>A miniatura da página: só colunas e linhas iguais.</summary>
    public static string ThumbStyle(GridGeometry g) =>
        $"grid-template-columns: 0 repeat({g.Columns}, 1fr) 0; grid-template-rows: 0 repeat({g.Rows}, 1fr) 0; " +
        $"aspect-ratio: {g.Screen.Width} / {g.Screen.Height}; --owd-px: calc(100cqw / {g.Screen.Width}); " +
        ((double)g.Screen.Width / g.Screen.Height >= ThumbBoxAspect
            ? "width: 100%; height: auto; max-height: 100%;"
            : "height: 100%; width: auto; max-width: 100%;");

    private static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

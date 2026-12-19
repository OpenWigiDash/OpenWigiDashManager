using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace OpenWigi.Manager.Tray;

/// <summary>
/// O sino de "há atualização" no ícone da bandeja: desenhado por cima do ícone do estado, no canto de cima à direita,
/// com um recorte transparente em volta (como o ponto de estado embaixo). Coordenadas no grid de 16 do ícone.
/// </summary>
internal static class TrayBell
{
    // Azul do destaque do Windows 11: claro na barra escura, escuro na clara.
    private static readonly Color OnDark = Color.FromArgb(0x4C, 0xC2, 0xFF);
    private static readonly Color OnLight = Color.FromArgb(0x00, 0x5F, 0xB8);

    public static Icon Draw(Icon baseIcon, Size size, bool lightTaskbar)
    {
        using var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawIcon(baseIcon, new Rectangle(Point.Empty, size));
            var scale = size.Width / 16f;
            g.ScaleTransform(scale, scale);

            // Recorte: apaga o que estava atrás do sino.
            g.CompositingMode = CompositingMode.SourceCopy;
            using (var clear = new SolidBrush(Color.Transparent))
                g.FillEllipse(clear, 12.6f - 4.2f, 3.6f - 4.2f, 8.4f, 8.4f);
            g.CompositingMode = CompositingMode.SourceOver;

            using var path = new GraphicsPath();
            path.StartFigure();
            path.AddLine(10.5f, 3.2f, 10.2f, 5.7f);
            path.AddLine(10.2f, 5.7f, 9.6f, 6.3f);
            path.AddLine(9.6f, 6.3f, 15.6f, 6.3f);
            path.AddLine(15.6f, 6.3f, 15.0f, 5.7f);
            path.AddLine(15.0f, 5.7f, 14.7f, 3.2f);
            path.AddArc(10.5f, 1.1f, 4.2f, 4.2f, 0, -180);
            path.CloseFigure();
            path.AddEllipse(11.8f, 6.25f, 1.6f, 1.3f);
            using var fill = new SolidBrush(lightTaskbar ? OnLight : OnDark);
            g.FillPath(fill, path);
        }
        var handle = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}

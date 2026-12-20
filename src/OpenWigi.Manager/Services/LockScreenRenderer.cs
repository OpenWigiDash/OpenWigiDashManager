using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using OpenWigi.Sdk;

namespace OpenWigi.Manager.Services;

/// <summary>
/// A tela de bloqueio dos aparelhos na rede (navegador e OpenWigiDash Viewer), no espírito da tela do serviço na
/// WigiDash: o logo do OpenWigiDash, relógio, data e o cadeado com "PC bloqueado". Sai em RGB565 (little-endian), do tamanho da tela do aparelho.
/// </summary>
public static class LockScreenRenderer
{
    private static readonly Color Background = Color.FromArgb(0x0E, 0x0F, 0x13);
    private static readonly Color Dim = Color.FromArgb(0x8D, 0x90, 0x9C);

    // O logo embutido para a página do navegador (openwigidash-256.png); null se faltar, e a tela sai sem ele.
    private static readonly Lazy<Image?> Logo = new(() =>
    {
        using var stream = typeof(LockScreenRenderer).Assembly.GetManifestResourceStream("OpenWigi.Manager.Web.openwigidash-256.png");
        if (stream is null)
            return null;
        using var image = Image.FromStream(stream);
        return new Bitmap(image);
    });

    public static byte[] Render(PixelSize size, DateTime now)
    {
        var (w, h) = (size.Width, size.Height);
        using var bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Background);

            var unit = Math.Min(w, h * 1.7f);
            using var clockFont = new Font("Segoe UI", Math.Max(12, unit / 6.5f), FontStyle.Bold, GraphicsUnit.Pixel);
            using var dateFont = new Font("Segoe UI", Math.Max(9, unit / 26f), FontStyle.Regular, GraphicsUnit.Pixel);
            using var lockFont = new Font("Segoe UI", Math.Max(9, unit / 28f), FontStyle.Regular, GraphicsUnit.Pixel);
            var culture = CultureInfo.GetCultureInfo("pt-BR");
            var time = now.ToString("HH:mm", culture);
            var date = culture.TextInfo.ToTitleCase(now.ToString("dddd, d 'de' MMMM", culture));

            var clockSize = g.MeasureString(time, clockFont);
            var dateSize = g.MeasureString(date, dateFont);
            const string text = "PC bloqueado";
            var textSize = g.MeasureString(text, lockFont);
            // O logo em cima do relógio, menor numa tela baixa (deitada) para tudo caber.
            var logo = Logo.Value;
            var logoSize = logo is null ? 0 : Math.Min(unit / 4.5f, h * 0.22f);
            var logoGap = logoSize * 0.15f;
            var total = logoSize + logoGap + clockSize.Height + dateSize.Height + textSize.Height * 1.8f;
            var y = (h - total) / 2;
            if (logo is not null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(logo, (w - logoSize) / 2, y, logoSize, logoSize);
                y += logoSize + logoGap;
            }

            using (var white = new SolidBrush(Color.White))
                g.DrawString(time, clockFont, white, (w - clockSize.Width) / 2, y);
            y += clockSize.Height * 0.95f;
            using (var dim = new SolidBrush(Dim))
            {
                g.DrawString(date, dateFont, dim, (w - dateSize.Width) / 2, y);
                y += dateSize.Height + textSize.Height * 0.8f;
                var icon = textSize.Height * 0.8f;
                var x = (w - (icon * 0.8f + textSize.Width)) / 2;
                DrawLock(g, x, y + textSize.Height * 0.12f, icon, Dim);
                g.DrawString(text, lockFont, dim, x + icon * 0.8f, y);
            }
        }
        return ToRgb565(bitmap);
    }

    // Cadeado simples: arco em cima, corpo arredondado embaixo.
    private static void DrawLock(Graphics g, float x, float y, float s, Color color)
    {
        using var pen = new Pen(color, Math.Max(1.5f, s / 9));
        g.DrawArc(pen, x + s * 0.15f, y, s * 0.4f, s * 0.5f, 180, 180);
        g.DrawLine(pen, x + s * 0.15f, y + s * 0.25f, x + s * 0.15f, y + s * 0.42f);
        g.DrawLine(pen, x + s * 0.55f, y + s * 0.25f, x + s * 0.55f, y + s * 0.42f);
        using var brush = new SolidBrush(color);
        using var body = new GraphicsPath();
        var r = s * 0.08f;
        var (bx, by, bw, bh) = (x, y + s * 0.42f, s * 0.7f, s * 0.5f);
        body.AddArc(bx, by, r * 2, r * 2, 180, 90);
        body.AddArc(bx + bw - r * 2, by, r * 2, r * 2, 270, 90);
        body.AddArc(bx + bw - r * 2, by + bh - r * 2, r * 2, r * 2, 0, 90);
        body.AddArc(bx, by + bh - r * 2, r * 2, r * 2, 90, 90);
        body.CloseFigure();
        g.FillPath(brush, body);
    }

    private static byte[] ToRgb565(Bitmap bitmap)
    {
        var (w, h) = (bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bgra = new byte[data.Stride * h];
            Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
            var output = new byte[w * h * 2];
            for (var row = 0; row < h; row++)
            {
                for (var col = 0; col < w; col++)
                {
                    var i = row * data.Stride + col * 4;
                    var pixel = (ushort)(((bgra[i + 2] & 0xF8) << 8) | ((bgra[i + 1] & 0xFC) << 3) | (bgra[i] >> 3));
                    var o = (row * w + col) * 2;
                    output[o] = (byte)pixel;
                    output[o + 1] = (byte)(pixel >> 8);
                }
            }
            return output;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}

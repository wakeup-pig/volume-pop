using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VolumePop;

/// <summary>
/// Cheap 9-slice drop shadow for the main card. A blurred DropShadowEffect over the whole card had
/// to be re-blurred on every frame while the window height animated, which made page switches
/// stutter; this stretches a cached soft-shadow bitmap instead (9 fixed / stretched pieces).
/// </summary>
public sealed class NineSliceShadow : FrameworkElement
{
    private const double Src = 128;
    private const double Slice = 40;
    private const double Pad = 24;           // native-like two-layer shadow baked into shadow9.png
    private const double CardMarginX = 24;   // matches Card.Margin in MainWindow.xaml
    private const double CardMarginTop = 24;
    private const double CardMarginBottom = 12;

    private static readonly BitmapSource?[,]? Pieces = Load();

    public NineSliceShadow()
    {
        IsHitTestVisible = false;
    }

    private static BitmapSource?[,]? Load()
    {
        try
        {
            var bmp = new BitmapImage(new Uri("pack://application:,,,/Assets/shadow9.png", UriKind.Absolute));
            bmp.Freeze();
            double[] cuts = { 0, Slice, Src - Slice, Src };
            var pieces = new BitmapSource?[3, 3];
            for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
            {
                var crop = new CroppedBitmap(bmp,
                    new Int32Rect((int)cuts[c], (int)cuts[r], (int)(cuts[c + 1] - cuts[c]), (int)(cuts[r + 1] - cuts[r])));
                crop.Freeze();
                pieces[r, c] = crop;
            }
            return pieces;
        }
        catch { return null; }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var pieces = Pieces;
        if (pieces == null) return;
        double w = ActualWidth, h = ActualHeight;
        if (w < 4 || h < 4) return;

        double cardX = CardMarginX, cardY = CardMarginTop;
        double cardW = w - CardMarginX * 2, cardH = h - CardMarginTop - CardMarginBottom;
        if (cardW <= 0 || cardH <= 0) return;

        double tx = cardX - Pad, ty = cardY - Pad;
        double tw = cardW + Pad * 2, th = cardH + Pad * 2;
        double[] xs = { tx, tx + Slice, tx + tw - Slice, tx + tw };
        double[] ys = { ty, ty + Slice, ty + th - Slice, ty + th };

        for (int r = 0; r < 3; r++)
        for (int c = 0; c < 3; c++)
        {
            var piece = pieces[r, c];
            if (piece == null) continue;
            double x0 = xs[c], x1 = xs[c + 1], y0 = ys[r], y1 = ys[r + 1];
            if (x1 <= x0 || y1 <= y0) continue;
            dc.DrawImage(piece, new Rect(x0, y0, x1 - x0, y1 - y0));
        }
    }
}

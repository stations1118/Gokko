using System.Drawing;

namespace Gokko.Client;

/// <summary>
/// 新しいモニターを表示しているときの、ウィンドウの縦横比（660:480）を保つ計算。画面に依存しない（Gokko.Tests の AspectResizeCheck.cs で確かめる）。
/// </summary>
internal static class AspectResize
{
    public const int BaseWidth = 660, BaseHeight = 480;

    /// <summary>クライアント領域の最小の幅（30%）。高さは <see cref="HeightFor"/> で 144。</summary>
    public const int MinClientWidth = 198;

    public static int HeightFor(int width) => (int)Math.Round(width * (double)BaseHeight / BaseWidth);

    /// <summary>
    /// WM_SIZING の矩形を、比を保った矩形にする。
    /// edge は WM_SIZING の端の番号（1 左 2 右 3 上 4 左上 5 右上 6 下 7 左下 8 右下）、frame は縁の分（ウィンドウとクライアント領域の差）。
    /// つかんだ側と反対の端・角は動かさない。左右の端では上端を、上下の端では左端を固定する。
    /// </summary>
    public static Rectangle Apply(Rectangle r, int edge, Size frame, int minClientWidth = MinClientWidth)
    {
        const double a = (double)BaseHeight / BaseWidth;
        double w = r.Width - frame.Width, h = r.Height - frame.Height;
        var target = edge switch
        {
            1 or 2 => w,
            3 or 6 => h / a,
            // 角は、(幅, 高さ) を比の直線へ射影する。幅と高さのどちらか一方に切り替える方法は、ドラッグ中にちらつく
            _ => (w + a * h) / (1 + a * a)
        };
        var width = Math.Max(minClientWidth, (int)Math.Round(target));
        var size = new Size(width + frame.Width, HeightFor(width) + frame.Height);
        var x = edge is 1 or 4 or 7 ? r.Right - size.Width : r.Left;
        var y = edge is 3 or 4 or 5 ? r.Bottom - size.Height : r.Top;
        return new Rectangle(new Point(x, y), size);
    }
}

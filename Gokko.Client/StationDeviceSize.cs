using System.Drawing;

namespace Gokko.Client;

/// <summary>非常停止ボタン・トランシーバーのウィンドウの、拡大率と大きさの計算。画面に依存しない（Gokko.Tests の StationDeviceSizeCheck.cs で確かめる）。</summary>
internal static class StationDeviceSize
{
    public const double MinZoom = 0.5, MaxZoom = 2.0;

    /// <summary>拡大率を掛けた絵の大きさ。</summary>
    public static Size Picture(Size at100, double zoom) => new((int)Math.Round(at100.Width * zoom), (int)Math.Round(at100.Height * zoom));

    /// <summary>画面の作業領域に収まる拡大率にする。frame は、ウィンドウのうち絵以外の分。</summary>
    public static double Limit(double zoom, Size at100, Size frame, Size area)
    {
        var max = Math.Min((area.Width - frame.Width) / (double)at100.Width, (area.Height - frame.Height) / (double)at100.Height);
        return Math.Clamp(Math.Min(Math.Round(zoom, 2), Math.Floor(max * 100) / 100), MinZoom, MaxZoom);
    }

    /// <summary>端・角を (dx, dy) 動かしたときの拡大率。edge は WM_SIZING の端の番号（1 左 2 右 3 上 4 左上 5 右上 6 下 7 左下 8 右下）。</summary>
    public static double Drag(double from, Size at100, int edge, int dx, int dy)
    {
        double w = edge is 1 or 4 or 7 ? -dx : dx, h = edge is 3 or 4 or 5 ? -dy : dy;
        return from + edge switch
        {
            1 or 2 => w / at100.Width,
            3 or 6 => h / at100.Height,
            _ => (w * at100.Width + h * at100.Height) / ((double)at100.Width * at100.Width + (double)at100.Height * at100.Height) // 対角線へ射影する
        };
    }

    /// <summary>作業領域の中に収まる位置。上端は必ず中に入れ、左右と下は edge まで外に出てよい。</summary>
    public static Point KeepInside(Rectangle window, Rectangle area, int edge) => new(
        Math.Max(area.Left - edge, Math.Min(window.Left, area.Right + edge - window.Width)),
        Math.Max(area.Top, Math.Min(window.Top, area.Bottom + edge - window.Height)));

    /// <summary>大きさを変えたウィンドウの矩形。つかんだ側と反対の端・角は動かさない。</summary>
    public static Rectangle Anchor(Rectangle old, int edge, Size size) => new(
        edge is 1 or 4 or 7 ? old.Right - size.Width : old.Left,
        edge is 3 or 4 or 5 ? old.Bottom - size.Height : old.Top, size.Width, size.Height);
}

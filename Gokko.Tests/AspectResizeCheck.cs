using System.Drawing;
using Gokko.Client;

namespace Gokko.Tests;

/// <summary>ウィンドウの縦横比を保つ計算（AspectResize.cs）。--data で見る。</summary>
public static class AspectResizeCheck
{
    public static int Run()
    {
        var bad = new List<string>();
        var start = new Rectangle(100, 80, 660, 480);
        foreach (var frame in new[] { Size.Empty, new Size(16, 39) })
        for (var edge = 1; edge <= 8; edge++)
        foreach (var (dx, dy) in new[] { (137, 91), (-201, -133), (-2000, -2000), (90, -60), (-60, 90), (1, 1) })
        {
            // dx・dy は外向きを正にして、つかんだ端だけを動かす
            var (left, right) = (edge is 1 or 4 or 7, edge is 2 or 5 or 8);
            var (top, bottom) = (edge is 3 or 4 or 5, edge is 6 or 7 or 8);
            var s = new Rectangle(start.Location, start.Size + frame);
            var input = Rectangle.FromLTRB(s.Left - (left ? dx : 0), s.Top - (top ? dy : 0), s.Right + (right ? dx : 0), s.Bottom + (bottom ? dy : 0));
            var r = AspectResize.Apply(input, edge, frame);
            var w = r.Width - frame.Width;
            var h = r.Height - frame.Height;
            var at = $"端 {edge}、移動 ({dx},{dy})、縁 {frame.Width}x{frame.Height}: {r}";
            void Need(bool ok, string what) { if (!ok) bad.Add($"{what}（{at}）"); }

            Need(Math.Abs(h - w * 480.0 / 660) <= 1, "比が違う");
            Need(w >= 198 && h >= 144, "最小サイズより小さい");
            Need(left ? r.Right == input.Right : r.Left == input.Left, "左右の固定する端が動いた");
            Need(top ? r.Bottom == input.Bottom : r.Top == input.Top, "上下の固定する端が動いた");
            Need(AspectResize.Apply(r, edge, frame) == r, "同じ矩形を2回通すと値が変わる");
            if (dx == -2000) Need(w == 198 && h == 144, "最小サイズにならない");
            if (edge is 1 or 2) Need(w == Math.Max(198, input.Width - frame.Width), "幅から決めていない");
            if (edge is 3 or 6) Need(h == Math.Max(144, input.Height - frame.Height), "高さから決めていない");
        }

        // 角は、どの大きさでも2回目で値が変わらない
        for (var w = 198; w <= 1400; w += 7)
        for (var h = 144; h <= 1100; h += 5)
        {
            var once = AspectResize.Apply(new Rectangle(0, 0, w, h), 8, Size.Empty);
            if (AspectResize.Apply(once, 8, Size.Empty) != once) bad.Add($"角で値が安定しない: {w}x{h}");
        }

        Console.WriteLine($"ウィンドウの縦横比: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad.Take(20)) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }
}

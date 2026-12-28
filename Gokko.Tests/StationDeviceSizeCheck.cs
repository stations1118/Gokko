using System.Drawing;
using Gokko.Client;

namespace Gokko.Tests;

/// <summary>非常停止ボタン・トランシーバーのウィンドウの大きさの計算（StationDeviceSize.cs）。--data で見る。</summary>
public static class StationDeviceSizeCheck
{
    public static int Run()
    {
        var bad = new List<string>();
        void Need(bool ok, string text) { if (!ok) bad.Add(text); }

        var frame = new Size(36, 90);
        foreach (var at100 in new[] { new Size(233, 500), new Size(216, 606) })
        {
            for (var z = StationDeviceSize.MinZoom; z <= StationDeviceSize.MaxZoom; z += 0.01)
            {
                var p = StationDeviceSize.Picture(at100, z);
                Need(Math.Abs(p.Height - p.Width * (double)at100.Height / at100.Width) <= 2, $"縦横比がくずれる: {at100} {z:0.00}");
            }

            for (var edge = 1; edge <= 8; edge++)
            {
                var (sx, sy) = (edge is 1 or 4 or 7 ? -1 : 1, edge is 3 or 4 or 5 ? -1 : 1);
                Need(StationDeviceSize.Drag(1, at100, edge, 0, 0) == 1, $"動かしていないのに拡大率が変わる: 端 {edge}");
                Need(Math.Abs(StationDeviceSize.Drag(1, at100, edge, sx * at100.Width / 2, sy * at100.Height / 2) - 1.5) < 0.01, $"外へ広げた分だけ大きくならない: 端 {edge}");
                var old = new Rectangle(100, 200, 300, 600);
                var r = StationDeviceSize.Anchor(old, edge, new Size(200, 400));
                Need(r.Size == new Size(200, 400) && (sx < 0 ? r.Right == old.Right : r.Left == old.Left) && (sy < 0 ? r.Bottom == old.Bottom : r.Top == old.Top), $"反対の端が動く: 端 {edge}");
            }

            var area = new Size(1920, 1040);
            var limit = StationDeviceSize.Limit(2, at100, frame, area);
            Need(limit is > 1 and < 2 && StationDeviceSize.Picture(at100, limit).Height + frame.Height <= area.Height, $"作業領域からはみ出す: {at100}");
            Need(StationDeviceSize.Limit(0.1, at100, frame, area) == StationDeviceSize.MinZoom, "最小より小さくなる");
            Need(StationDeviceSize.Limit(1, at100, frame, new Size(100, 100)) == StationDeviceSize.MinZoom, "狭い画面で最小にならない");
            Need(StationDeviceSize.Limit(9, at100, frame, new Size(9999, 9999)) == StationDeviceSize.MaxZoom, "最大より大きくなる");
        }

        Need(StationDeviceSize.Limit(2, new Size(233, 500), frame, new Size(400, 2000)) == 1.56, "幅で制限されない");
        var screen = new Rectangle(0, 0, 1920, 1040);
        Point Keep(int x, int y) => StationDeviceSize.KeepInside(new Rectangle(x, y, 300, 700), screen, 8);
        Need(Keep(100, 700) == new Point(100, 348) && Keep(1900, 50) == new Point(1628, 50) && Keep(-200, -50) == new Point(-8, 0), "画面の外に残る");
        Need(Keep(-8, 100) == new Point(-8, 100) && Keep(1628, 348) == new Point(1628, 348), "端に寄せた位置が動く");

        foreach (var b in bad) Console.WriteLine("  NG " + b);
        Console.WriteLine(bad.Count == 0 ? "駅係員のウィンドウの大きさ: 合格" : $"駅係員のウィンドウの大きさ: 不合格 {bad.Count}件");
        return bad.Count == 0 ? 0 : 1;
    }
}

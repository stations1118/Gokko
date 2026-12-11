using System.Drawing.Drawing2D;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 駅係員の放送範囲の切り替え盤。黒い盤に、縦に2つ積んだスイッチと、「スイッチ位置」の銘板（F1〜F4）、いまの放送範囲を描く。
/// ・スイッチ: 上が赤・下が黒の地の上を、つまみが上下に滑る。つまみが下なら地の赤が見えて「赤」、上なら赤が隠れて「黒」
/// ・F1＝赤赤、F2＝黒赤、F3＝赤黒、F4＝黒黒（上が上のスイッチ、下が下のスイッチ）
/// ・大きさは駅によらず固定（いちばん長い銘板「コンコース」「数字＋番のりば」が入る大きさ）
/// </summary>
public sealed class StationSwitchPanel : Control
{
    private static readonly Color Plate = Color.FromArgb(38, 40, 42);
    private static readonly Color Housing = Color.FromArgb(46, 48, 50);
    private static readonly Color Lever = Color.FromArgb(74, 76, 78);
    private static readonly Color LeverEdge = Color.FromArgb(26, 26, 26);
    private static readonly Color LeverLine = Color.FromArgb(42, 42, 42);
    private static readonly Color Red = Color.FromArgb(230, 51, 51);
    private static readonly Color LabelBack = Color.FromArgb(244, 242, 234);
    private static readonly Color LabelInk = Color.FromArgb(34, 34, 34);
    private static readonly Color MarkRed = Color.FromArgb(210, 34, 34);
    private static readonly Color MarkBlack = Color.FromArgb(17, 17, 17);

    private const int SwitchW = 36, SwitchH = 66, SwitchGap = 10, RedTop = 4, RedH = 12, LeverH = 42;
    private const int LegendW = 140, LegendH = 186, ColW = 31, NameRowH = 92;
    private const int TargetW = 120;

    private readonly Rectangle[] _switches = new Rectangle[2];
    private IReadOnlyList<StationTargetInfo> _targets = [];
    private int _target;

    /// <summary>スイッチを動かした（新しい位置 0〜3）。</summary>
    public event Action<int>? TargetChanged;

    public StationSwitchPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Size = new Size(16 + SwitchW + 18 + LegendW + 18 + TargetW + 16, LegendH + 24);
        Cursor = Cursors.Default;
    }

    /// <summary>銘板（駅ごと。F1〜F4 の4つ）。</summary>
    public IReadOnlyList<StationTargetInfo> Targets
    {
        get => _targets;
        set
        {
            _targets = value;
            Invalidate();
        }
    }

    /// <summary>いまの放送範囲（0〜3 が F1〜F4）。</summary>
    public int Target
    {
        get => _target;
        set
        {
            value = Math.Clamp(value, 0, 3);
            if (_target == value) return;
            _target = value;
            Invalidate();
        }
    }

    /// <summary>位置 → 上・下のスイッチが黒か（F1＝赤赤、F2＝黒赤、F3＝赤黒、F4＝黒黒）。</summary>
    private static bool IsBlack(int target, int sw) => ((target >> sw) & 1) == 1;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        for (var i = 0; i < 2; i++)
        {
            if (!_switches[i].Contains(e.Location)) continue;
            Target = _target ^ (1 << i);
            TargetChanged?.Invoke(_target);
            return;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var over = _switches.Any(r => r.Contains(e.Location));
        Cursor = over ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(Parent?.BackColor ?? SystemColors.Control);
        using (var plate = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 8))
        using (var brush = new SolidBrush(Plate))
            g.FillPath(brush, plate);

        // 中ほどにそろえる
        var contentW = SwitchW + 18 + LegendW + 18 + TargetW;
        var x0 = (Width - contentW) / 2;
        var cy = Height / 2;

        // ---- スイッチ ----
        var swTotal = SwitchH * 2 + SwitchGap;
        for (var i = 0; i < 2; i++)
        {
            var r = new Rectangle(x0, cy - swTotal / 2 + i * (SwitchH + SwitchGap), SwitchW, SwitchH);
            _switches[i] = r;
            DrawSwitch(g, r, IsBlack(_target, i));
        }

        // ---- 銘板 ----
        var lx = x0 + SwitchW + 18;
        var legend = new Rectangle(lx, cy - LegendH / 2, LegendW, LegendH);
        using (var path = Rounded(legend, 3))
        using (var back = new SolidBrush(LabelBack))
            g.FillPath(back, path);
        using var ink = new SolidBrush(LabelInk);
        using var small = new Font("Yu Gothic UI", 8.5f);
        using var label = new Font("Yu Gothic UI", 9f);
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near };
        g.DrawString("スイッチ位置", label, ink, new RectangleF(legend.X, legend.Y + 4, legend.Width, 18), center);
        var colX = legend.X + (LegendW - ColW * 4) / 2;
        var y = legend.Y + 24;
        for (var c = 0; c < 4; c++)
        {
            var colRect = new RectangleF(colX + c * ColW, y, ColW, 16);
            g.DrawString($"F{c + 1}", small, ink, colRect, center);
            for (var row = 0; row < 2; row++)
            {
                var m = new Rectangle((int)(colRect.X + (ColW - 14) / 2f), y + 18 + row * 19, 14, 14);
                using var black = new SolidBrush(MarkBlack);
                g.FillRectangle(black, m);
                if (!IsBlack(c, row))
                {
                    using var red = new SolidBrush(MarkRed);
                    g.FillRectangle(red, m.X, m.Y, m.Width, m.Height / 2);
                }
            }

            var t = c < _targets.Count ? _targets[c] : null;
            var ny = y + 18 + 2 * 19 + 4;
            if (t == null) continue;
            if (t.Number.Length > 0)
            {
                g.DrawString(t.Number, small, ink, new RectangleF(colRect.X - 4, ny, ColW + 8, 16), center);
                ny += 16;
            }
            // 縦書き: 1文字ずつ下へ
            foreach (var ch in t.Text)
            {
                var s = ch.ToString();
                var h = (ch == 'ー' ? 13 : 14);
                if (ch == 'ー')
                {
                    // 長音は縦棒に
                    using var pen = new Pen(LabelInk, 1.2f);
                    var mx = colRect.X + ColW / 2f;
                    g.DrawLine(pen, mx, ny + 2, mx, ny + h - 2);
                }
                else g.DrawString(s, label, ink, new RectangleF(colRect.X - 4, ny - 1, ColW + 8, 16), center);
                ny += h;
            }
        }

        // ---- いまの放送範囲 ----
        var tx = lx + LegendW + 18;
        using var muted = new SolidBrush(Color.FromArgb(200, 200, 200));
        using var white = new SolidBrush(Color.White);
        using var big = new Font("Yu Gothic UI", 13f, FontStyle.Bold);
        g.DrawString("放送範囲", label, muted, new RectangleF(tx, cy - 26, TargetW, 18), center);
        var name = _target < _targets.Count ? _targets[_target].Name : "";
        g.DrawString(name.Length > 0 ? name : "―", big, white, new RectangleF(tx, cy - 4, TargetW, 28), center);
    }

    private static void DrawSwitch(Graphics g, Rectangle r, bool black)
    {
        using (var housing = new SolidBrush(Housing))
        using (var edge = new Pen(Color.FromArgb(17, 17, 17)))
        {
            g.FillRectangle(housing, r);
            g.DrawRectangle(edge, r);
        }

        using (var red = new SolidBrush(Red))
            g.FillRectangle(red, r.X + 4, r.Y + RedTop, r.Width - 8, RedH);

        // つまみ: 黒なら上（赤を隠す）、赤なら下（赤が見える）
        var top = black ? r.Y + 3 : r.Bottom - 3 - LeverH;
        var lever = new Rectangle(r.X + 3, top, r.Width - 6, LeverH);
        using (var lb = new SolidBrush(Lever))
        using (var le = new Pen(LeverEdge))
        {
            g.FillRectangle(lb, lever);
            g.DrawRectangle(le, lever);
        }

        using var line = new Pen(LeverLine);
        for (var i = 0; i < 4; i++)
        {
            var ly = lever.Y + 12 + i * 5;
            g.DrawLine(line, lever.X + 4, ly, lever.Right - 4, ly);
        }
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

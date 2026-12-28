using System.Drawing.Drawing2D;

namespace Gokko.Client;

/// <summary>
/// 駅の非常停止ボタン（黄色い箱に赤い丸ボタン）。誤って押さないように、1回目で保護カバーを開け、2回目で押す
/// （開けたままにすると閉じる）。発報中は点滅する。復帰は別のボタンで行う。
/// </summary>
internal sealed class StationEmergencyButton : Control
{
    private static readonly Color Body = Color.FromArgb(248, 208, 52), Edge = Color.FromArgb(193, 154, 20), Red = Color.FromArgb(198, 26, 32);
    private static readonly Color Navy = Color.FromArgb(62, 74, 90);
    private const int CoverOpenMs = 5000;

    private bool _active;
    private long _openedAt;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };

    /// <summary>押した（カバーを開けたあとの2回目）。</summary>
    public event Action? Pressed;

    /// <summary>発報中（点滅する）。</summary>
    public bool Active
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            _openedAt = 0;
            Invalidate();
        }
    }

    private bool CoverOpen => _openedAt != 0 && Environment.TickCount64 - _openedAt < CoverOpenMs;

    public StationEmergencyButton()
    {
        Size = new Size(160, 290);
        DoubleBuffered = true;
        Cursor = Cursors.Hand;
        TabStop = false;
        AccessibleName = "非常停止ボタン";
        AccessibleRole = AccessibleRole.PushButton;
        _timer.Tick += (_, _) =>
        {
            if (_openedAt != 0 && !CoverOpen) { _openedAt = 0; Invalidate(); }
            if (_active) Invalidate();
        };
        _timer.Start();
    }

    /// <summary>1回目はカバーを開け、2回目で押す（クリックとキーで同じ）。</summary>
    public void Operate()
    {
        if (!Enabled || _active) return;
        if (!CoverOpen) _openedAt = Environment.TickCount64;
        else
        {
            _openedAt = 0;
            Pressed?.Invoke();
        }

        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Right) { _openedAt = 0; Invalidate(); return; }
        if (e.Button == MouseButtons.Left) Operate();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e) => OnMouseClick(e); // 続けて2回押しても、2回分にする

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var blink = _active && Environment.TickCount64 % 500 < 250;
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var white = new SolidBrush(Color.White);
        using var dark = new SolidBrush(Color.FromArgb(30, 30, 30));
        using var red = new SolidBrush(Red);
        using var big = new Font("Yu Gothic UI", 10.5f, FontStyle.Bold);
        using var mid = new Font("Yu Gothic UI", 8f, FontStyle.Bold);
        using var small = new Font("Yu Gothic UI", 6.5f);

        using (var box = TransceiverPanel.Rounded(new Rectangle(1, 1, Width - 3, Height - 3), 14))
        using (var fill = new SolidBrush(Body))
        using (var edge = new Pen(Edge, 2))
        {
            g.FillPath(fill, box);
            g.DrawPath(edge, box);
        }

        // 銘板: 赤い STOP と「非常停止ボタン」
        var plate = new Rectangle(12, 14, Width - 24, 62);
        g.FillRectangle(white, plate);
        using (var frame = new Pen(Red, 2)) g.DrawRectangle(frame, plate);
        g.FillRectangle(red, plate.X + 4, plate.Y + 4, 48, plate.Height - 8);
        g.DrawString("STOP", big, white, new Rectangle(plate.X + 4, plate.Y + 4, 48, plate.Height - 8), center);
        g.DrawString("非常停止\nボタン", big, dark, new Rectangle(plate.X + 54, plate.Y, plate.Width - 54, plate.Height), center);

        var guide = new Rectangle(12, 82, Width - 24, 44);
        using (var navy = new SolidBrush(Navy)) g.FillRectangle(navy, guide);
        g.DrawString("緊急に電車を止める場合は、\nこのボタンを押してください。", small, white, guide, center);

        // 丸ボタン
        var cx = Width / 2;
        const int cy = 205;
        using (var ring = new SolidBrush(Color.FromArgb(236, 193, 30))) g.FillEllipse(ring, cx - 62, cy - 62, 124, 124);
        using (var edge = new Pen(Edge, 1.5f)) g.DrawEllipse(edge, cx - 62, cy - 62, 124, 124);
        using (var shade = new SolidBrush(Color.FromArgb(150, 20, 22))) g.FillEllipse(shade, cx - 38, cy - 36, 76, 76);
        using (var cap = new SolidBrush(blink ? Color.FromArgb(255, 120, 90) : Red)) g.FillEllipse(cap, cx - 36, cy - (_active ? 35 : 38), 72, 72);
        if (blink)
            using (var glow = new Pen(Color.FromArgb(255, 70, 40), 5)) g.DrawEllipse(glow, cx - 46, cy - 46, 92, 92);

        if (!_active)
        {
            // 保護カバー（閉じている間はボタンにかぶさる。開くと上にはね上がる）
            var cover = CoverOpen ? new Rectangle(cx - 52, 132, 104, 16) : new Rectangle(cx - 52, cy - 52, 104, 104);
            using var path = TransceiverPanel.Rounded(cover, 8);
            using var glass = new SolidBrush(Color.FromArgb(CoverOpen ? 130 : 70, 220, 240, 255));
            using var edge = new Pen(Color.FromArgb(170, 120, 140, 160), 1.5f);
            g.FillPath(glass, path);
            g.DrawPath(edge, path);
        }

        var state = _active ? "発報中" : CoverOpen ? "もう一度押すと発報" : "";
        if (state.Length > 0) g.DrawString(state, mid, red, new Rectangle(4, Height - 22, Width - 8, 18), center);
        if (!Enabled)
            using (var veil = new SolidBrush(Color.FromArgb(120, 246, 247, 249))) g.FillRectangle(veil, ClientRectangle);
    }
}

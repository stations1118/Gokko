using System.Drawing.Drawing2D;

namespace Gokko.Client;

/// <summary>
/// 駅の非常停止ボタンの絵。丸いボタンを押すと発報し、箱の下の端を押すと復帰する。
/// 発報中はランプの点灯と消灯の絵を交互に出し、ボタンを押している間は押し込んだ絵を下に重ねる。
/// </summary>
internal sealed class StationEmergencyButton : Control
{
    // 押せる所（もとの絵の座標）
    private const float ImageWidth = 483, ImageHeight = 1037, PushedTop = 528;
    private static readonly RectangleF RoundButton = new(132, 541, 222, 222);
    private static readonly RectangleF BottomEdge = new(0, 940, 483, 97);

    private readonly Bitmap _off = StationAssets.Image("station_emergency_off"), _on = StationAssets.Image("station_emergency_on"),
        _pushed = StationAssets.Image("station_emergency_button_pushed");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private bool _active, _down, _lit;

    /// <summary>丸いボタンを押した。</summary>
    public event Action? Pressed;

    /// <summary>下の端を押した（復帰）。</summary>
    public event Action? ResetPressed;

    /// <summary>発報中（点滅する）。</summary>
    public bool Active
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            Invalidate();
        }
    }

    public StationEmergencyButton()
    {
        Size = new Size(233, 500);
        DoubleBuffered = ResizeRedraw = true;
        TabStop = false;
        AccessibleName = "非常停止ボタン";
        AccessibleRole = AccessibleRole.PushButton;
        _timer.Tick += (_, _) =>
        {
            var lit = _active && Environment.TickCount64 % 1000 < 500;
            if (lit == _lit) return;
            _lit = lit;
            Invalidate();
        };
        _timer.Start();
    }

    /// <summary>丸いボタンを押し込む・離す（マウスとキーで同じ）。押し込んだときに操作音を鳴らして発報する。</summary>
    public void Push(bool down)
    {
        if (_down == down || down && !Enabled) return;
        _down = down;
        Invalidate();
        if (!down) return;
        StationAssets.Play("station_emergency_button_on");
        Pressed?.Invoke();
    }

    private PointF ToImage(Point p) => new(p.X * ImageWidth / Width, p.Y * ImageHeight / Height);

    private static bool OnRoundButton(PointF p)
    {
        var (dx, dy) = (p.X - (RoundButton.X + RoundButton.Width / 2), p.Y - (RoundButton.Y + RoundButton.Height / 2));
        return dx * dx + dy * dy <= RoundButton.Width * RoundButton.Width / 4;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Enabled || e.Button != MouseButtons.Left) return;
        var p = ToImage(e.Location);
        if (OnRoundButton(p)) Push(true);
        else if (BottomEdge.Contains(p))
        {
            StationAssets.Play("station_emergency_button_off");
            ResetPressed?.Invoke();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) Push(false);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        Push(false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = ToImage(e.Location);
        Cursor = OnRoundButton(p) || BottomEdge.Contains(p) ? Cursors.Hand : Cursors.Default;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _off.Dispose();
            _on.Dispose();
            _pushed.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality; // 縮めたときに、絵の端がずれたり薄くなったりしないように
        g.DrawImage(_lit ? _on : _off, ClientRectangle);
        // 押し込んだ絵は同じ幅で、下をそろえて重ねる
        if (_down)
        {
            var h = Height * _pushed.Height / ImageHeight;
            // 絵のある所（522行目から下）の上端は、拡大縮小すると白くにじむ。その近くはもとの絵と同じなので、少し下から重ねる
            var top = (int)Math.Ceiling(PushedTop * Height / ImageHeight);
            g.SetClip(new Rectangle(0, top, Width, Height - top));
            g.DrawImage(_pushed, new RectangleF(0, Height - h, Width, h));
            g.ResetClip();
        }

        if (!Enabled)
            using (var veil = new SolidBrush(Color.FromArgb(120, 246, 247, 249))) g.FillRectangle(veil, ClientRectangle);
    }
}

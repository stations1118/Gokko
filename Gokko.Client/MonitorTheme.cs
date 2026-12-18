namespace Gokko.Client;

/// <summary>
/// メイン画面の見た目（運転台のモニター風）。黒い画面に、白い枠の青いキー・青い見出しの帯・色のランプ。
/// 色と部品だけを持つ（動きは持たない）。
/// </summary>
internal static class Mon
{
    public static readonly Color Bezel = Color.FromArgb(58, 63, 70);     // 画面のまわりの枠
    public static readonly Color Screen = Color.Black;
    public static readonly Color Bar = Color.FromArgb(20, 40, 230);       // 見出しの帯
    public static readonly Color Key = Color.FromArgb(20, 40, 230);       // キーの地
    public static readonly Color KeyHover = Color.FromArgb(48, 70, 245);
    public static readonly Color KeyOff = Color.FromArgb(18, 24, 70);     // 押せないキー
    public static readonly Color KeyLit = Color.FromArgb(51, 255, 255);   // 選んでいるキー
    public static readonly Color KeyLitText = Color.FromArgb(0, 90, 200);
    public static readonly Color Line = Color.FromArgb(221, 221, 221);    // 白い枠
    public static readonly Color LineOff = Color.FromArgb(90, 94, 110);
    public static readonly Color Text = Color.White;
    public static readonly Color Caption = Color.FromArgb(150, 255, 220); // 見出し・説明の文字
    public static readonly Color Dim = Color.FromArgb(150, 156, 168);
    public static readonly Color Ok = Color.FromArgb(60, 230, 60);
    public static readonly Color Wait = Color.FromArgb(255, 170, 0);
    public static readonly Color Ng = Color.FromArgb(130, 134, 144);
    public static readonly Color Red = Color.FromArgb(235, 50, 50);
    public static readonly Color Orange = Color.FromArgb(255, 136, 0);
    public static readonly Color Green = Color.FromArgb(26, 138, 58);
    public static readonly Color Yellow = Color.FromArgb(255, 240, 0);
    public static readonly Color Cyan = Color.FromArgb(92, 200, 255);     // 号車の表: 入・冷房自動
    public static readonly Color Navy = Color.FromArgb(10, 31, 112);      // 号車の表: 強制冷房
    public static readonly Color Field =Color.FromArgb(14, 16, 22);      // 入力欄の地
    public static readonly Color FieldPending = Color.FromArgb(70, 58, 0); // 確定していない入力欄

    /// <summary>白い地に合わせて選んだ色を、黒い地で読める色にする（通信状況の色など、ほかの画面と共通の色に使う）。</summary>
    public static Color OnBlack(Color c)
    {
        if (c == Color.ForestGreen || c == Color.SeaGreen || c == Color.DarkGreen) return Ok;
        if (c == Color.DarkOrange) return Wait;
        if (c == Color.Firebrick) return Red;
        if (c == Color.Gray) return Ng;
        return c;
    }

    /// <summary>キーと同じ描き方（白い枠・塗り・まん中の文字）。押せないときは暗くする。</summary>
    internal static void PaintKey(Graphics g, Rectangle r, string text, Font font, Color back, Color fore, bool enabled, bool focused)
    {
        var z = MainForm.Zoom; // 画面の拡大率（枠の太さ・文字の余白に掛ける）
        using (var fill = new SolidBrush(enabled ? back : KeyOff)) g.FillRectangle(fill, r);
        using (var pen = new Pen(enabled ? Line : LineOff, Math.Max(1, (int)Math.Round(2 * z)))) g.DrawRectangle(pen, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
        if (focused)
        {
            using var dot = new Pen(Yellow, 1) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot };
            g.DrawRectangle(dot, r.X + 4, r.Y + 4, r.Width - 9, r.Height - 9);
        }

        var inner = Rectangle.Inflate(r, -(int)Math.Round(4 * z), -(int)Math.Round(2 * z));
        TextRenderer.DrawText(g, text, font, inner, enabled ? fore : Dim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
    }
}

/// <summary>モニターのキー（白い枠の青いボタン）。BackColor・ForeColor を変えると、その色で光る。</summary>
internal sealed class MonitorKey : Button
{
    private bool _hover, _down;

    public MonitorKey()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Mon.Key;
        ForeColor = Mon.Text;
        Cursor = Cursors.Hand;
    }

    /// <summary>左にあけて描くすき間（隣のキーにくっつけて並べるときに使う）。</summary>
    public int LeadingGap
    {
        get => _gap;
        set { if (_gap == value) return; _gap = value; Invalidate(); }
    }

    private int _gap;

    /// <summary>押してもフォーカスを取らない（テンキーなど。入力欄にカーソルを置いたまま押せる）。</summary>
    public bool TakesFocus
    {
        get => GetStyle(ControlStyles.Selectable);
        set { SetStyle(ControlStyles.Selectable, value); TabStop = value; }
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        _down = e.Button == MouseButtons.Left;
        if (_down && Enabled) KeyBeep.Play(); // 押した瞬間に「ピッ」
        Invalidate();
        base.OnMouseDown(e);
    }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var back = _down ? Mon.KeyLit : _hover && BackColor == Mon.Key ? Mon.KeyHover : BackColor;
        var fore = _down ? Mon.KeyLitText : ForeColor;
        e.Graphics.Clear(Parent?.BackColor ?? Mon.Screen);
        var r = ClientRectangle;
        r.X += _gap;
        r.Width -= _gap;
        Mon.PaintKey(e.Graphics, r, Text, Font, back, fore, Enabled, Focused && ShowFocusCues);
        Overlay?.Invoke(e.Graphics, r);
    }

    /// <summary>文字のかわりに、キーの上へ図形を描く（三角など）。</summary>
    public Action<Graphics, Rectangle>? Overlay { get; set; }
}

/// <summary>入・切のあるモニターのキー（継続乗務・車内放送など）。色は使う側が BackColor・ForeColor で決める。</summary>
internal sealed class MonitorToggle : CheckBox
{
    public MonitorToggle()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Appearance = Appearance.Button;
        TextAlign = ContentAlignment.MiddleCenter;
        BackColor = Mon.Key;
        ForeColor = Mon.Text;
        Cursor = Cursors.Hand;
    }

    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && Enabled) KeyBeep.Play(); // 押した瞬間に「ピッ」
        base.OnMouseDown(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? Mon.Screen);
        Mon.PaintKey(e.Graphics, ClientRectangle, Text, Font, BackColor, ForeColor, Enabled, Focused && ShowFocusCues);
    }
}

/// <summary>上の段の状態ランプ（四角い色のランプと名前）。押せる（Click）。</summary>
internal sealed class MonitorLamp : Control
{
    private Color _lamp = Mon.Ng;

    public MonitorLamp()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        ForeColor = Mon.Text;
    }

    public Color LampColor
    {
        get => _lamp;
        set { if (_lamp == value) return; _lamp = value; Invalidate(); }
    }

    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        var size = Math.Max(8, Font.Height / 2 + 2);
        var y = (Height - size) / 2;
        using (var b = new SolidBrush(_lamp)) e.Graphics.FillRectangle(b, 2, y, size, size);
        var r = new Rectangle(size + 7, 0, Width - size - 7, Height);
        TextRenderer.DrawText(e.Graphics, Text, Font, r, ForeColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }

    public int PreferredWidth => Math.Max(8, Font.Height / 2 + 2) + 10 + TextRenderer.MeasureText(Text, Font).Width;
}

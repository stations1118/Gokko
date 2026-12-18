namespace Gokko.Client;

/// <summary>号車の表の1マス。色を決めないと、黒い地に白い文字。Bar が 0〜1 なら、下から棒を立てる（BarWide ならマスの幅いっぱい）。</summary>
internal readonly record struct GridCell(string Text = "", Color Back = default, Color Fore = default, float Bar = -1f, Color BarColor = default, bool BarWide = false)
{
    public static readonly GridCell Empty = new("");

    public static GridCell Plain(string text) => new(text);
    public static GridCell Orange(string text = "") => new(text, Mon.Orange, Mon.Text);
    public static GridCell Red(string text = "") => new(text, Mon.Red, Mon.Text);
    public static GridCell Cyan(string text) => new(text, Mon.Cyan, Color.Black);
    public static GridCell Navy(string text) => new(text, Mon.Navy, Mon.Text);
    public static GridCell Black(string text) => new(text, Mon.Screen, Mon.Text);
}

internal enum GridRowKind
{
    /// <summary>ふつうの行（名前と、号車ごとのマス）。</summary>
    Normal,

    /// <summary>棒グラフの行（高い）。</summary>
    Bar
}

/// <summary>号車の表の1行。Clickable なら、マスを押せる（号車の番号の行）。</summary>
internal sealed class GridRow(string name, GridCell[] cells, GridRowKind kind = GridRowKind.Normal, bool clickable = false)
{
    public string Name { get; } = name;
    public GridCell[] Cells { get; } = cells;
    public GridRowKind Kind { get; } = kind;
    public bool Clickable { get; } = clickable;

    public bool SameAs(GridRow other) =>
        Name == other.Name && Kind == other.Kind && Clickable == other.Clickable && Cells.AsSpan().SequenceEqual(other.Cells);
}

/// <summary>
/// 号車の表（名前の列と、号車ごとのマス。自前で描く）。車両の列の中心は、いつも表の幅の真ん中。
/// 値が変わったときだけ描き直す（ちらつかない）。両数は 1〜10 でも収まる（マスの幅と文字の大きさを変える）。
/// </summary>
internal sealed class CarGrid : Control
{
    private const int BaseCellGap = 2;
    private const int BaseMaxCellWidth = 66;
    private const int BaseRowPitch = 33;       // ふつうの行の間隔（マスの高さ 27 ＋ すき間 6）
    private const int BaseBarPitch = 96;       // 棒グラフの行の間隔（マスの高さ 90 ＋ すき間 6）

    // 画面の拡大率（本体の拡大率と同じ。決め打ちの数に掛ける）
    private double _zoom = 1.0;
    public double Zoom
    {
        get => _zoom;
        set { if (Math.Abs(_zoom - value) < 0.0001) return; _zoom = value; MeasureNames(); Invalidate(); }
    }

    private int S(int v) => Math.Max(1, (int)Math.Round(v * _zoom));
    private int CellGap => S(BaseCellGap);
    private int MaxCellWidth => S(BaseMaxCellWidth);
    private int RowPitch => S(BaseRowPitch);
    private int BarPitch => S(BaseBarPitch);

    private List<GridRow> _rows = [];
    private int _cars = 6;
    private int _nameWidth = 80;
    private int _hoverCar = -1, _hoverRow = -1;

    public CarGrid()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Mon.Screen;
        ForeColor = Mon.Text;
    }

    /// <summary>号車のマスを押した（0 が 1号車）。押せる行だけ。</summary>
    public event Action<int>? CarClicked;

    public int Cars => _cars;

    /// <summary>表の中身を入れ替える。同じなら何もしない。</summary>
    public void SetRows(List<GridRow> rows, int cars)
    {
        cars = Math.Clamp(cars, 1, 12);
        if (cars == _cars && rows.Count == _rows.Count)
        {
            var same = true;
            for (var i = 0; i < rows.Count && same; i++) same = rows[i].SameAs(_rows[i]);
            if (same) return;
        }

        _cars = cars;
        _rows = rows;
        MeasureNames();
        Invalidate();
    }

    /// <summary>名前の列の幅（いちばん長い名前が入る幅。左右に同じだけあけるので、車両の列は真ん中になる）。</summary>
    private void MeasureNames()
    {
        var widest = 0;
        foreach (var r in _rows)
            if (r.Name.Length > 0) widest = Math.Max(widest, TextRenderer.MeasureText(r.Name, Font, Size.Empty, TextFormatFlags.NoPadding).Width);
        _nameWidth = Math.Max(S(70), widest + S(14));
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        MeasureNames();
        Invalidate();
    }

    /// <summary>車両の列（左端・マスの幅）。左右に同じだけ名前の列をあけるので、車両の列の中心は幅の真ん中になる。</summary>
    private (int Left, int CellWidth) Columns()
    {
        var n = _cars;
        var avail = Width - 2 * _nameWidth - (n - 1) * CellGap;
        var cell = Math.Clamp(avail / n, S(14), MaxCellWidth);
        var block = n * cell + (n - 1) * CellGap;
        return ((Width - block) / 2, cell);
    }

    /// <summary>各行の上端と高さ（マスの高さ）。</summary>
    private List<(int Top, int Height)> Rects()
    {
        var weight = 0.0;
        foreach (var r in _rows) weight += r.Kind == GridRowKind.Bar ? BarPitch / (double)RowPitch : 1;
        var unit = weight <= 0 ? RowPitch : Math.Min(RowPitch, (Height - S(4)) / weight);
        var list = new List<(int, int)>();
        double y = S(4);
        foreach (var r in _rows)
        {
            var pitch = unit * (r.Kind == GridRowKind.Bar ? BarPitch / (double)RowPitch : 1);
            list.Add(((int)Math.Round(y + S(3)), Math.Max(S(12), (int)Math.Round(pitch) - S(6))));
            y += pitch;
        }

        return list;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Mon.Screen);
        if (_rows.Count == 0) return;
        var (left, cw) = Columns();
        var rects = Rects();
        for (var ri = 0; ri < _rows.Count; ri++)
        {
            var row = _rows[ri];
            var (top, h) = rects[ri];
            if (row.Name.Length > 0)
                TextRenderer.DrawText(g, row.Name, Font, new Rectangle(0, top, Math.Max(0, left - S(8)), h), Mon.Text,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            for (var i = 0; i < _cars; i++)
            {
                var cell = i < row.Cells.Length ? row.Cells[i] : GridCell.Empty;
                DrawCell(g, new Rectangle(left + i * (cw + CellGap), top, cw, h), cell);
            }
        }
    }

    private void DrawCell(Graphics g, Rectangle r, GridCell cell)
    {
        using (var fill = new SolidBrush(cell.Back.IsEmpty ? Mon.Screen : cell.Back)) g.FillRectangle(fill, r);
        if (cell.Bar >= 0)
        {
            var inner = Rectangle.Inflate(r, -S(2), -S(2));
            var bw = cell.BarWide ? inner.Width : Math.Max(2, (int)(inner.Width * 0.4));
            var bh = (int)Math.Round(inner.Height * Math.Clamp(cell.Bar, 0f, 1f));
            if (bh > 0)
                using (var b = new SolidBrush(cell.BarColor.IsEmpty ? Mon.Orange : cell.BarColor))
                    g.FillRectangle(b, inner.X + (inner.Width - bw) / 2, inner.Bottom - bh, bw, bh);
        }

        using (var pen = new Pen(Color.White, S(2))) g.DrawRectangle(pen, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
        if (string.IsNullOrEmpty(cell.Text)) return;
        DrawFitted(g, cell.Text, new Rectangle(r.X + S(2), r.Y + S(1), r.Width - S(4), r.Height - S(2)), cell.Fore.IsEmpty ? Mon.Text : cell.Fore);
    }

    /// <summary>マスに入る大きさの文字で描く。1行に入らなければ小さくして、2行にする。</summary>
    private void DrawFitted(Graphics g, string text, Rectangle r, Color fore)
    {
        const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        foreach (var size in new[] { Font.Size, Font.Size - 1f, Font.Size - 2f, Font.Size - 3f }.Select(x => Math.Max(1f, x)))
        {
            using var font = new Font(Font.FontFamily, size, Font.Style);
            if (TextRenderer.MeasureText(g, text, font, Size.Empty, TextFormatFlags.NoPadding).Width <= r.Width)
            {
                TextRenderer.DrawText(g, text, font, r, fore, flags);
                return;
            }
        }

        using var small = new Font(Font.FontFamily, Math.Max(1f, Math.Min(Font.Size, Math.Max(6.5f * (float)_zoom, Font.Size - 2.5f))), Font.Style);
        TextRenderer.DrawText(g, text, small, r, fore, flags | TextFormatFlags.WordBreak);
    }

    /// <summary>押された場所の号車（0 が 1号車）と行。なければ (-1, -1)。</summary>
    private (int Car, int Row) HitTest(Point p)
    {
        var (left, cw) = Columns();
        var rects = Rects();
        for (var ri = 0; ri < _rows.Count; ri++)
        {
            var (top, h) = rects[ri];
            if (p.Y < top || p.Y >= top + h) continue;
            for (var i = 0; i < _cars; i++)
            {
                var x = left + i * (cw + CellGap);
                if (p.X >= x && p.X < x + cw) return (i, ri);
            }
        }

        return (-1, -1);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var (car, row) = HitTest(e.Location);
        if (car == _hoverCar && row == _hoverRow) return;
        _hoverCar = car;
        _hoverRow = row;
        Cursor = Enabled && row >= 0 && _rows[row].Clickable ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || !Enabled) return;
        var (car, row) = HitTest(e.Location);
        if (car < 0 || !_rows[row].Clickable) return;
        KeyBeep.Play();
        CarClicked?.Invoke(car);
    }
}

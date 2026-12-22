using System.Runtime.InteropServices;

namespace Gokko.Client;

/// <summary>
/// 本体の画面の拡大率（30%〜200%、10%きざみ。100% が基準）。ゲームの運転台のモニターの上にかぶせて使うときに縮める。
/// 作ったときの各部品の文字の大きさ・決め打ちの高さと幅・余白・表の行と列の決め打ちを覚えておき、拡大率を掛けて入れ直す。
/// 自前で描く部品（CarGrid など）の決め打ちの数は、Zoom（静的）を通して渡す。
/// </summary>
public sealed partial class MainForm
{
    internal const double MinZoom = 0.3, MaxZoom = 2.0;
    private const int BaseClientWidth = 660, BaseClientHeight = 480, MinClientWidth = 150;

    /// <summary>いまの拡大率（自前で描く部品が読む）。</summary>
    internal static double Zoom { get; private set; } = 1.0;

    private double _zoomValue = 1.0;

    /// <summary>最初に見たときの各部品の値。</summary>
    private sealed class ZoomBase
    {
        public Font? Font;
        public Padding Padding, Margin;
        public Size Size, MinSize, MaxSize;
        public Point Location;
        public float[] Cols = [], Rows = [];
        public int Height, HeaderHeight;
        public int[] RowHeights = [];
    }

    private readonly Dictionary<Control, ZoomBase> _zoomBases = new();
    private readonly Dictionary<(string, float, FontStyle), Font> _zoomFonts = new();

    private Size MinimumWindowSize(double z) => SizeFromClientSize(new Size(MinClientWidth, (int)Math.Round(BaseClientHeight * z)));

    /// <summary>最小サイズ。新しいモニターのときは、拡大率によらずクライアント領域 198×144（比 660:480）。</summary>
    private Size WindowMinimumSize(double z) => UseWebMonitor
        ? SizeFromClientSize(new Size(AspectResize.MinClientWidth, AspectResize.HeightFor(AspectResize.MinClientWidth)))
        : MinimumWindowSize(z);

    /// <summary>いまの最小サイズと大きさを、新しいモニター用にそろえてある。</summary>
    private bool _aspectShape;

    /// <summary>
    /// 新しいモニターの入・切が変わったら、最小サイズと大きさをそろえる（左上の位置は変えない）。
    /// 最小化している間は何もせず、元の大きさに戻ったときにそろえる。
    /// </summary>
    private void SyncWindowShape()
    {
        var web = UseWebMonitor;
        if (web == _aspectShape || WindowState != FormWindowState.Normal) return;
        _aspectShape = web; // 大きさを変えると ClientSizeChanged でまた呼ばれるので、先に入れる
        var height = ClientSize.Height; // 最小サイズを入れると WinForms が大きさを変えるので、先に取る
        MinimumSize = WindowMinimumSize(_zoomValue);
        if (web)
        {
            var width = Math.Max(AspectResize.MinClientWidth, ClientSize.Width);
            ClientSize = new Size(width, AspectResize.HeightFor(width));
        }
        else if (height < (int)Math.Round(BaseClientHeight * _zoomValue))
        {
            ClientSize = new Size((int)Math.Round(BaseClientWidth * _zoomValue), (int)Math.Round(BaseClientHeight * _zoomValue));
        }
    }

    private const int WM_SIZING = 0x0214;

    [StructLayout(LayoutKind.Sequential)]
    private struct SizingRect { public int Left, Top, Right, Bottom; }

    /// <summary>端・角をつかんで大きさを変えている間の矩形を、比 660:480 にする。</summary>
    private void KeepAspect(ref Message m)
    {
        var s = Marshal.PtrToStructure<SizingRect>(m.LParam);
        var r = AspectResize.Apply(Rectangle.FromLTRB(s.Left, s.Top, s.Right, s.Bottom), m.WParam.ToInt32(), SizeFromClientSize(Size.Empty));
        Marshal.StructureToPtr(new SizingRect { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom }, m.LParam, false);
        m.Result = 1;
    }

    /// <summary>拡大率を変える（右クリックのメニューから）。覚えておき、次の起動でも同じにする。ウィンドウの大きさも比率に合わせて変える。</summary>
    private void SetMainZoom(double zoom)
    {
        zoom = Math.Clamp(Math.Round(zoom, 1), MinZoom, MaxZoom);
        if (Math.Abs(zoom - _zoomValue) < 0.001) return;
        ApplyZoom(zoom, resizeWindow: true);
        _config.MainZoom = zoom;
        _config.Save();
    }

    private static int Sc(int v, double z) => v == 0 ? 0 : v == int.MaxValue ? v : (int)Math.Round(v * z);
    private static Padding Sc(Padding p, double z) => new(Sc(p.Left, z), Sc(p.Top, z), Sc(p.Right, z), Sc(p.Bottom, z));
    private static Size Sc(Size s, double z) => new(Sc(s.Width, z), Sc(s.Height, z));

    private Font ScaledFont(Font f, double z)
    {
        var size = Math.Max(1f, (float)Math.Round(f.SizeInPoints * z, 1));
        var key = (f.FontFamily.Name, size, f.Style);
        if (!_zoomFonts.TryGetValue(key, out var font)) _zoomFonts[key] = font = new Font(f.FontFamily, size, f.Style);
        return font;
    }

    private void ApplyZoom(double z, bool resizeWindow)
    {
        var old = _zoomValue;
        _zoomValue = z;
        Zoom = z;
        _zoomMenuItem.Text = $"拡大率 {Math.Round(z * 100)}%";
        var oldClient = ClientSize;
        SuspendLayout();
        try
        {
            if (!_zoomBases.TryGetValue(this, out var root))
                _zoomBases[this] = root = new ZoomBase { Font = Font, Padding = Padding };
            // 本体の文字を先に変える（明示していない部品は、これを引き継ぐ）
            Font = ScaledFont(root.Font!, z);
            Padding = Sc(root.Padding, z);
            foreach (Control c in Controls)
                if (c != _monitorWeb) ScaleControl(c, z, old); // 新しいモニターは、ページがウィンドウに合わせて縮尺を変える
            MinimumSize = WindowMinimumSize(z);
        }
        finally
        {
            ResumeLayout(true);
        }

        if (resizeWindow && WindowState == FormWindowState.Normal)
        {
            var r = z / old;
            var width = Math.Max(UseWebMonitor ? AspectResize.MinClientWidth : MinClientWidth, (int)Math.Round(oldClient.Width * r));
            // 新しいモニターは、幅から高さを決めて比を保つ
            ClientSize = new Size(width, UseWebMonitor ? AspectResize.HeightFor(width) : (int)Math.Round(oldClient.Height * r));
        }

        PerformLayoutAll(this);
        if (_doorWeb?.CoreWebView2 != null) _doorWeb.ZoomFactor = z; // ドア操作のページ（WebView2）も同じ拡大率で
    }

    /// <summary>決め打ちの行の高さの下限（行にある文字だけの部品が、縮めた文字でも切れない高さ）。文字の部品は、行より先に文字が変わっている。</summary>
    private static float RowMinHeight(TableLayoutPanel table, int row)
    {
        var min = 0;
        foreach (Control c in table.Controls)
            if (table.GetRow(c) == row && c is Label or ButtonBase)
                min = Math.Max(min, (int)Math.Ceiling(c.Font.Height * 1.7) + c.Margin.Vertical + c.Padding.Vertical);
        return min;
    }

    /// <summary>拡大率を掛けたあとで作られた部品（画面を出すときに作る一覧など）に、拡大率を掛ける。</summary>
    private void ScaleNewControls()
    {
        if (Math.Abs(_zoomValue - 1.0) < 0.001 || _zoomBases.Count == 0) return;
        var added = false;
        void Walk(Control c)
        {
            if (!_zoomBases.ContainsKey(c)) { ScaleControl(c, _zoomValue, _zoomValue); added = true; return; }
            foreach (Control child in c.Controls) Walk(child);
        }

        foreach (Control c in Controls)
            if (c != _monitorWeb) Walk(c);
        if (added) PerformLayoutAll(this);
    }

    private static void PerformLayoutAll(Control c)
    {
        foreach (Control child in c.Controls) PerformLayoutAll(child);
        c.PerformLayout();
    }

    private void ScaleControl(Control c, double z, double applied)
    {
        if (!_zoomBases.TryGetValue(c, out var b))
        {
            // 拡大率を掛けたあとに作られた部品（今の値は、掛けた後のことがある）
            var ambient = c.Parent != null && ReferenceEquals(c.Font, c.Parent.Font);
            var f = c.Font;
            if (ambient || Math.Abs(applied - 1.0) > 0.001) f = ambient ? ScaledFont(f, 1.0 / applied) : f;
            b = new ZoomBase
            {
                Font = f, Padding = c.Padding, Margin = c.Margin, Size = c.Size, MinSize = c.MinimumSize, MaxSize = c.MaximumSize, Location = c.Location
            };
            if (c is TableLayoutPanel t)
            {
                b.Cols = t.ColumnStyles.Cast<ColumnStyle>().Select(s => s.SizeType == SizeType.Absolute ? s.Width : -1f).ToArray();
                b.Rows = t.RowStyles.Cast<RowStyle>().Select(s => s.SizeType == SizeType.Absolute ? s.Height : -1f).ToArray();
            }

            if (c is DataGridView g)
            {
                b.Height = g.RowTemplate.Height;
                b.HeaderHeight = g.ColumnHeadersHeight;
                b.RowHeights = g.Rows.Cast<DataGridViewRow>().Select(r => r.Height).ToArray();
                b.Cols = g.Columns.Cast<DataGridViewColumn>().Select(col => col.AutoSizeMode == DataGridViewAutoSizeColumnMode.Fill ? -1f : col.Width).ToArray();
            }

            _zoomBases[c] = b;
        }

        c.Font = ScaledFont(b.Font!, z);
        if (c is CarGrid grid) grid.Zoom = z;
        c.Margin = Sc(b.Margin, z);
        if (c is not DataGridView) c.Padding = Sc(b.Padding, z);
        c.MinimumSize = Sc(b.MinSize, z);
        c.MaximumSize = Sc(b.MaxSize, z);
        if (!c.AutoSize)
        {
            switch (c.Dock)
            {
                case DockStyle.Top or DockStyle.Bottom: c.Height = Sc(b.Size.Height, z); break;
                case DockStyle.Left or DockStyle.Right: c.Width = Sc(b.Size.Width, z); break;
                case DockStyle.None:
                    c.Size = Sc(b.Size, z);
                    c.Location = new Point(Sc(b.Location.X, z), Sc(b.Location.Y, z));
                    break;
            }
        }

        foreach (Control child in c.Controls) ScaleControl(child, z, applied); // 表の行の下限は、中の文字が変わったあとで決める

        if (c is TableLayoutPanel table)
        {
            for (var i = 0; i < table.ColumnStyles.Count && i < b.Cols.Length; i++)
                if (b.Cols[i] >= 0) table.ColumnStyles[i].Width = (float)Math.Round(b.Cols[i] * z);
            for (var i = 0; i < table.RowStyles.Count && i < b.Rows.Length; i++)
                if (b.Rows[i] >= 0) table.RowStyles[i].Height = Math.Max((float)Math.Round(b.Rows[i] * z), RowMinHeight(table, i));
        }

        if (c is DataGridView dg)
        {
            dg.RowTemplate.Height = Math.Max(4, Sc(b.Height, z));
            dg.ColumnHeadersHeight = Math.Max(4, Sc(b.HeaderHeight, z));
            for (var i = 0; i < dg.Rows.Count && i < b.RowHeights.Length; i++) dg.Rows[i].Height = Math.Max(4, Sc(b.RowHeights[i], z));
            for (var i = 0; i < dg.Columns.Count && i < b.Cols.Length; i++)
                if (b.Cols[i] >= 0) dg.Columns[i].Width = Math.Max(2, Sc((int)b.Cols[i], z));
            dg.ColumnHeadersDefaultCellStyle.Font = null;
            dg.DefaultCellStyle.Font = null;
        }

    }
}

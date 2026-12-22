using System.Runtime.InteropServices;

namespace Gokko.Client;

/// <summary>
/// 縁なしのウィンドウの共通の部品。縁も ✕ も出さないので、次のことを自分で受け持つ。
/// ・端（数px）をつかんで大きさを変える（WM_NCHITTEST で、端と角に HTLEFT などを返す）
/// ・上の段・帯をつかんで動かす（クリックの動作は残す。少し動かしたときだけ、動かす操作に替える）
/// ・Windows 11 の角丸（失敗しても無視）
/// </summary>
internal static class BorderlessWindow
{
    private const int WM_NCHITTEST = 0x84, WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 2, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>端・角をつかんだときの大きさ変えを受け付ける（WndProc の WM_NCHITTEST のとき、結果を入れて true を返す）。</summary>
    public static bool TryHitTest(Form form, ref Message m, int grip)
    {
        if (m.Msg != WM_NCHITTEST || form.WindowState != FormWindowState.Normal) return false;
        var raw = m.LParam.ToInt64();
        var screen = new Point((short)(raw & 0xFFFF), (short)((raw >> 16) & 0xFFFF));
        var p = form.PointToClient(screen);
        var w = form.ClientSize.Width;
        var h = form.ClientSize.Height;
        if (p.X < 0 || p.Y < 0 || p.X >= w || p.Y >= h) return false;
        var corner = grip * 2;
        var left = p.X < grip;
        var right = p.X >= w - grip;
        var top = p.Y < grip;
        var bottom = p.Y >= h - grip;
        // 角は、辺よりひと回り広く取る（つかみやすいように）
        if (p.X < corner && p.Y < corner && (left || top)) { m.Result = HTTOPLEFT; return true; }
        if (p.X >= w - corner && p.Y < corner && (right || top)) { m.Result = HTTOPRIGHT; return true; }
        if (p.X < corner && p.Y >= h - corner && (left || bottom)) { m.Result = HTBOTTOMLEFT; return true; }
        if (p.X >= w - corner && p.Y >= h - corner && (right || bottom)) { m.Result = HTBOTTOMRIGHT; return true; }
        if (left) { m.Result = HTLEFT; return true; }
        if (right) { m.Result = HTRIGHT; return true; }
        if (top) { m.Result = HTTOP; return true; }
        if (bottom) { m.Result = HTBOTTOM; return true; }
        return false;
    }

    /// <summary>ウィンドウを、マウスで動かす操作に入る（いまマウスのボタンを押している間だけ）。</summary>
    public static void BeginMove(Form form)
    {
        ReleaseCapture();
        SendMessage(form.Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    /// <summary>ウィンドウを、指定した端・角（"left"・"topright" など）から大きさを変える操作に入る。知らない名前は何もしない。</summary>
    public static void BeginResize(Form form, string edge)
    {
        var hit = edge switch
        {
            "left" => HTLEFT, "right" => HTRIGHT, "top" => HTTOP, "bottom" => HTBOTTOM,
            "topleft" => HTTOPLEFT, "topright" => HTTOPRIGHT, "bottomleft" => HTBOTTOMLEFT, "bottomright" => HTBOTTOMRIGHT,
            _ => 0
        };
        if (hit == 0) return;
        ReleaseCapture();
        SendMessage(form.Handle, WM_NCLBUTTONDOWN, (IntPtr)hit, IntPtr.Zero);
    }

    /// <summary>
    /// この部品（と、その中の部品すべて）を押したまま少し動かしたら、ウィンドウを動かす。動かさずに離せば、ふつうのクリック。
    /// </summary>
    public static void AttachDrag(Control control, Form form)
    {
        Point? start = null;
        control.MouseDown += (_, e) => start = e.Button == MouseButtons.Left ? e.Location : null;
        control.MouseUp += (_, _) => start = null;
        control.MouseMove += (_, e) =>
        {
            if (start is not { } s || e.Button != MouseButtons.Left) return;
            var drag = SystemInformation.DragSize;
            if (Math.Abs(e.X - s.X) < drag.Width && Math.Abs(e.Y - s.Y) < drag.Height) return;
            start = null;
            BeginMove(form);
        };
        foreach (Control child in control.Controls) AttachDrag(child, form);
    }

    /// <summary>この部品（と、その中の部品すべて）の上で右クリックしたら、メニューを出す。</summary>
    public static void AttachMenu(Control control, ContextMenuStrip menu)
    {
        control.ContextMenuStrip = menu;
        foreach (Control child in control.Controls) AttachMenu(child, menu);
    }

    /// <summary>Windows 11 の角丸（DWMWA_WINDOW_CORNER_PREFERENCE を丸にする）。使えない環境では何もしない。</summary>
    public static void RoundCorners(IntPtr handle)
    {
        try
        {
            var round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
        }
        catch
        {
            // 角が丸くならないだけ
        }
    }
}

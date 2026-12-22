namespace Gokko.Client;

/// <summary>
/// 縁なしのウィンドウ。縁も ✕ も出さない。
/// ・端（周りの枠の6px）をつかんで大きさを変える。新しいモニターのときは縦横比 660:480 を保つ。最小サイズは MainForm.Zoom.cs
/// ・上の段（列番・時刻の段）をつかんで動かす（列番を押すと運行設定へ、は今までどおり。少し動かしたときだけ、動かす操作になる）
/// ・上の段で右クリックすると、メニュー（最小化・閉じる）。閉じるときは、ふつうに閉じるときと同じ処理を通す
/// </summary>
public sealed partial class MainForm
{
    private const int GripWidth = 6;
    private readonly ContextMenuStrip _windowMenu = new();
    private readonly ToolStripMenuItem _zoomMenuItem = new();

    private void SetupBorderless(Control header)
    {
        var minimize = new ToolStripMenuItem("最小化");
        minimize.Click += (_, _) => WindowState = FormWindowState.Minimized;
        var close = new ToolStripMenuItem("閉じる");
        close.Click += (_, _) => Close();
        // 拡大率（乗務タブレットの右クリックのメニューと同じ並び・言葉）
        var zoomOut = new ToolStripMenuItem("小さく（－）");
        var zoomReset = new ToolStripMenuItem("100% に戻す");
        var zoomIn = new ToolStripMenuItem("大きく（＋）");
        zoomOut.Click += (_, _) => SetMainZoom(_zoomValue - 0.1);
        zoomReset.Click += (_, _) => SetMainZoom(1.0);
        zoomIn.Click += (_, _) => SetMainZoom(_zoomValue + 0.1);
        _zoomMenuItem.Text = $"拡大率 {Math.Round(_zoomValue * 100)}%";
        _zoomMenuItem.DropDownItems.AddRange([zoomOut, zoomReset, zoomIn]);
        _windowMenu.Items.AddRange([_zoomMenuItem, new ToolStripSeparator(), minimize, close]);
        BorderlessWindow.AttachDrag(header, this);
        BorderlessWindow.AttachMenu(header, _windowMenu);
    }

}

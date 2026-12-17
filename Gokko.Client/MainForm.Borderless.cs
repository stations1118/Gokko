namespace Gokko.Client;

/// <summary>
/// 縁なしのウィンドウ。縁も ✕ も出さない。
/// ・端（周りの枠の6px）をつかんで大きさを変える。最小の大きさは今までどおり
/// ・上の段（列番・時刻の段）をつかんで動かす（列番を押すと運行設定へ、は今までどおり。少し動かしたときだけ、動かす操作になる）
/// ・上の段で右クリックすると、メニュー（最小化・閉じる）。閉じるときは、ふつうに閉じるときと同じ処理を通す
/// </summary>
public sealed partial class MainForm
{
    private const int GripWidth = 6;
    private readonly ContextMenuStrip _windowMenu = new();

    private void SetupBorderless(Control header)
    {
        var minimize = new ToolStripMenuItem("最小化");
        minimize.Click += (_, _) => WindowState = FormWindowState.Minimized;
        var close = new ToolStripMenuItem("閉じる");
        close.Click += (_, _) => Close();
        _windowMenu.Items.AddRange([minimize, new ToolStripSeparator(), close]);
        BorderlessWindow.AttachDrag(header, this);
        BorderlessWindow.AttachMenu(header, _windowMenu);
    }

}

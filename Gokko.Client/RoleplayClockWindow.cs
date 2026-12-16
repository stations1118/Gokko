namespace Gokko.Client;

/// <summary>ロープレ時計（<see cref="RoleplayClockForm"/>）の開け閉め。開いていたことを覚えておき、次の起動でも開けるようにする。</summary>
internal sealed class RoleplayClockWindow(ClientConfig config, ServerLink server)
{
    private RoleplayClockForm? _form;
    private bool _closingOwner; // 元の画面を閉じるので時計も閉じる（開いていたことは覚えたまま）

    /// <summary>開いていなければ開き（true を返す）、開いていれば閉じる（false）。</summary>
    public bool Toggle()
    {
        if (_form is { IsDisposed: false })
        {
            _form.Close();
            return false;
        }

        Show();
        return true;
    }

    public void Show()
    {
        if (_form is { IsDisposed: false }) { _form.BringUp(); return; }
        _form = new RoleplayClockForm(config, () => server.HasFreshState, () => server.State?.GameTime);
        _form.FormClosed += (_, _) =>
        {
            _form = null;
            if (_closingOwner) return;
            config.ClockOpen = false;
            config.Save();
        };
        _form.Show();
        config.ClockOpen = true;
        config.Save();
    }

    /// <summary>元の画面を閉じるとき: 時計も閉じる（位置と大きさを覚え、開いていたことも覚えたまま）。</summary>
    public void CloseWithOwner()
    {
        _closingOwner = true;
        _form?.Close();
    }
}

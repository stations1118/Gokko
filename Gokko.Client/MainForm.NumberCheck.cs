using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 列車番号確認のポップ（特発のポップと同じ出し方）。ダイヤ運転で、ほかの駅から走ってくる列番のまま、その終着駅の引上線などにいると
/// サーバーが知らせてくる（列番の打ち替え忘れ。大道寺 Y線に 1182C のまま現れた）。そのあいだ、サーバーは進路を出さない。
/// 列番はユーザーが打ち直す。［（折返の列番）にする］は、列車番号を設定する画面を出すだけ（列番は変えない）。
/// ［閉じる］で閉じると、同じお知らせのあいだは出さない。
/// </summary>
public sealed partial class MainForm
{
    private readonly Panel _numberCheckPopup = new() { Visible = false, BackColor = Mon.Orange, Padding = new Padding(3) };
    private readonly Label _numberCheckLabel = new();
    private readonly MonitorKey _numberCheckGo = new() { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 6, 0) };
    private string _numberCheckDismissed = ""; // ［閉じる］・［…にする］で閉じたお知らせ（同じお知らせのあいだは、ひとりでには出さない）

    private void BuildNumberCheckPopup()
    {
        var title = new Label
        {
            Text = "列車番号確認", Dock = DockStyle.Top, Height = Font.Height + 14, BackColor = Mon.Orange, ForeColor = Color.Black,
            Font = new Font(Font.FontFamily, 14f), TextAlign = ContentAlignment.MiddleCenter
        };
        var inner = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Mon.Screen, ColumnCount = 2, RowCount = 2, Padding = new Padding(12, 8, 12, 12) };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        inner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        inner.RowStyles.Add(new RowStyle(SizeType.Absolute, 2 * KeyHeight + 8));
        _numberCheckLabel.Font = new Font(Font.FontFamily, 12f, FontStyle.Bold);
        _numberCheckLabel.ForeColor = Mon.Text;
        _numberCheckLabel.TextAlign = ContentAlignment.MiddleLeft;
        _numberCheckLabel.Dock = DockStyle.Fill;
        inner.Controls.Add(_numberCheckLabel, 0, 0);
        inner.SetColumnSpan(_numberCheckLabel, 2);
        _numberCheckGo.Font = new Font(Font.FontFamily, 14f, FontStyle.Bold);
        _numberCheckGo.BackColor = Mon.Green;
        _numberCheckGo.Click += (_, _) => GoFromNumberCheck();
        inner.Controls.Add(_numberCheckGo, 0, 1);
        var close = new MonitorKey { Text = "閉じる", Dock = DockStyle.Fill, Margin = new Padding(6, 0, 0, 0) };
        close.Click += (_, _) => CloseNumberCheck();
        inner.Controls.Add(close, 1, 1);
        _numberCheckPopup.Controls.Add(inner);
        _numberCheckPopup.Controls.Add(title);
        _pageHost.Controls.Add(_numberCheckPopup);
        _pageHost.Resize += (_, _) => PlaceNumberCheckPopup();
    }

    /// <summary>［閉じる］（同じお知らせのあいだは、ひとりでには出さない）。</summary>
    private void CloseNumberCheck()
    {
        _numberCheckDismissed = _server.State?.NumberCheck ?? "";
        ShowNumberCheckPopup(false);
    }

    /// <summary>［（折返の列番）にする］: 閉じて、列車番号の画面を出す。</summary>
    private void GoFromNumberCheck()
    {
        CloseNumberCheck();
        ShowTrainInput(); // 列番はユーザーが打ち直す
    }

    private void PlaceNumberCheckPopup()
    {
        var host = _pageHost.ClientSize;
        var w = Math.Max(200, host.Width - 24);
        var h = Math.Min(Math.Max(180, host.Height - 24), 260);
        _numberCheckPopup.Bounds = new Rectangle((host.Width - w) / 2, Math.Max(0, (host.Height - h) / 2), w, h);
    }

    private void ShowNumberCheckPopup(bool show)
    {
        if (show)
        {
            PlaceNumberCheckPopup();
            _numberCheckPopup.BringToFront();
            if (_incidentPopup.Visible) _incidentPopup.BringToFront(); // 特発のほうを手前に
        }

        _numberCheckPopup.Visible = show;
    }

    /// <summary>配信を受けるたびに: お知らせがあれば出す（運転士だけ。列番を打つのは運転士）。</summary>
    private void UpdateNumberCheck(ClientState? state, bool shared)
    {
        var text = shared && _role == CrewRole.Driver ? state?.NumberCheck : null;
        if (text == null) _numberCheckDismissed = "";
        var show = text != null && text != _numberCheckDismissed;
        if (show)
        {
            _numberCheckLabel.Text = text;
            _numberCheckGo.Text = state?.NumberCheckNext is { Length: > 0 } next ? $"{next}にする" : "列車番号を設定する";
        }
        if (show != _numberCheckPopup.Visible) ShowNumberCheckPopup(show);
    }
}

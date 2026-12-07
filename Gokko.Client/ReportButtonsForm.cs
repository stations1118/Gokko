using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 列車無線の報告ボタン（小さな窓）。自動の相手と話していて聞き取りが使えないとき・聞き取れずに「業務用携帯電話で連絡します」となったあとに、
/// 言うことをボタンで選ぶ。押したら <see cref="Pressed"/>（言い回しの ID）。×で閉じても、必要になればまた出る。
/// </summary>
public sealed class ReportButtonsForm : Form
{
    private readonly Label _caption = new() { Dock = DockStyle.Top, Height = 40, Padding = new Padding(6, 6, 6, 0), ForeColor = Color.Gainsboro };
    private readonly FlowLayoutPanel _panel = new() { Dock = DockStyle.Fill, Padding = new Padding(6), AutoScroll = true };
    private string _key = "";

    public event Action<string>? Pressed;

    public ReportButtonsForm()
    {
        Text = "列車無線 — 報告ボタン";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        ClientSize = new Size(260, 230);
        BackColor = Color.FromArgb(53, 65, 56);
        Font = new Font("Yu Gothic UI", 9.5f);
        Controls.Add(_panel);
        Controls.Add(_caption);
    }

    public void SetButtons(IReadOnlyList<RadioPhraseButton> buttons, string caption)
    {
        _caption.Text = caption;
        var key = string.Join("|", buttons.Select(b => b.Id + ":" + b.Label));
        if (key == _key) return;
        _key = key;
        _panel.Controls.Clear();
        foreach (var b in buttons)
        {
            var button = new Button
            {
                Text = b.Label, Width = 116, Height = 36, FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(222, 214, 190), ForeColor = Color.Black, Margin = new Padding(3)
            };
            var id = b.Id;
            button.Click += (_, _) => Pressed?.Invoke(id);
            _panel.Controls.Add(button);
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // ×はしまうだけ（無線機を閉じるときは本当に閉じる）
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnFormClosing(e);
    }
}

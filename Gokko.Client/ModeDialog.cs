using Gokko.Common;

namespace Gokko.Client;

/// <summary>接続のモードを選ぶ画面（ログインしたあと、または元の画面で［モード選択へ］を押したとき）。</summary>
public sealed class ModeDialog : Form
{
    public ShareMode? Selected { get; private set; }

    /// <summary>選んだ乗務の役割（「車掌として乗る」なら車掌）。</summary>
    public CrewRole SelectedRole { get; private set; }

    public ModeDialog(ShareMode? current, CrewRole currentRole = CrewRole.Driver, bool canDispatch = false)
    {
        Text = "接続のモード";
        ClientSize = new Size(480, 600);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Yu Gothic UI", 10f);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(14) };
        for (var i = 0; i < 6; i++) layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 6));

        var tips = new ToolTip { AutoPopDelay = 20000 };
        Disposed += (_, _) => tips.Dispose();

        Button Choice(string title, string body, ShareMode mode, Color color, CrewRole role = CrewRole.Driver, string tip = "")
        {
            var b = new Button
            {
                Text = $"{title}\n{body}",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(10, 0, 10, 0),
                Margin = new Padding(0, 4, 0, 4),
                FlatStyle = FlatStyle.Flat
            };
            b.FlatAppearance.BorderColor = color;
            b.FlatAppearance.BorderSize = current == mode && currentRole == role ? 3 : 1;
            if (role == CrewRole.Dispatcher && !canDispatch)
            {
                b.Enabled = false;
                b.Text += "\n（「司令員」の役職がある人だけ）";
            }

            if (tip.Length > 0) tips.SetToolTip(b, tip);
            b.Click += (_, _) =>
            {
                Selected = mode;
                SelectedRole = role;
                DialogResult = DialogResult.OK;
                Close();
            };
            return b;
        }

        layout.Controls.Add(Choice("特発だけを共有する",
            "他列車の表示・進路・信号はゲームのままです。",
            ShareMode.CrossingOnly, Color.SteelBlue));
        layout.Controls.Add(Choice("運転士として参加",
            "在線を共有します。ゲームの他列車は消えるので、シナリオを始める前に接続してください。",
            ShareMode.Shared, Color.Firebrick,
            tip: "他の参加者の位置に合わせて、進路が開通し信号が変わります。特発も共有します。"));
        layout.Controls.Add(Choice("車掌として参加",
            "同じ列番の列車に乗務します。ゲームは運転士モードで、運転士と同じシナリオを始めてください。",
            ShareMode.Shared, Color.DarkGreen, CrewRole.Conductor,
            tip: "列車は運転士のノッチで動き、ドアは自分で扱います。"));
        layout.Controls.Add(Choice(OnboardTexts.RiderChoiceTitle, OnboardTexts.RiderChoiceBody, // 文言は OnboardTexts.cs
            ShareMode.Shared, Color.MediumPurple, CrewRole.Rider, OnboardTexts.RiderChoiceTip));
        layout.Controls.Add(Choice("駅係員として参加",
            "ゲームは運転士モードで、そのホームに止まるシナリオを始めてください。",
            ShareMode.CrossingOnly, Color.Teal, CrewRole.StationStaff,
            "そのホームの列車の放送を聞き、自分の放送を流します。扉とブレーキは入ってきた列車に合わせて動きます（加速はしません）。"));
        layout.Controls.Add(Choice("司令員として参加",
            "列車無線を扱います。TRAIN CREW は起動しなくてかまいません。",
            ShareMode.CrossingOnly, Color.DarkOrange, CrewRole.Dispatcher,
            "司令機で呼出に応答し、全列車への一斉通告と区間防護を扱います。"));
        Controls.Add(layout);
    }
}

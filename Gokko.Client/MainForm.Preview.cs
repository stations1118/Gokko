using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 開発用: メイン画面の見本の画像（どの画面も並べた1枚の PNG）。環境変数 GOKKO_MAIN_PREVIEW に PNG のパスを入れて起動すると作って終わる。
/// サーバーにはつながない。表の中身・列番は見本の値。
/// </summary>
public sealed partial class MainForm
{
    /// <summary>開発用: 見本だけ、画面の文字の書体を変える（GOKKO_MAIN_FONT。ふつうに起動したときは使わない）。</summary>
    internal static string? PreviewFont;

    internal static void SavePreview(string path)
    {
        PreviewFont = Environment.GetEnvironmentVariable("GOKKO_MAIN_FONT") is { Length: > 0 } f ? f : null;
        var config = new ClientConfig { TrainNumber = "1215A" };
        using var form = new MainForm(config, ShareMode.Shared, new CrewSession("00000000", ""), CrewRole.Driver) { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, 0) };
        form._previewMode = true;
        form.Show();
        Application.DoEvents();

        // 見本の値（サーバーにつながっていないので、表と上の段は手で入れる）
        SetText(form._clockTitle, "時刻　12:51:44");
        SetText(form._infoLabel, "現在地　駒野〜赤山町");
        form._serverLamp.LampColor = Mon.Ok;
        form._gameLamp.LampColor = Mon.Ok;
        form._linkLamp.LampColor = Mon.Wait;
        form._routeTab.Enabled = true;
        form._routeMessage.Text = "番線は、手前の駅を通過するまで選べます";
        form.UpdatePlan(
        [
            new StationPlanView { StationId = "a", Name = "赤山町", StopType = "停車", Track = 2, TrackOptions = [1, 2], TrackSource = "ダイヤ", Status = "開通" },
            new StationPlanView { StationId = "b", Name = "江ノ原", StopType = "通過", Track = 1, TrackOptions = [1, 2], TrackSource = "選択", Status = "先行列車待ち" },
            new StationPlanView { StationId = "c", Name = "大道寺", StopType = "停車", Track = 3, TrackOptions = [3], TrackSource = "ダイヤ", Locked = true, Status = "未構成" },
            new StationPlanView { StationId = "d", Name = "館浜", StopType = "終着", Track = 4, TrackOptions = [4], TrackSource = "ダイヤ", Status = "未構成" }
        ]);
        form._departButton.Enabled = true;
        form._departButton.BackColor = Mon.Green;
        form._incidentLamp.LampColor = Mon.Red;
        form._incidentLabel.ForeColor = Mon.Red;
        form._incidentLabel.Text = "◆ 赤山町1号踏切\n　踏切支障（12:48:10）";
        form._restoreButton.Enabled = true;
        form._restoreButton.BackColor = Mon.Red;
        var shots = new List<Bitmap>();
        void Shot()
        {
            Application.DoEvents();
            var bmp = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
            shots.Add(bmp);
        }

        for (var i = 0; i < form._pages.Count; i++)
        {
            form.ShowPage(i);
            if (i == form._trainPage)
            {
                form._trainBox.Text = "回1215A";
                form.ShowMessage("列車番号を 1215A に確定しました"); // お知らせは、あるときだけ出る（見本では運行設定の画面だけ）
            }

            Shot();
            if (i == form._trainPage)
            {
                form._messageShown = false;
                form.UpdateBar();
            }
        }

        // 画像に写すと重なり順が反映されないので、重ねたポップは別に写して上に重ねる
        void Overlay(Control popup)
        {
            using var pop = new Bitmap(popup.Width, popup.Height);
            using var g = Graphics.FromImage(shots[^1]);
            popup.DrawToBitmap(pop, new Rectangle(0, 0, popup.Width, popup.Height));
            var at = popup.PointToScreen(Point.Empty);
            g.DrawImage(pop, at.X - form.Left, at.Y - form.Top);
        }

        // 特発のポップ（どの画面の上にも重ねて出す）
        form.ShowPage(form._routePage);
        form.ShowIncidentPopup(true);
        Shot();
        Overlay(form._incidentPopup);
        form.ShowIncidentPopup(false);

        // 説明のポップ（［説明］キー）と、特発を閉じたあとの［特発］キー
        form.ShowPage(form._trainPage);
        form._incidentKey.Visible = true;
        form.ShowHelp(true);
        Shot();
        Overlay(form._helpPopup);
        form.ShowHelp(false);
        form._incidentKey.Visible = false;

        // 在線の報告を受け付けていないとき（理由を赤字で出し、［確認］を出す）
        form.ShowPage(form._routePage);
        form._routeMessage.Text = RouteMessageText("出現待ち: ワープの疑い: 1215A の在線が 駒野2番線 に残っています（その在線の番線で始めると引き継げます）");


        form._routeMessage.ForeColor = Mon.Red;
        form._routeMessageRow.Height = 2 * form.Font.Height + 10;
        form._ignoreAppearButton.Width = Math.Max(130, TextRenderer.MeasureText(form._ignoreAppearButton.Text, form._ignoreAppearButton.Font).Width + 20);
        form._ignoreAppearButton.Visible = true;
        Application.DoEvents();
        var rejected = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(rejected, new Rectangle(0, 0, form.Width, form.Height));
        shots.Add(rejected);

        // X線入換: 止まっていて押せるとき（出発要求の右に橙のキー）と、入換で動かしている途中（2行の表示と［取消］）
        form._ignoreAppearButton.Visible = false;
        form._routeMessage.ForeColor = Mon.Caption;
        form._routeMessageRow.Height = form.Font.Height + 8;
        form._routeMessage.Text = "番線は、手前の駅を通過するまで選べます";
        form.ApplyShunt("X線入換", true, false);
        Shot();
        form._routeMessage.Text = "X線入換: シナリオを終了して、藤江2番線のシナリオを始めてください（在線はX線に残します）";
        form.ApplyShunt("X線入換中\nシナリオを終了", false, true);
        Shot();

        const int perRow = 3;
        var w = shots[0].Width;
        var h = shots[0].Height;
        var rows = (shots.Count + perRow - 1) / perRow;
        using var all = new Bitmap(perRow * (w + 8) + 8, rows * (h + 8) + 8);
        using (var g = Graphics.FromImage(all))
        {
            g.Clear(Color.FromArgb(200, 200, 200));
            for (var i = 0; i < shots.Count; i++) g.DrawImage(shots[i], 8 + i % perRow * (w + 8), 8 + i / perRow * (h + 8));
        }

        all.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        foreach (var b in shots) b.Dispose();
        form._closing = true;
        Environment.Exit(0); // 無線・ゲームの見張りなどは止めずに、そのまま終わる
    }

    /// <summary>見本を作っている間は、0.5秒ごとの表示の書き換えで見本の値を消さない。</summary>
    private bool _previewMode;
}

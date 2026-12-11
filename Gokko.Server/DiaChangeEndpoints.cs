using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 運転整理の記録（通常ダイヤからの変更。DiaChangeLog）と、発行した通告（DiaNotices）を読む窓口。
/// 司令用管理画面・管理画面・司令員の画面のグループ（認証はグループのもの）に足す。
/// </summary>
public static class DiaChangeEndpoints
{
    public static void MapDiaChanges(this RouteGroupBuilder g)
    {
        // day（yyyy-MM-dd。省くと今の運転日）の記録を古い順に。記録のある運転日の一覧も返す
        g.MapGet("/dia-changes", (string? day, DiaChangeLog log) =>
        {
            var d = string.IsNullOrWhiteSpace(day) ? DiaChangeLog.DayOf(DateTime.UtcNow) : day.Trim();
            return Results.Ok(new { day = d, days = log.Days(), ops = log.OfDay(d).Select(DiaChangeLog.View) });
        });

        // 通告の下書き（まとめているものは期限までの秒つき、出せるものは始めの指示 → 最後の指示）。送信・取消の口はのちの段階
        g.MapGet("/dia-notice-drafts", (DiaNoticeDrafts drafts) => Results.Ok(drafts.View(DateTime.UtcNow)));

        // 発行した通告（運転通告券・運転通告書の文面つき）。day（省くと今の運転日）、train（その列車あてだけ）、station（その駅あてだけ。駅ID）。
        // タブレットの運転通告券（D4）・信号制御盤の FAX（D5）があとで使う。通告のある運転日の一覧も返す
        g.MapGet("/dia-notices", (string? day, string? train, string? station, DiaChangeLog log) =>
        {
            var d = string.IsNullOrWhiteSpace(day) ? DiaChangeLog.DayOf(DateTime.UtcNow) : day.Trim();
            var t = string.IsNullOrWhiteSpace(train) ? null : RailData.NormalizeTrain(train.Trim());
            var s = string.IsNullOrWhiteSpace(station) ? null : station.Trim();
            return Results.Ok(new { day = d, days = log.NoticeDays(), notices = log.NoticesOfDay(d, t, s).Select(DiaNotices.View) });
        });

        // 通告を番号で1つ（"261205-01"）
        g.MapGet("/dia-notices/{number}", (string number, DiaChangeLog log) =>
            log.Notice(number.Trim()) is { } n ? Results.Ok(DiaNotices.View(n)) : Results.NotFound(new { message = $"通告 {number} はありません" }));

        // 発行を待たせている下書き（D6。司令員の出勤中に出た下書きを、司令員が「発行」「発行しない」から選ぶ）。
        // onDuty: 司令員が出勤中か（退勤すると、待っている下書きは数秒で発行される）
        // issuer: いま［発行］を押したら通告に出る発行者（司令員の名前。分からなければ「館浜司令」）
        g.MapGet("/dia-notice-waiting", (HttpRequest req, DiaNotices notices, CrewRoster crew) =>
            Results.Ok(new { onDuty = !AutoInstructionRule.MayOverridePerson(crew), issuer = IssuerOf(req, crew) ?? DiaNotice.Issuer, waiting = notices.WaitingView() }));
        // 司令員が［発行］を押した: 発行者はその司令員の名前（IssuerOf）
        g.MapPost("/dia-notice-waiting/{id:long}/issue", (long id, HttpRequest req, DiaNotices notices, CrewRoster crew) =>
            notices.IssueWaiting(id, IssuerOf(req, crew)) is { } n ? Results.Ok(new { ok = true, notice = DiaNotices.View(n) }) : Results.NotFound(new { message = "その下書きはありません" }));
        g.MapPost("/dia-notice-waiting/{id:long}/discard", (long id, DiaNotices notices) =>
            notices.DiscardWaiting(id) ? Results.Ok(new { ok = true }) : Results.NotFound(new { message = "その下書きはありません" }));
    }

    /// <summary>
    /// 通告を手で出した司令員の名前（名簿のユーザー名）。ログインの合い札（X-Crew-Token）の人が司令員ならその人。
    /// 合言葉・管理の鍵で開いた画面（誰か分からない）なら、出勤中の司令員が1人だけのときその人。分からなければ null（発行者は「館浜司令」）。
    /// </summary>
    public static string? IssuerOf(HttpRequest req, CrewRoster crew)
    {
        if (crew.CrewIdOf(req) is { } id && crew.HasRole(id, CrewRoster.DispatcherRole) && crew.NameOf(id) is { } me) return me;
        var onDuty = crew.RoleAttendees().FirstOrDefault(r => r.Role == CrewRoster.DispatcherRole).People;
        return onDuty is { Count: 1 } && !string.IsNullOrWhiteSpace(onDuty[0].Name) ? onDuty[0].Name.Trim() : null;
    }

    /// <summary>
    /// 通告の履歴（notice-history.html。メニューのタイル）。合言葉もログインもなしで誰でも見られる。見るだけ。
    /// day（yyyy-MM-dd。省くと今の運転日）の通告を新しい順に、運転通告券・運転通告書の文面と、運転通告券の受領（名前・時刻）をつけて返す。
    /// 通告のある運転日の一覧（days）も返す。列車・駅のしぼり込みは画面でする（1日の通告は多くない）。社員番号は出さない
    /// </summary>
    public static void MapNoticeHistory(this WebApplication app)
    {
        app.MapGet("/api/notice-history", (string? day, DiaChangeLog log) =>
        {
            var today = DiaChangeLog.DayOf(DateTime.UtcNow);
            var d = string.IsNullOrWhiteSpace(day) ? today : day.Trim();
            if (!DateOnly.TryParseExact(d, "yyyy-MM-dd", out _)) return Results.BadRequest(new { message = "運転日が正しくありません" });
            var receipts = log.ReceiptsOfDay(d).ToLookup(r => r.Number);
            static string Hm(string? t) => t is { Length: >= 5 } ? t[..5] : t ?? "";
            return Results.Ok(new
            {
                day = d, today, days = log.NoticeDays(),
                notices = log.NoticesOfDay(d).OrderByDescending(n => n.Seq).Select(n => new
                {
                    notice = DiaNotices.View(n),
                    receipts = receipts[n.Number].OrderBy(r => r.Utc).Select(r => new
                    {
                        name = r.CrewName.Length > 0 ? r.CrewName : "（名前なし）", train = r.Train, gameTime = Hm(r.GameTime), at = r.Utc
                    })
                })
            });
        });
    }
}

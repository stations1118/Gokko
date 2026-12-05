using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 運転整理の記録（通常ダイヤからの変更。DiaChangeLog）を読む窓口。確かめ用の一覧だけで、通告書の形はのちの段階で決める。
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
    }
}

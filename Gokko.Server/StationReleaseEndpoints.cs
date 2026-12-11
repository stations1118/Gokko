using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 駅扱いの開放（StationRelease）の様子を、人間卒業モードの画面（tid.html?ctc=区間ID）に返す。FAX のない画面なので、許可の通告はここで受け取る。
/// </summary>
public static class StationReleaseEndpoints
{
    public static void MapStationRelease(this WebApplication app)
    {
        // 区間の開放の様子。state: "pending"（自動の進路が解けるのを待っている）・"auto"（司令員不在で開放した）・"manual"（司令員が許可した）・null（未申請など）
        // onDuty: 司令員が出勤中か（出勤中は司令員が手で許可する）。notice: 開放の許可の運転通告書（自動で開放したときだけ）
        app.MapGet("/api/relay/graduate/{section}/release", (string section, StationRelease release, CentralControl central, CrewRoster crew, DiaChangeLog log) =>
        {
            if (GraduateSections.Get(section) is not { } sec) return Results.NotFound(new { message = "その区間はありません" });
            var auto = release.SectionStateOf(sec.Id);
            var state = auto ?? (central.GraduateSectionAllowed(sec.Id) ? "manual" : null);
            var notice = release.NoticeOf(sec.Id) is { } no ? log.Notice(no) : null;
            return Results.Ok(new
            {
                section = sec.Id, name = sec.Name, state, onDuty = !AutoInstructionRule.MayOverridePerson(crew),
                notice = notice == null ? null : new
                {
                    number = notice.Number, title = notice.Title, issued = notice.Issued, issuer = notice.IssuerLabel, label = notice.Label,
                    lines = notice.Lines.Select(l => l.Letter).ToList()
                }
            });
        });
    }
}

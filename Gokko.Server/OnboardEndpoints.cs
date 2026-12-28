using Gokko.Common;
using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 乗務タブレット（tablet.html。スマホでも）から放送装置を扱う（車内・車外・連絡の入・切）。
/// ヘッダー X-Crew-Token（ログインの合い札）の人が、PC のクライアントで運転士・車掌として乗っている列車の放送装置を扱う。
/// PC のクライアントで駅係員として立っている人は、駅係員の放送（勤務駅・担当ホーム、「放送」のボタン1つ、放送範囲のスイッチ）を扱う。
/// 声は PC のマイクから送るか、スマホのマイク（/onboard-phone）から送る。
/// </summary>
public static class OnboardEndpoints
{
    public sealed record OnboardPressRequest(string? Action);

    private const string NotAboard = "PC のクライアントで、運転士か車掌として列車に乗るか、駅係員として立つと使えます";

    public static void MapOnboardEndpoints(this WebApplication app)
    {
        // 駅係員が立てるホームの一覧（PC のクライアントの駅係員の画面が、参加したときに読む）
        app.MapGet("/api/station-platforms", (StationStaffs staffs, GameData data) =>
        {
            var list = staffs.StationList();
            // 駅番号（「TH76」の 76）。トランシーバーのチャンネルになる
            foreach (var s in list)
                s.Number = int.TryParse(new string((data.Line.StationIdByName(s.Name) ?? "").Where(char.IsDigit).ToArray()), out var n) ? n : 0;
            return Results.Ok(list);
        });

        var g = app.MapGroup("/api/tid/onboard");

        // 今の状態（乗っていなければ aboard = false）
        g.MapGet("", (HttpRequest http, CrewRoster crew, OnboardAudio onboard, StationStaffs staffs) =>
        {
            if (crew.CrewIdOf(http) is not { } id)
                return CrewAuth.LoginRequired();
            return Results.Ok(View(id, onboard, staffs));
        });

        // ボタンを押した（車内・車外・連絡のどれか。押すたびに入・切。どれか1つ）
        g.MapPost("", (HttpRequest http, OnboardPressRequest req, CrewRoster crew, OnboardAudio onboard, StationStaffs staffs) =>
        {
            if (crew.CrewIdOf(http) is not { } id)
                return CrewAuth.LoginRequired();
            if (onboard.TalkerOf(id) is not { } conn)
                return Results.BadRequest(new { message = NotAboard });
            var result = onboard.Press(conn, req.Action ?? "");
            return Results.Ok(new { ok = result.Ok, message = result.Message, state = View(id, onboard, staffs) });
        });
    }

    private static object View(string crewId, OnboardAudio onboard, StationStaffs staffs)
    {
        if (onboard.TalkerOf(crewId) is not { } conn || onboard.ViewOf(conn) is not { } st)
            return new { aboard = false, message = NotAboard };
        if (st.Role == CrewRole.StationStaff)
        {
            // 駅係員: 担当ホームと放送範囲のスイッチ、「放送」の入・切、スマホのマイク
            var (platform, targets, target) = staffs.Describe(conn);
            return new
            {
                aboard = true, staff = true,
                train = platform.Length > 0 ? platform : "担当ホームを選んでください",
                role = "駅係員",
                station = st.Broadcast == OnboardChannel.Station,
                inside = false, outside = false, intercom = false,
                phoneMic = st.PhoneMic,
                otherBroadcast = "",
                targets = targets.Select(t => new { number = t.Number, text = t.Text, name = t.Name }).ToList(),
                target,
                platformId = platform,
                stations = staffs.StationList().Select(s => new { name = s.Name, platforms = s.Platforms.Select(p => new { id = p.Id, name = p.Name }) }),
                members = new List<string>()
            };
        }

        var broadcaster = st.Members.FirstOrDefault(m => m.Id == st.BroadcasterId);
        return new
        {
            aboard = true,
            train = st.TrainNumber,
            role = st.Role == CrewRole.Conductor ? "車掌" : "運転士",
            inside = st.Broadcast == OnboardChannel.Inside && st.BroadcasterId == conn,
            outside = st.Broadcast == OnboardChannel.Outside && st.BroadcasterId == conn,
            intercom = st.Intercom,
            phoneMic = st.PhoneMic,
            otherBroadcast = st.Broadcast != OnboardChannel.None && st.BroadcasterId != conn
                ? $"{broadcaster?.Label ?? ""}が{(st.Broadcast == OnboardChannel.Outside ? "車外" : "車内")}放送を流しています" : "",
            members = st.Members.Select(m => m.Label + (m.Intercom ? "（連絡 入）" : "")).ToList()
        };
    }
}

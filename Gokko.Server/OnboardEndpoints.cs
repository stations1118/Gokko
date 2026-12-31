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
    public sealed record StationEmergencyRequest(string? Action, string? Station);

    private const string NotAboard = "PC のクライアントで、運転士か車掌として列車に乗るか、駅係員として立つと使えます";

    public static void MapOnboardEndpoints(this WebApplication app)
    {
        // 駅係員が立てるホームの一覧（PC のクライアントの駅係員の画面が、参加したときに読む）
        app.MapGet("/api/station-platforms", (StationStaffs staffs, GameData data) =>
        {
            var list = staffs.StationList();
            foreach (var s in list)
                s.Number = StationNumber(data, s.Name);
            return Results.Ok(list);
        });

        // 駅係員のスマホ（station.html）の非常停止ボタン。PC のクライアントで駅係員として立っている人の操作として扱う
        app.MapGet("/api/tid/station-emergency", (HttpRequest http, CrewRoster crew, StationStaffs staffs, StationEmergency emergency, GameData data) =>
            crew.CrewIdOf(http) is { } id ? Results.Ok(EmergencyView(id, staffs, emergency, data)) : CrewAuth.LoginRequired());
        app.MapPost("/api/tid/station-emergency", (HttpRequest http, StationEmergencyRequest req, CrewRoster crew, StationStaffs staffs,
            StationEmergency emergency, GameData data, StateBroadcaster broadcaster) =>
        {
            if (crew.CrewIdOf(http) is not { } id) return CrewAuth.LoginRequired();
            if (staffs.ConnectionOfCrew(id) is not { } conn)
                return Results.BadRequest(new { message = "PC のクライアントで、駅係員として立つと使えます" });
            var result = req.Action == "release" ? emergency.Release(conn, req.Station ?? "", false) : emergency.Press(conn);
            broadcaster.Trigger();
            return Results.Ok(new { ok = result.Ok, message = result.Message, state = EmergencyView(id, staffs, emergency, data) });
        });

        // 出勤簿の駅係員の一覧。ログインした乗務員だけに、名前・担当駅・ホーム・時刻を返す
        app.MapGet("/api/tid/station-staff", (HttpRequest http, CrewRoster crew, StationStaffs staffs) =>
            crew.CrewIdOf(http) == null ? CrewAuth.LoginRequired()
                : Results.Ok(staffs.List().Select(s => new { name = crew.NameOf(s.CrewId) ?? "（名前なし）", station = s.Station, platform = s.Platform, since = s.Since })));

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

    /// <summary>駅番号（「TH76」の 76）。トランシーバーのチャンネルになる。</summary>
    private static int StationNumber(GameData data, string name) =>
        int.TryParse(new string((data.Line.StationIdByName(name) ?? "").Where(char.IsDigit).ToArray()), out var n) ? n : 0;

    private static object EmergencyView(string crewId, StationStaffs staffs, StationEmergency emergency, GameData data)
    {
        if (staffs.ConnectionOfCrew(crewId) is not { } conn) return new { staff = false };
        var station = staffs.PlaceOf(conn).Station;
        return new
        {
            staff = true, station, number = StationNumber(data, station),
            emergencies = emergency.ViewFor(conn).Select(x => new { station = x.Station, label = x.Label }).ToList()
        };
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

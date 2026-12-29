using System.Net.Http.Json;
using System.Text.Json;
using Gokko.Common;
using Microsoft.AspNetCore.SignalR.Client;

namespace Gokko.Tests;

/// <summary>
/// 試験で走らせる場面。時間帯（始める時刻・長さ）と、途中で入れる司令員の操作の並び。
/// 操作は、始めてからのロープレ時刻の分（At）になったら、司令用管理画面と同じ API で入れる。
/// 場面を足すときは、<see cref="All"/> に足す。直したバグの場面も、ここに足す。
/// </summary>
/// <param name="KnownIssue">
/// まだ直していない既知の不具合を再現する場面なら、その説明。破った決まりは「分かっている」として出し、試験は落とさない。
/// 直って破らなくなったら、試験が知らせるので、この説明を外す（外すと、次に破ったときに落ちる）。
/// </param>
/// <param name="Expected">
/// 場面がわざと起こす破り（決まりの名前と列番。列番 "*" はどの列車でも）。わざと列車を遅らせて消す場面の「詰まりで消した」など。
/// 結果には「場面の見込みどおり」と出し、試験は落とさない。場面の確かめ（Step の中の例外）で、起きたことは別に確かめる。
/// </param>
public sealed record Scenario(string Name, string Slice, int Minutes, string About, List<Step> Steps, string? KnownIssue = null,
    List<(string Rule, string Train)>? Expected = null, Action<string>? PrepareData = null)
{
    /// <summary>記録を置くフォルダの名前。</summary>
    public string Folder => Slice.Replace(":", "") + (Steps.Count > 0 ? "-" + Name : "");

    /// <summary>ダイヤどおり（何も操作しない）の時間帯: 朝の出庫・朝ラッシュ・昼・夕ラッシュ・夜の入庫。</summary>
    private static readonly string[] PlainSlices = ["05:00", "07:30", "12:00", "17:30", "22:30"];

    public static Scenario Plain(string slice, int minutes) => new("ダイヤどおり", slice, minutes, "何も操作しない", new());

    /// <summary>既定で走らせる場面。</summary>
    public static List<Scenario> All(int minutes)
    {
        var list = PlainSlices.Select(s => Plain(s, minutes)).ToList();
        list.AddRange(Operations());
        list.Add(TokuhatsuCancel());
        list.Add(TokuhatsuChain());
        list.Add(CrossingStop());
        list.Add(GroupCancel());
        list.Add(GroupSwap());
        list.Add(FromTrackChanged());
        list.Add(GroupCutContinue());
        list.Add(AcrossFour());
        list.Add(CrossingProtect(false));
        list.Add(CrossingProtect(true));
        list.Add(KintaiRoles());
        list.Add(HandoverScenario.Create());
        list.Add(ConductorProtectionScenario.Create());
        return list;
    }

    /// <summary>
    /// 勤怠管理の入り方は役職で決まる（2026-12-08）。
    /// ・司令員の役職があれば、出勤しなくても勤怠管理（/api/kintai）を開ける。開いても司令員の出勤にはならない（司令員がいる扱いにならない）
    /// ・役職のない人は開けない
    /// ・管理者の役職があれば、ログインだけで乗務員タブ（/api/crewadmin: 申請・役職など）を扱える。司令員は扱えない
    /// ・管理者は、ほかの人に管理者の役職を付け外しできる
    /// </summary>
    private static Scenario KintaiRoles()
    {
        static bool B(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        async Task<bool> Refused(Driver d, string token, HttpMethod method, string path, object? body)
        {
            try { await (path.StartsWith("/api/crewadmin/") ? d.CrewOnlyCallAsync(token, method, path, body) : d.CrewCallAsync(token, method, path, body)); return false; }
            catch (InvalidOperationException) { return true; }
        }
        var steps = new List<Step>
        {
            new(0.2, "司令員・管理者・役職なしの乗務員でログインし、勤怠管理と乗務員タブの口を呼ぶ", async d =>
            {
                if (await d.DispatcherOnDutyAsync()) throw new InvalidOperationException("場面の始めから司令員が出勤しています（場面の前提が変わった）");
                var disp = await d.CrewTokenAsync("試験の司令員（出勤しない）", "司令員");
                var mgr = await d.CrewTokenAsync("試験の管理者", "管理者");
                var none = await d.CrewTokenAsync("試験の役職なし");

                var k = await d.CrewCallAsync(disp, HttpMethod.Get, "/api/kintai/crew", null);
                if (B(k, "full") || !B(k, "dutyEdit")) throw new InvalidOperationException("司令員のログインの勤怠管理が、乗務員タブなし・行路表ありになっていません");
                if (await d.DispatcherOnDutyAsync()) throw new InvalidOperationException("勤怠管理を開いただけで、司令員が出勤した扱いになりました");
                d.Log("司令員の役職だけ（出勤なし）で勤怠管理を開けた。司令員は出勤していない扱いのまま");
                if (!await Refused(d, disp, HttpMethod.Get, "/api/crewadmin/crew/applications", null))
                    throw new InvalidOperationException("司令員のログインで、乗務員タブの口（申請の一覧）が開けました");
                if (!await Refused(d, none, HttpMethod.Get, "/api/kintai/crew", null))
                    throw new InvalidOperationException("役職のない人が勤怠管理を開けました");

                var m = await d.CrewCallAsync(mgr, HttpMethod.Get, "/api/kintai/crew", null);
                if (!B(m, "full") || B(m, "keyed")) throw new InvalidOperationException("管理者のログインの勤怠管理が、乗務員タブあり・管理キーなしになっていません");
                await d.CrewOnlyCallAsync(mgr, HttpMethod.Get, "/api/crewadmin/crew/applications", null);
                var noneId = (await d.CrewCallAsync(none, HttpMethod.Get, "/api/tid/crew/me", null)).GetProperty("id").GetString();
                await d.CrewOnlyCallAsync(mgr, HttpMethod.Post, "/api/crewadmin/crew/roles", new { id = noneId, role = "管理者", on = true });
                await d.CrewOnlyCallAsync(none, HttpMethod.Get, "/api/crewadmin/crew/applications", null);
                await d.CrewOnlyCallAsync(mgr, HttpMethod.Post, "/api/crewadmin/crew/roles", new { id = noneId, role = "管理者", on = false });
                if (!await Refused(d, none, HttpMethod.Get, "/api/crewadmin/crew/applications", null))
                    throw new InvalidOperationException("管理者の役職を外したのに、乗務員タブの口が開けます");
                if (await d.DispatcherOnDutyAsync()) throw new InvalidOperationException("管理者の操作のあと、司令員が出勤した扱いになりました");
                d.Log("管理者のログインで乗務員タブの口を使え、ほかの人に管理者を付け外しできた");
            })
        };
        return new Scenario("勤怠管理の入り方（役職）", "23:00", 2,
            "司令員の役職があれば出勤しなくても勤怠管理を開け、開いても司令員の出勤にならない。役職がなければ開けない。管理者はログインだけで乗務員タブを扱え、管理者を付け外しできる", steps);
    }

    /// <summary>
    /// 臨時列車のグループの運休（運転課で作り、司令用管理画面で適用する。ユーザーが決めた。2026-12-05）。
    /// 12:06〜12:14 に出る所定の列車 A を全区間の運休、12:04〜12:12 に出る別の運行の列車 B を途中の停車駅 X から先の運休（打ち切り）にする。
    /// 確かめること: 確かめ（/check）の運休の一覧に、A・B と、運行番号でつながる後の列車（元の列車つき）が出る。適用したあと、A と A の後の列車は
    /// 自動運転で出ない。B は X まで走る（出る）。タブレットに「運休」「X から先 運休」と出て、運休の区間の駅に印が付く。
    /// 取り消すと運休が外れ、運転整理の記録に、A の運休の入れ・外しが出所「司令員」・操作 temptrains で残り、外しが入れの記録の番号を指す。
    /// 後の列車の記録には「の運休で」が付く。
    /// </summary>
    private static Scenario GroupCancel()
    {
        string? token = null, groupId = null, a = null, b = null, bAt = null, bAtName = null;
        var aGone = new HashSet<string>();   // A と、運行番号でつながって運休になる列車
        var bFollow = new HashSet<string>(); // B の運休で運休になる列車
        var bSeen = false;
        var bDep = 0.0;

        static double Sec(string? t) => Rules.TryParseTime(t ?? "", out var s) ? s : -1;
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        object Trains() => new[]
        {
            new { number = a, cancel = "全", cancelAt = "", unyo = "", type = "", stops = Array.Empty<object>() },
            new { number = b, cancel = "先", cancelAt = bAt ?? "", unyo = "", type = "", stops = Array.Empty<object>() }
        };

        var steps = new List<Step>
        {
            new(0.2, "運転課課長代理・司令員の乗務員を作り、運休にする列車を選ぶ", async d =>
            {
                token = await d.CrewTokenAsync("試験の運転課", "運転課課長代理", "司令員");
                var plan = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/plan", null);
                var trains = plan.GetProperty("trains").EnumerateArray().Where(t => !t.GetProperty("trial").GetBoolean() && S(t, "unyo") != null).ToList();
                double First(JsonElement t) => Sec(S(t.GetProperty("stops")[0], "dep"));
                bool Plain(JsonElement t) => !(S(t, "train") ?? "").StartsWith('解') && !(S(t, "train") ?? "").StartsWith('連') && !(S(t, "train") ?? "").StartsWith('回');
                var ta = trains.Where(t => Plain(t) && S(t, "turn") != null && First(t) >= Sec("12:06") && First(t) <= Sec("12:14")).OrderBy(First).First();
                a = S(ta, "train");
                var tb = trains.Where(t => Plain(t) && S(t, "unyo") != S(ta, "unyo") && First(t) >= Sec("12:04") && First(t) <= Sec("12:12")
                    && t.GetProperty("stops").EnumerateArray().Skip(1).SkipLast(1).Count(s => S(s, "stop") == "停") >= 2).OrderBy(First).First();
                b = S(tb, "train");
                bDep = First(tb);
                var mids = tb.GetProperty("stops").EnumerateArray().Skip(1).SkipLast(1).Where(s => S(s, "stop") == "停").ToList();
                bAt = S(mids[mids.Count / 2], "st");
                d.Log($"全区間の運休: {a}（運行 {S(ta, "unyo")}・後運用 {S(ta, "turn")}）、打ち切り: {b}（運行 {S(tb, "unyo")}）を {bAt} から先");
            }),
            new(0.4, "確かめの運休の一覧に、運行番号でつながる後の列車が出る。保存・申請・承認・適用する", async d =>
            {
                var chk = await d.CrewCallAsync(token!, HttpMethod.Post, "/api/untenka/check", new { trains = Trains() });
                if (chk.GetProperty("errors").GetArrayLength() > 0) throw new InvalidOperationException($"確かめで誤り: {chk.GetProperty("errors")}");
                foreach (var c in chk.GetProperty("cancels").EnumerateArray())
                {
                    var n = S(c, "number")!;
                    d.Log($"運休: {n} {S(c, "text")}{(S(c, "by") is { } by ? $"（{by} の運休で）" : "")}");
                    if (n == a || S(c, "by") == a) aGone.Add(n);
                    if (S(c, "by") == b) bFollow.Add(n);
                    if (n == b) bAtName = S(c, "text");
                }
                if (aGone.Count < 2) throw new InvalidOperationException($"{a} の運休で、運行番号でつながる後の列車が運休になっていません（{string.Join("・", aGone)}）");
                if (bAtName == null || !bAtName.EndsWith("から先を運休")) throw new InvalidOperationException($"{b} の運休が「から先を運休」になっていません: {bAtName}");
                var saved = await d.CrewCallAsync(token!, HttpMethod.Post, "/api/untenka/groups", new { name = "試験の運休", trains = Trains() });
                groupId = S(saved, "id");
                await d.CrewCallAsync(token!, HttpMethod.Post, "/api/untenka/act", new { id = groupId, action = "submit" });
                await d.CrewCallAsync(token!, HttpMethod.Post, "/api/untenka/act", new { id = groupId, action = "approve" });
                await d.CrewCallAsync(token!, HttpMethod.Post, "/api/dia/temptrains", new { id = groupId, action = "apply" });
                d.Log($"グループ {groupId} を適用した（運休 {aGone.Count + bFollow.Count + 1}本）");
            })
        };
        for (var m = 1.0; m <= 18; m += 1)
            steps.Add(new(m, "運休の列車が自動運転で出ていない", async d =>
            {
                var ai = (await d.AiTrainsAsync()).Select(Rules.ShownTrain).ToHashSet();
                var bad = aGone.Where(ai.Contains).ToList();
                if (bad.Count > 0) throw new InvalidOperationException($"運休にした列車が自動運転で出ています: {string.Join("・", bad)}");
                if (ai.Contains(b!)) bSeen = true;
            }));
        steps.Add(new(19, "打ち切りの列車は走り、タブレットに運休が出る", async d =>
        {
            // B は打ち切りの駅まで走る（運休の区間の前は出す）。12:20 より前に出る列車なので、見ているはず
            if (!bSeen && bDep < Sec("12:16")) throw new InvalidOperationException($"打ち切りにした {b} が自動運転で出ていません（打ち切りの駅までは走るはず）");
            var ta = await d.CrewCallAsync(token!, HttpMethod.Get, $"/api/tid/tablet?train={Uri.EscapeDataString(a!)}", null);
            if (!ta.TryGetProperty("cancel", out var ca) || ca.ValueKind != JsonValueKind.Object || S(ca, "text") != "運休")
                throw new InvalidOperationException($"{a} のタブレットに「運休」が出ていません");
            if (ta.GetProperty("stops").EnumerateArray().Any(s => !s.GetProperty("cancelled").GetBoolean())) throw new InvalidOperationException($"{a} のタブレットで、運休の印のない駅があります");
            var tb = await d.CrewCallAsync(token!, HttpMethod.Get, $"/api/tid/tablet?train={Uri.EscapeDataString(b!)}", null);
            if (!tb.TryGetProperty("cancel", out var cb) || cb.ValueKind != JsonValueKind.Object || !(S(cb, "text") ?? "").EndsWith("から先 運休"))
                throw new InvalidOperationException($"{b} のタブレットに「から先 運休」が出ていません");
            var stops = tb.GetProperty("stops").EnumerateArray().ToList();
            if (stops[0].GetProperty("cancelled").GetBoolean() || !stops[^1].GetProperty("cancelled").GetBoolean())
                throw new InvalidOperationException($"{b} のタブレットの運休の印が、打ち切りの駅から先になっていません");
            d.Log($"タブレット: {a}「{S(ca, "text")}」、{b}「{S(cb, "text")}」（{b} は{(bSeen ? "走った" : "まだ出ていない")}）");
        }));
        steps.Add(new(20, "グループを取り消す", async d =>
        {
            await d.CrewCallAsync(token!, HttpMethod.Post, "/api/dia/temptrains", new { id = groupId, action = "cancel" });
            d.Log("グループを取り消した");
        }));
        steps.Add(new(21, "運休が外れ、運転整理の記録に入れ・外しが残る", async d =>
        {
            var ta = await d.CrewCallAsync(token!, HttpMethod.Get, $"/api/tid/tablet?train={Uri.EscapeDataString(a!)}", null);
            if (ta.TryGetProperty("cancel", out var ca) && ca.ValueKind == JsonValueKind.Object) throw new InvalidOperationException($"取り消しても {a} のタブレットに運休が出ています");
            var recs = (await d.DiaChangesAsync()).Where(c => c.Kind == "cancel").ToList();
            foreach (var c in recs.Where(c => c.Train == a || c.Train == b)) d.Log($"運転整理の記録: {c.Op} {c.Action} {c.SourceLabel} {c.Operation} {c.Text}");
            var set = recs.FirstOrDefault(c => c.Train == a && c.Action == "set");
            var clear = recs.FirstOrDefault(c => c.Train == a && c.Action == "clear");
            if (set == null || clear == null) throw new InvalidOperationException($"{a} の運休の入れ・外しの記録がありません");
            if (set.SourceKind != "dispatcher" || set.Operation != "temptrains") throw new InvalidOperationException($"{a} の運休の記録の出所・操作が違います: {set.SourceLabel} {set.Operation}");
            if (clear.BeforeOp != set.Op) throw new InvalidOperationException($"{a} の運休の外しの記録が、入れの記録（{set.Op}）を指していません（{clear.BeforeOp}）");
            var follow = aGone.First(n => n != a);
            if (!recs.Any(c => c.Train == follow && c.Action == "set" && c.Text.Contains($"{a} の運休で"))) throw new InvalidOperationException($"後の列車 {follow} の運休の記録に「{a} の運休で」がありません");
            if (!recs.Any(c => c.Train == b && c.Action == "set" && c.Station == bAt)) throw new InvalidOperationException($"{b} の打ち切りの運休の記録に駅がありません");

            await NoUntenkaNoticesAsync(d, recs, new[] { a!, follow, b! });
        }));

        return new Scenario("臨時列車のグループで運休", "12:00", 24,
            "所定の列車を全区間の運休と、途中の駅から先の運休（打ち切り）にしたグループを適用する。運行番号でつながる後の列車も出ず、打ち切りの列車はその駅まで走り、タブレットに運休が出る。取り消すと戻り、運転整理の記録に残る", steps);
    }

    /// <summary>
    /// 運転課の確かめ（参加者から上がった不具合2つ。2026-12-06）。
    /// ・前運用の列車の番線を変えたら、変えたあとの番線から臨時列車を出せる。
    /// ・通過する特急の臨時列車で、通過駅ごとに各駅停車の時分と比べて「所定の最速より短い」と出ない（止まる駅どうしの区間で比べる）。
    /// 前運用:
    /// 赤山町 1番線に着いて留置になる 2351 を3番線に変え、その車両で 臨2351（赤山町 3番線 → 大道寺）を出す。
    /// 番線の変え方は2つ: このグループで所定の列車の変更として変える、司令用管理画面（route/track）で変える。どちらも確かめで誤りが出ないこと。
    /// 変えなければ、今までどおり「1番線から出してください」の誤りになること。
    /// </summary>
    private static Scenario FromTrackChanged()
    {
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static double Sec(string? t) => Rules.TryParseTime(t ?? "", out var s) ? s : -1;
        static string Hms(double s) => $"{(int)(s / 3600) % 24:00}:{(int)(s / 60) % 60:00}:{(int)s % 60:00}";
        var steps = new List<Step>
        {
            new(0.2, "2351 の番線を3番線に変えて、臨2351 を3番線から出す（グループの中の変更・司令用管理画面の番線変更）", async d =>
            {
                var token = await d.CrewTokenAsync("試験の運転課", "運転課課長代理");
                var plan = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/plan", null);
                var trains = plan.GetProperty("trains").EnumerateArray().ToList();
                var b = trains.First(t => S(t, "train") == "2351");
                var bStops = b.GetProperty("stops").EnumerateArray().ToList();
                if (S(bStops[^1], "st") != "TH58" || bStops[^1].GetProperty("track").ToString() != "1")
                    throw new InvalidOperationException("2351 が赤山町1番線で終わる列車ではありません（場面の前提が変わった）");
                // 赤山町 → 大道寺の時刻は、同じ区間を走る所定の普通の時刻を写して、2351 が着いてからにずらす
                var src = trains.First(t => S(t, "type") == "普通" && t.GetProperty("stops").EnumerateArray().Select(s => S(s, "st")).ToList() is var ids
                    && ids.IndexOf("TH58") >= 0 && ids.IndexOf("TH65") > ids.IndexOf("TH58"));
                var ss = src.GetProperty("stops").EnumerateArray().ToList();
                int i0 = ss.FindIndex(s => S(s, "st") == "TH58"), i1 = ss.FindIndex(s => S(s, "st") == "TH65");
                var shift = Sec(S(bStops[^1], "arr")) + 600 - Sec(S(ss[i0], "dep"));
                string? T(string? t) => t == null ? null : Hms(Sec(t) + shift);
                var rinji = ss.Skip(i0).Take(i1 - i0 + 1).Select((s, k) => (object)new
                {
                    st = S(s, "st"), stop = k == 0 || k == i1 - i0 ? "停" : S(s, "stop"),
                    arr = k == 0 ? null : T(S(s, "arr")), dep = k == i1 - i0 ? null : T(S(s, "dep") ?? S(s, "arr")),
                    track = k == 0 ? 3 : s.GetProperty("track").ValueKind == JsonValueKind.Number ? s.GetProperty("track").GetInt32() : (int?)null
                }).ToList();
                object Rinji() => new { number = "臨2351", type = "普通", unyo = "90", label = "", dest = "大道寺", cars = b.TryGetProperty("cars", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 3,
                    turnHow = "なし", turnNext = "", turnVia = "", from = "2351", @base = false, stops = rinji };
                object BaseChange() => new { number = "2351", type = "普通", unyo = "", label = "", dest = "", cars = 0, turnHow = "", turnNext = "", turnVia = "", from = "", @base = true,
                    stops = bStops.Select((s, k) => (object)new { st = S(s, "st"), stop = S(s, "stop"), arr = S(s, "arr"), dep = S(s, "dep"),
                        track = k == bStops.Count - 1 ? 3 : s.GetProperty("track").ValueKind == JsonValueKind.Number ? s.GetProperty("track").GetInt32() : (int?)null }).ToList() };
                async Task<List<string>> Errors(params object[] ts)
                {
                    var chk = await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/check", new { trains = ts });
                    return chk.GetProperty("errors").EnumerateArray().Select(x => x.GetString()!).ToList();
                }
                bool Track(List<string> es) => es.Any(e => e.Contains("番線から出してください"));
                var none = await Errors(Rinji());
                d.Log($"番線を変えないとき: {string.Join(" / ", none.Where(e => e.Contains("番線")))}");
                if (!Track(none)) throw new InvalidOperationException("番線を変えていないのに、3番線から出す 臨2351 が誤りになりません");
                var inGroup = await Errors(BaseChange(), Rinji());
                d.Log($"グループの中で 2351 を3番線に変えたとき: {(inGroup.Count == 0 ? "誤りなし" : string.Join(" / ", inGroup))}");
                if (Track(inGroup)) throw new InvalidOperationException($"グループの中で 2351 を3番線に変えたのに、誤りになります: {string.Join(" / ", inGroup)}");
                await d.PostAsync("route/track", new { train = "2351", station = "TH58", track = 3 });
                var byPanel = await Errors(Rinji());
                d.Log($"司令用管理画面で 2351 を3番線に変えたとき: {(byPanel.Count == 0 ? "誤りなし" : string.Join(" / ", byPanel))}");
                if (Track(byPanel)) throw new InvalidOperationException($"司令用管理画面で 2351 を3番線に変えたのに、誤りになります: {string.Join(" / ", byPanel)}");
            })
        };
        steps.Add(new(0.4, "通過する臨時列車（どの種別でも）は、通過駅の時刻を割り振っても「所定の最速より短い」と出ない。本当に速すぎれば出る", async d =>
        {
            var token = await d.CrewTokenAsync("試験の運転課2", "運転課課長代理");
            var plan = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/plan", null);
            var bas = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/base", null);
            var zone = bas.GetProperty("stations").EnumerateArray().ToDictionary(x => S(x, "id")!, x => x.GetProperty("zone").GetInt32());
            // 種別ごとに、所定の列車でいちばん長く走るもの（通過駅が多い）を写す
            var srcs = new[] { "特急", "快急", "急行", "区急", "準急", "普通", "回送" }
                .Select(ty => plan.GetProperty("trains").EnumerateArray().Where(t => S(t, "type") == ty && !t.GetProperty("trial").GetBoolean())
                    .OrderByDescending(t => t.GetProperty("stops").GetArrayLength()).FirstOrDefault())
                .Where(t => t.ValueKind == JsonValueKind.Object).ToList();
            object Train(JsonElement src, double scale)
            {
            var ss = src.GetProperty("stops").EnumerateArray().ToList();
            int z0 = zone[S(ss[0], "st")!], z1 = zone[S(ss[^1], "st")!];
            var line = zone.Where(x => z0 < z1 ? x.Value >= z0 && x.Value <= z1 : x.Value <= z0 && x.Value >= z1).OrderBy(x => z0 < z1 ? x.Value : -x.Value).Select(x => x.Key).ToList();
            var known = ss.ToDictionary(x => S(x, "st")!, x => x);
                var t0 = Sec(S(ss[0], "dep"));
                double At(double t) => t0 + (t - t0) * scale;
                // 所定に載っている駅は所定の時刻（scale で縮める）、載っていない駅は通過にして、線が通る時刻を駅の位置で割り振る（画面の確かめと同じ。15秒単位）
                var pts = line.Select(id => (id, s: known.GetValueOrDefault(id))).ToList();
                var stops = new List<object>();
                for (var i = 0; i < pts.Count; i++)
                {
                    var (id, k) = pts[i];
                    var first = i == 0; var last = i == pts.Count - 1;
                    if (k.ValueKind == JsonValueKind.Object)
                    {
                        var stop = first || last ? "停" : S(k, "stop");
                        stops.Add(new { st = id, stop, arr = first ? null : S(k, "arr") is { } a ? Hms(At(Sec(a))) : null,
                            dep = last ? null : S(k, "dep") is { } dp ? Hms(At(Sec(dp))) : S(k, "arr") is { } a2 ? Hms(At(Sec(a2))) : null,
                            track = k.GetProperty("track").ValueKind == JsonValueKind.Number ? k.GetProperty("track").GetInt32() : (int?)null });
                        continue;
                    }
                    int p = i - 1, q = i + 1;
                    while (pts[p].s.ValueKind != JsonValueKind.Object) p--;
                    while (pts[q].s.ValueKind != JsonValueKind.Object) q++;
                    var ta = At(Sec(S(pts[p].s, "dep") ?? S(pts[p].s, "arr"))); var tb = At(Sec(S(pts[q].s, "arr") ?? S(pts[q].s, "dep")));
                    var tt = ta + (tb - ta) * (zone[id] - zone[pts[p].id]) / (double)(zone[pts[q].id] - zone[pts[p].id]);
                    stops.Add(new { st = id, stop = "通", arr = (string?)null, dep = Hms(Math.Round(tt / 15) * 15), track = (int?)null });
                }
                return new { number = "臨" + S(src, "train"), type = S(src, "type"), unyo = "96", label = "", dest = "", cars = 6, turnHow = "なし", turnNext = "", turnVia = "", from = "", @base = false, stops };
            }
            async Task<List<string>> Fast(JsonElement src, double scale)
            {
                var chk = await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/check", new { trains = new[] { Train(src, scale) } });
                return chk.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()!).Where(x => x.Contains("所定の最速")).ToList();
            }
            var bad = new List<string>();
            foreach (var src in srcs)
            {
                var same = await Fast(src, 1);
                d.Log($"{S(src, "type")}: 所定の {S(src, "train")} と同じ時分・通過駅は割り振り: 速すぎの知らせ {same.Count}件{(same.Count > 0 ? "（" + string.Join(" / ", same.Take(3)) + "）" : "")}");
                if (same.Count > 0) bad.Add($"{S(src, "type")} {string.Join(" / ", same.Take(3))}");
            }
            if (bad.Count > 0) throw new InvalidOperationException($"所定の列車と同じ時分なのに「所定の最速より短い」と出ます: {string.Join(" ／ ", bad)}");
            var fast = await Fast(srcs[0], 0.6);
            d.Log($"時分を6割に縮めたとき: 速すぎの知らせ {fast.Count}件（{string.Join(" / ", fast.Take(2))}）");
            if (fast.Count == 0) throw new InvalidOperationException("時分を6割に縮めても「所定の最速より短い」と出ません");
        }));
        steps.Add(new(0.6, "終夜の列車は、3時・6時・7時をまたいでも作れ、つなげる（時刻は3時〜翌3時の1周）。前後のおかしい時刻は断る", async d =>
        {
            var token = await d.CrewTokenAsync("試験の運転課3", "運転課課長代理");
            var plan = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/plan", null);
            // 折り返しでつながる所定の普通の組（X → Y。Y は X の発駅へ戻る）を、時刻だけずらして使う
            var all = plan.GetProperty("trains").EnumerateArray().Where(t => !t.GetProperty("trial").GetBoolean()).ToList();
            List<JsonElement> Ss(JsonElement t) => t.GetProperty("stops").EnumerateArray().ToList();
            string Ends(JsonElement s) => S(s, "st") + ":" + s.GetProperty("track");
            var (x, y) = all.Where(t => S(t, "type") == "普通").Select(t => (X: t, Y: all.FirstOrDefault(n => S(n, "train") == S(t, "turn"))))
                .First(p => p.Y.ValueKind == JsonValueKind.Object && S(p.Y, "type") == "普通" && Ends(Ss(p.X)[^1]) == Ends(Ss(p.Y)[0])
                    && S(Ss(p.X)[0], "st") == S(Ss(p.Y)[^1], "st") && Sec(S(Ss(p.X)[^1], "arr")) - Sec(S(Ss(p.X)[0], "dep")) is > 1500 and < 5400);
            object Train(JsonElement src, string number, double dep, string how, string next)
            {
                var ss = Ss(src);
                var shift = dep - Sec(S(ss[0], "dep"));
                string? T(string? t) => t == null ? null : Hms((Sec(t) + shift + 86400) % 86400);
                return new { number, type = "普通", unyo = "90", label = "", dest = "", cars = 4, turnHow = how, turnNext = next, turnVia = "", from = "", @base = false,
                    stops = ss.Select((s, i) => new { st = S(s, "st"), stop = i == 0 || i == ss.Count - 1 ? "停" : S(s, "stop"), arr = i == 0 ? null : T(S(s, "arr")),
                        dep = i == ss.Count - 1 ? null : T(S(s, "dep") ?? S(s, "arr")), track = s.GetProperty("track").ValueKind == JsonValueKind.Number ? s.GetProperty("track").GetInt32() : (int?)null }).ToList() };
            }
            async Task<List<string>> Errors(double dep, double dep2, bool overnight)
            {
                int nx = int.Parse(new string(S(x, "train")!.Where(char.IsDigit).ToArray())) % 2, ny = 1 - nx;
                var chk = await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/check",
                    new { trains = new[] { Train(x, $"臨{190 + nx}", dep, "発", $"臨{390 + ny}"), Train(y, $"臨{390 + ny}", dep2, "なし", "") }, overnight });
                return chk.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).Where(e => e.Contains("前の駅より早い") || e.Contains("着くより前")).ToList(); // 番線の誤りは、ここでは見ない
            }
            var run = Sec(S(Ss(x)[^1], "arr")) - Sec(S(Ss(x)[0], "dep"));
            // 境の5分前に着いて5分後に折り返す・境をまたいで走り15分後に着く
            foreach (var edge in new[] { 3, 4, 6, 7 })
                foreach (var arr in new[] { edge * 3600 - 300, edge * 3600 + 900 })
                    foreach (var overnight in new[] { true, false })
                        if (await Errors((arr - run + 86400) % 86400, arr + 600, overnight) is { Count: > 0 } bad)
                            throw new InvalidOperationException($"{edge}時をまたぐ{(overnight ? "終夜" : "ふだん")}の列車が断られます: {string.Join(" / ", bad.Take(3))}");
            if ((await Errors(10 * 3600, 10 * 3600 + run - 600, true)).Count == 0) throw new InvalidOperationException("着くより前に出る後運用が、断られません");
            d.Log("3時・4時・6時・7時をまたぐ列車とつなぎに、誤りは出ませんでした");
        }));
        return new Scenario("運転課の確かめ（前運用の番線・通過する列車の時分・終夜の時刻）", "23:00", 2,
            "赤山町1番線で留置になる 2351 を3番線に変え（グループの中の変更・司令用管理画面の番線変更）、その車両で 臨2351 を3番線から出せる。"
            + "種別ごとに所定の列車と同じ時分の臨時列車（通過駅は割り振り）を作ると「所定の最速より短い」と出ず、6割に縮めれば出る", steps);
    }

    /// <summary>
    /// 運休の列車に差し替える（運転課の臨時列車のグループ。ユーザーが決めた。2026-12-05）。
    /// 所定の列車 A を全区間の運休にし、運行番号でつながって運休になる A の後運用 F に、F の発駅で終わる別の運行の所定の列車 M の車両を回す。
    /// F とその後の運行は M の車両で走り（運行番号は M のもの）、M のもとの後運用 G は運休になる。取り消すと戻り、運転整理の記録に残る。
    /// </summary>
    /// <summary>
    /// 運転課で組んだ臨時列車のグループの運休・差し替えは、通告にしない（あらかじめ決めたダイヤ。ユーザーの指示）。
    /// 記録には出所「集中扱い（運転課の臨時列車）」で残り、下書きまでは出る（適用から20秒）が、通告（/api/admin/dia-notices）は出ないこと。
    /// </summary>
    private static async Task NoUntenkaNoticesAsync(Driver d, List<Driver.DiaChange> recs, IReadOnlyList<string> trains)
    {
        foreach (var t in trains)
        {
            var c = recs.FirstOrDefault(c => c.Train == t && c.Action == "set")
                ?? throw new InvalidOperationException($"{t} の運休・差し替えの記録がありません");
            if (c.SourceLabel != "集中扱い（運転課の臨時列車）") throw new InvalidOperationException($"{t} の運休・差し替えの記録の出所が「{c.SourceLabel}」です（集中扱い（運転課の臨時列車）のはず）");
        }
        var (pending, ready) = await d.NoticeDraftsAsync();
        if (!trains.Any(t => ready.Any(r => r.Key == $"train {t}")))
            throw new InvalidOperationException($"{string.Join("・", trains)} の通告の下書きが出ていません（下書きが出たうえで、通告にしないことを見る）");
        var notices = await d.NoticesAsync();
        var bad = notices.Where(n => n.Train != null && trains.Contains(n.Train) && n.Ticket.Any(x => x.Contains("運休") || x.Contains("差し替え"))).ToList();
        if (bad.Count > 0)
            throw new InvalidOperationException($"運転課のグループの運休・差し替えが通告になっています: {string.Join(" / ", bad.Select(n => $"第{n.Number}号 {n.Train} {string.Join("・", n.Ticket)}"))}");
        d.Log($"運転課のグループの運休・差し替え（{string.Join("・", trains)}）は下書きまでで、通告は出ていない（通告は全部で {notices.Count}件）");
    }

    /// <summary>
    /// 終夜運転の列車が、運転日の切り替わり（4時）をまたいでも、発車の順が逆にならない。館浜の別の番線から 3:57 と 4:03 に出る上りを走らせる。
    /// 4時前を「27:57」、4時過ぎを「4:03」とじかに比べると、発車の順が逆になり、4時ちょうどに見込みの線が飛ぶ（決まり「見込みの線が飛ぶ」で出る）。
    /// </summary>
    private static Scenario AcrossFour()
    {
        const string first = "臨398", second = "臨498";
        string? token = null, groupId = null;
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static double Sec(string? t) => Rules.TryParseTime(t ?? "", out var s) ? s : -1;
        static string Hms(double s) => $"{(int)(s / 3600) % 24:00}:{(int)(s / 60) % 60:00}:{(int)s % 60:00}";
        var steps = new List<Step>
        {
            new(0.2, "館浜を 3:57 に出る 臨398 と、別の番線を 4:03 に出る 臨498 のグループを適用する", async d =>
            {
                token = await d.CrewTokenAsync("試験の運転課", "運転課課長代理", "司令員");
                var plan = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/plan", null);
                var bas = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/base", null);
                string Id(string name) => S(bas.GetProperty("stations").EnumerateArray().First(x => S(x, "name") == name), "id")!;
                var (from, to) = (Id("館浜"), Id("日野森"));
                List<JsonElement> Ss(JsonElement t) => t.GetProperty("stops").EnumerateArray().ToList();
                // 館浜から日野森まで走る所定の普通を、館浜の番線の違う2本
                var srcs = plan.GetProperty("trains").EnumerateArray().Where(t => !t.GetProperty("trial").GetBoolean() && S(t, "type") == "普通" && Ss(t) is var s
                        && S(s[0], "st") == from && s.FindIndex(x => S(x, "st") == to) > 0 && s[0].GetProperty("track").ValueKind == JsonValueKind.Number)
                    .GroupBy(t => Ss(t)[0].GetProperty("track").GetInt32()).Select(g => g.First()).Take(2).ToList();
                if (srcs.Count < 2) throw new InvalidOperationException("館浜の別の番線から日野森へ走る所定の普通が2本ありません（場面の前提が変わった）");
                object Train(JsonElement src, string number, string unyo, double dep)
                {
                    var ss = Ss(src);
                    ss = ss.Take(ss.FindIndex(x => S(x, "st") == to) + 1).ToList();
                    var shift = dep - Sec(S(ss[0], "dep"));
                    string? T(string? t) => t == null ? null : Hms(Sec(t) + shift + 86400);
                    return new { number, type = "普通", unyo, label = "", dest = "", cars = 4, turnHow = "なし", turnNext = "", turnVia = "", from = "", @base = false,
                        stops = ss.Select((s, i) => new { st = S(s, "st"), stop = i == 0 || i == ss.Count - 1 ? "停" : S(s, "stop"), arr = i == 0 ? null : T(S(s, "arr") ?? S(s, "dep")),
                            dep = i == ss.Count - 1 ? null : T(S(s, "dep") ?? S(s, "arr")), track = s.GetProperty("track").ValueKind == JsonValueKind.Number ? s.GetProperty("track").GetInt32() : (int?)null }).ToList() };
                }
                var trains = new[] { Train(srcs[0], first, "90", 3 * 3600 + 57 * 60), Train(srcs[1], second, "91", 4 * 3600 + 3 * 60) };
                var chk = await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/check", new { trains });
                var errs = chk.GetProperty("errors").EnumerateArray().Select(x => x.GetString()!).ToList();
                if (errs.Count > 0) throw new InvalidOperationException($"確かめで誤り: {string.Join(" / ", errs)}");
                groupId = S(await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/groups", new { name = "試験の4時またぎ", trains, overnight = true }), "id");
                await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/act", new { id = groupId, action = "submit" });
                await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/act", new { id = groupId, action = "approve" });
                await d.CrewCallAsync(token, HttpMethod.Post, "/api/dia/temptrains", new { id = groupId, action = "apply" });
            }),
        };
        // 臨時列車の発は決まり「早発」の記録に入らないので、一覧の状態で走り出したのを見る
        var left = new Dictionary<string, double>();
        for (var t = 5.0; t <= 24; t += 0.5)
        {
            var at = t;
            steps.Add(new(at, "臨398・臨498 が館浜を出るのを見る", async d =>
            {
                foreach (var (train, status) in await d.AiStatusesAsync())
                    if (train is first or second && status.StartsWith("走行中", StringComparison.Ordinal) && left.TryAdd(train, at)) d.Log($"{train} が走り出した（始めてから {at}分）");
            }));
        }
        steps.Add(new(24.2, "臨398 も 臨498 も、館浜を遅れずに出た", async d =>
        {
            foreach (var (train, due) in new[] { (first, 7), (second, 13) }) // 3:50 から 3:57・4:03 まで
                if (!left.TryGetValue(train, out var at)) throw new InvalidOperationException($"{train} が館浜を出ていません: {await d.AiStatusAsync(train)}");
                else if (at < due - 0.5 || at > due + 1.5)
                    throw new InvalidOperationException($"{train} が館浜を、始めてから {at}分で出ました（ダイヤは {due}分）。4時またぎで、後の列車を待っていないか見てください");
            await d.CrewCallAsync(token!, HttpMethod.Post, "/api/dia/temptrains", new { id = groupId, action = "cancel" });
        }));
        return new Scenario("4時をまたぐ終夜の発車の順", "03:50", 25,
            "館浜の別の番線から 3:57 と 4:03 に出る上りの臨時列車が、どちらも遅れずに、時刻の順で出る。4時ちょうどに、見込みの線が飛ばない", steps);
    }

    /// <summary>
    /// 打ち切りにした列車から、別の列番で続けて走る（運転課の臨時列車のグループ。ユーザーが決めた。2026-12-06）。
    /// 所定の準急 2386C（館浜 23:40 発 → 江原検）を新野崎から先を運休（打ち切り）にし、臨時列車の急行 2386B の前運用にする。
    /// 2386C は新野崎に着いたあと、そのまま 2386B として新野崎から出る（2386B が別に出庫しない）。番線が違えば誤り、打ち切りにしていなければ誤り。
    /// </summary>
    private static Scenario GroupCutContinue()
    {
        const string cutNo = "2386C", newNo = "2386B";
        string? token = null, groupId = null, at = null;
        object[] trains = Array.Empty<object>();
        bool cutSeen = false, newSeen = false;
        static double Sec(string? t) => Rules.TryParseTime(t ?? "", out var s) ? s : -1;
        static string Hms(double s) => $"{(int)(s / 3600) % 24:00}:{(int)(s / 60) % 60:00}:{(int)s % 60:00}";
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static int? Tk(JsonElement s) => s.TryGetProperty("track", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

        var steps = new List<Step>
        {
            new(0.2, "2386C を新野崎で打ち切り、2386B の前運用にする。確かめ・保存・申請・承認・適用する", async d =>
            {
                token = await d.CrewTokenAsync("試験の運転課", "運転課課長代理", "司令員");
                var plan = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/plan", null);
                var src = plan.GetProperty("trains").EnumerateArray().First(t => S(t, "train") == cutNo);
                var ss = src.GetProperty("stops").EnumerateArray().ToList();
                var bas = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/base", null);
                var nid = S(bas.GetProperty("stations").EnumerateArray().First(x => S(x, "name") == "新野崎"), "id");
                var k = ss.FindIndex(s => S(s, "st") == nid);
                if (k <= 0 || k >= ss.Count - 1 || S(ss[k], "stop") != "停") throw new InvalidOperationException($"{cutNo} が新野崎に途中で停車する列車ではありません（場面の前提が変わった）");
                at = S(ss[k], "st");
                var shift = Sec(S(ss[k], "arr")) + 120 - Sec(S(ss[k], "dep"));
                string? T(string? t) => t == null ? null : Hms(Sec(t) + shift);
                // 新野崎から先は 2386C と同じ駅・番線を、新野崎の発車を着いてから2分にずらして、急行（列番の末尾 B）として走る
                List<object> Stops(int? firstTrack) => ss.Skip(k).Select((s, i) => (object)new
                {
                    st = S(s, "st"), stop = i == 0 || i == ss.Count - 1 - k ? "停" : S(s, "stop"),
                    arr = i == 0 ? null : T(S(s, "arr")), dep = i == ss.Count - 1 - k ? null : T(S(s, "dep") ?? S(s, "arr")),
                    track = i == 0 ? firstTrack : Tk(s)
                }).ToList();
                object Cont(int? firstTrack) => new { number = newNo, type = "急行", unyo = S(src, "unyo") ?? "86", label = "", dest = "", cars = 0,
                    turnHow = "なし", turnNext = "", turnVia = "", from = cutNo, @base = false, stops = Stops(firstTrack) };
                object Cut() => new { number = cutNo, cancel = "先", cancelAt = at, unyo = "", type = "", stops = Array.Empty<object>() };
                async Task<JsonElement> Check(params object[] ts) => await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/check", new { trains = ts });
                List<string> Errs(JsonElement c) => c.GetProperty("errors").EnumerateArray().Select(x => x.GetString()!).ToList();

                var noCut = Errs(await Check(Cont(Tk(ss[k]))));
                d.Log($"打ち切りにしないとき: {string.Join(" / ", noCut)}");
                if (!noCut.Any(e => e.Contains("終点のあとも走る"))) throw new InvalidOperationException($"打ち切りにしていない {cutNo} を前運用にしても誤りになりません");
                var other = Tk(ss[k]) == 1 ? 2 : 1;
                var wrong = Errs(await Check(Cut(), Cont(other)));
                d.Log($"番線が違うとき: {string.Join(" / ", wrong)}");
                if (!wrong.Any(e => e.Contains("番線から出してください"))) throw new InvalidOperationException("打ち切りの駅に着く番線と違う番線から出しても誤りになりません");

                trains = new[] { Cut(), Cont(Tk(ss[k])) };
                var chk = await Check(trains);
                if (Errs(chk).Count > 0) throw new InvalidOperationException($"確かめで誤り: {string.Join(" / ", Errs(chk))}");
                var texts = chk.GetProperty("cancels").EnumerateArray().ToDictionary(c => S(c, "number")!, c => S(c, "text") ?? "");
                foreach (var (n, t) in texts) d.Log($"運休: {n} {t}");
                if (!texts.TryGetValue(cutNo, out var ct) || !ct.Contains($"{newNo} に回す")) throw new InvalidOperationException($"{cutNo} の運休が「…{newNo} に回す」になっていません: {ct}");

                var saved = await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/groups", new { name = "試験の打ち切りから続けて", trains });
                groupId = S(saved, "id");
                await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/act", new { id = groupId, action = "submit" });
                await d.CrewCallAsync(token, HttpMethod.Post, "/api/untenka/act", new { id = groupId, action = "approve" });
                await d.CrewCallAsync(token, HttpMethod.Post, "/api/dia/temptrains", new { id = groupId, action = "apply" });
                d.Log($"グループ {groupId} を適用した（{cutNo} を新野崎 {Tk(ss[k])}番線で打ち切り、{newNo} として {T(S(ss[k], "dep"))} 発）");
            })
        };
        for (var t = 1.0; t <= 26; t += 0.5)
            steps.Add(new(t, "2386C が新野崎まで走り、そのまま 2386B として出る（2386B が別に出ない）", async d =>
            {
                var ai = (await d.AiTrainsAsync()).Select(Rules.ShownTrain).ToHashSet();
                if (ai.Contains(cutNo) && !cutSeen) { cutSeen = true; d.Log($"{cutNo} が出た"); }
                if (ai.Contains(newNo) && !newSeen)
                {
                    newSeen = true;
                    d.Log($"{newNo} が出た（{cutNo} は{(ai.Contains(cutNo) ? "まだいる" : "もういない")}）");
                    if (!cutSeen) throw new InvalidOperationException($"{cutNo} が出る前に {newNo} が出ました（別の車両で出庫している）");
                    if (ai.Contains(cutNo)) throw new InvalidOperationException($"{cutNo} と {newNo} が同時に走っています（{cutNo} の車両が {newNo} にならず、別の車両で出ている）");
                }
            }));
        steps.Add(new(27, "2386B が走った", async d =>
        {
            if (!cutSeen) throw new InvalidOperationException($"{cutNo} が自動運転で出ていません");
            if (!newSeen) throw new InvalidOperationException($"{newNo} が自動運転で出ていません: {await d.AiStatusAsync(cutNo)}");
            await d.CrewCallAsync(token!, HttpMethod.Post, "/api/dia/temptrains", new { id = groupId, action = "cancel" });
            d.Log("グループを取り消した");
        }));
        return new Scenario("打ち切りにした列車から続けて", "23:35", 28,
            "所定の 2386C を新野崎から先を運休（打ち切り）にし、臨時列車 2386B の前運用にする。打ち切りにしていない・番線が違うと誤り。適用すると 2386C は新野崎に着いたあと、そのまま 2386B として出る", steps);
    }

    private static Scenario GroupSwap()
    {
        string? token = null, groupId = null, a = null, f = null, m = null, g = null;
        var gone = new HashSet<string>(); // 運休のままの列車（A と、M のもとの後運用）
        bool fSeen = false, mSeen = false;
        var fDep = 0.0;

        static double Sec(string? t) => Rules.TryParseTime(t ?? "", out var s) ? s : -1;
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        object Trains() => new object[]
        {
            new { number = a, cancel = "全", cancelAt = "", unyo = "", type = "", stops = Array.Empty<object>() },
            new { number = f, cancel = "差替", cancelAt = "", swapFrom = m, unyo = "", type = "", stops = Array.Empty<object>() }
        };

        var steps = new List<Step>
        {
            new(0.2, "運休にする列車・差し替える列車・車両を回す列車を選ぶ", async d =>
            {
                token = await d.CrewTokenAsync("試験の運転課", "運転課課長代理", "司令員");
                var plan = await d.CrewCallAsync(token, HttpMethod.Get, "/api/untenka/plan", null);
                var trains = plan.GetProperty("trains").EnumerateArray().Where(t => !t.GetProperty("trial").GetBoolean() && S(t, "unyo") != null).ToList();
                var byNo = trains.GroupBy(t => S(t, "train")!).ToDictionary(x => x.Key, x => x.First());
                JsonElement First(JsonElement t) => t.GetProperty("stops")[0];
                JsonElement Last(JsonElement t) => t.GetProperty("stops").EnumerateArray().Last();
                bool Plain(JsonElement t) => !(S(t, "train") ?? "").StartsWith('解') && !(S(t, "train") ?? "").StartsWith('連');
                // A: 11:52〜12:15 に出て、後運用 F が 12:10〜12:30 に A の終点から出る。M: 11:51 より後に出て、F の発駅で F の発車の5分より前に終わる、別の運行の列車（後運用 G あり）
                foreach (var ta in trains.Where(t => Plain(t) && Sec(S(First(t), "dep")) is var x && x >= Sec("11:52") && x <= Sec("12:15")).OrderBy(t => Sec(S(First(t), "dep"))))
                {
                    if (S(ta, "turn") is not { } tf || !byNo.TryGetValue(tf, out var ff) || !Plain(ff)) continue;
                    var st = S(First(ff), "st");
                    var dep = Sec(S(First(ff), "dep"));
                    if (dep < Sec("12:10") || dep > Sec("12:30")) continue;
                    var tm = trains.Where(t => Plain(t) && S(t, "unyo") != S(ta, "unyo") && S(Last(t), "st") == st && S(t, "turn") is { } tg && tg != tf
                            && Sec(S(First(t), "dep")) >= Sec("11:51") && Sec(S(Last(t), "arr") ?? S(Last(t), "dep")) is var ar && ar > 0 && ar <= dep - 300)
                        .OrderByDescending(t => Last(t).GetProperty("track").ToString() == First(ff).GetProperty("track").ToString()).ThenByDescending(t => Sec(S(Last(t), "arr") ?? S(Last(t), "dep"))).FirstOrDefault();
                    if (tm.ValueKind == JsonValueKind.Undefined) continue;
                    (a, f, m, g, fDep) = (S(ta, "train"), tf, S(tm, "train"), S(tm, "turn"), dep);
                    d.Log($"全区間の運休: {a}（運行 {S(ta, "unyo")}）、差し替え: {f}（{st} {S(First(ff), "dep")} 発・{First(ff).GetProperty("track")}番線）に {m}（運行 {S(tm, "unyo")}・{S(Last(tm), "arr")} 着・{Last(tm).GetProperty("track")}番線・もとの後運用 {g}）の車両");
                    return;
                }
                throw new InvalidOperationException("差し替えに使える列車の組が見つかりません");
            }),
            new(0.4, "確かめの一覧に差し替えと、M のもとの後運用の運休が出る。保存・申請・承認・適用する", async d =>
            {
                var chk = await d.CrewCallAsync(token!, HttpMethod.Post, "/api/untenka/check", new { trains = Trains() });
                if (chk.GetProperty("errors").GetArrayLength() > 0) throw new InvalidOperationException($"確かめで誤り: {chk.GetProperty("errors")}");
                foreach (var w in chk.GetProperty("warnings").EnumerateArray().Select(x => x.GetString()).Where(x => x!.Contains("差し替え") || x.Contains("回すと"))) d.Log($"知らせ: {w}");
                var kinds = new Dictionary<string, string>();
                foreach (var c in chk.GetProperty("cancels").EnumerateArray())
                {
                    var n = S(c, "number")!;
                    kinds[n] = S(c, "kind")!;
                    d.Log($"運休・差し替え: {n} {S(c, "text")}");
                    if (S(c, "kind") != "差替") gone.Add(n);
                }
                if (kinds.GetValueOrDefault(f!) != "差替") throw new InvalidOperationException($"{f} が差し替えになっていません");
                if (kinds.GetValueOrDefault(g!) != "全") throw new InvalidOperationException($"{m} のもとの後運用 {g} が運休になっていません");
                if (kinds.GetValueOrDefault(a!) != "全") throw new InvalidOperationException($"{a} が運休になっていません");
                if (kinds.ContainsKey(m!)) throw new InvalidOperationException($"終点で車両を回す {m} が運休・打ち切りになっています");
                var saved = await d.CrewCallAsync(token!, HttpMethod.Post, "/api/untenka/groups", new { name = "試験の差し替え", trains = Trains() });
                groupId = S(saved, "id");
                await d.CrewCallAsync(token!, HttpMethod.Post, "/api/untenka/act", new { id = groupId, action = "submit" });
                await d.CrewCallAsync(token!, HttpMethod.Post, "/api/untenka/act", new { id = groupId, action = "approve" });
                await d.CrewCallAsync(token!, HttpMethod.Post, "/api/dia/temptrains", new { id = groupId, action = "apply" });
                d.Log($"グループ {groupId} を適用した（運休 {gone.Count}本・差し替え 1本）");
            })
        };
        for (var t = 1.0; t <= 36; t += 1)
            steps.Add(new(t, "運休の列車が出ず、車両を回す列車・差し替えた列車は走る", async d =>
            {
                var ai = (await d.AiTrainsAsync()).Select(Rules.ShownTrain).ToHashSet();
                var bad = gone.Where(ai.Contains).ToList();
                if (bad.Count > 0) throw new InvalidOperationException($"運休にした列車が自動運転で出ています: {string.Join("・", bad)}");
                if (ai.Contains(m!)) mSeen = true;
                if (ai.Contains(f!) && !fSeen) { fSeen = true; d.Log($"{f} が出た（{m} の車両）"); }
            }));
        steps.Add(new(37, "差し替えた列車が走り、タブレットに差し替え・運休が出る", async d =>
        {
            if (!mSeen) throw new InvalidOperationException($"車両を回す {m} が自動運転で出ていません");
            if (!fSeen && fDep < Sec("12:25")) throw new InvalidOperationException($"差し替えた {f} が自動運転で出ていません: {await d.AiStatusAsync(m!)}");
            var tf = await d.CrewCallAsync(token!, HttpMethod.Get, $"/api/tid/tablet?train={Uri.EscapeDataString(f!)}", null);
            if (!tf.TryGetProperty("cancel", out var cf) || cf.ValueKind != JsonValueKind.Object || !(S(cf, "text") ?? "").Contains("差し替え"))
                throw new InvalidOperationException($"{f} のタブレットに差し替えが出ていません");
            if (tf.GetProperty("stops").EnumerateArray().Any(s => s.GetProperty("cancelled").GetBoolean())) throw new InvalidOperationException($"{f} のタブレットに運休の印の駅があります（全区間を差し替えたので走る）");
            var tg = await d.CrewCallAsync(token!, HttpMethod.Get, $"/api/tid/tablet?train={Uri.EscapeDataString(g!)}", null);
            if (!tg.TryGetProperty("cancel", out var cg) || cg.ValueKind != JsonValueKind.Object || !(S(cg, "text") ?? "").Contains("回したため"))
                throw new InvalidOperationException($"{g} のタブレットに「…に回したため」の運休が出ていません");
            d.Log($"タブレット: {f}「{S(cf, "text")}」、{g}「{S(cg, "text")}」");
        }));
        steps.Add(new(38, "グループを取り消す", async d =>
        {
            await d.CrewCallAsync(token!, HttpMethod.Post, "/api/dia/temptrains", new { id = groupId, action = "cancel" });
            d.Log("グループを取り消した");
        }));
        steps.Add(new(39, "差し替え・運休が外れ、運転整理の記録に残る", async d =>
        {
            var tg = await d.CrewCallAsync(token!, HttpMethod.Get, $"/api/tid/tablet?train={Uri.EscapeDataString(g!)}", null);
            if (tg.TryGetProperty("cancel", out var cg) && cg.ValueKind == JsonValueKind.Object) throw new InvalidOperationException($"取り消しても {g} のタブレットに運休が出ています");
            var recs = (await d.DiaChangesAsync()).Where(c => c.Kind == "cancel").ToList();
            foreach (var c in recs.Where(c => c.Train == f || c.Train == g)) d.Log($"運転整理の記録: {c.Op} {c.Action} {c.Text}");
            if (!recs.Any(c => c.Train == f && c.Action == "set" && c.Text.Contains("差し替え"))) throw new InvalidOperationException($"{f} の差し替えの記録がありません");
            if (!recs.Any(c => c.Train == f && c.Action == "clear")) throw new InvalidOperationException($"{f} の差し替えを外した記録がありません");
            if (!recs.Any(c => c.Train == g && c.Action == "set" && c.Text.Contains("回したため"))) throw new InvalidOperationException($"{g} の運休の記録に「…に回したため」がありません");

            await NoUntenkaNoticesAsync(d, recs, new[] { f!, g! });
        }));

        return new Scenario("運休の列車に差し替え", "11:50", 40,
            "所定の列車を全区間の運休にし、運行番号でつながって運休になる後運用に、その発駅で終わる別の運行の列車の車両を回す。差し替えた列車は走り、車両を回した列車のもとの後運用は運休になる。取り消すと戻り、運転整理の記録に残る", steps);
    }

    /// <summary>
    /// 深刻な踏切の特発（Reasons.json の protect）で、自動運転列車が防護無線を発報する（AiTrains.Crossing.cs。ユーザーが決めた。2026-12-05）。
    /// 本物の表では、いまはどの理由にも protect を付けていない（2026-12-20）。この場面だけ、写した表の「自動車の立ち往生」に protect を付けて仕組みを確かめる。
    /// 駒野3号踏切に「踏切内で自動車が立ち往生している」の特発を出す。最初に見た自動運転列車が踏切の手前で止まって防護無線を発報し、
    /// 受信範囲にいるほかの自動運転列車が「防護無線により停車中」で止まること、司令への報告（停止・防護無線発報・運転再開）が出ることを確かめる。
    /// 発報した列車が止まって1分たったら特発を復帰させる。
    /// ・司令員不在（dispatcher = false）: 復帰を確かめたところで発報が自動で解除され、発報した列車も止まっていた列車も動き出す
    /// ・司令員の出勤中（dispatcher = true）: 復帰を確かめても発報は続き、発報した列車は止まったまま。司令員が解除すると動き出す
    /// </summary>
    private static Scenario CrossingProtect(bool dispatcher)
    {
        const string crossing = "駒野3号踏切";
        const string reason = "踏切内で自動車が立ち往生している";
        string? issuer = null;
        double? stoppedAt = null, releasedAt = null, clearedAt = null;
        var heldAfterRelease = false;
        var resumed = false;
        var othersStopped = new HashSet<string>();
        var othersResumed = new HashSet<string>();

        async Task Watch(Driver d, double at)
        {
            var (_, prot) = await d.CrossingReportsAsync();
            var statuses = await d.AiStatusesAsync();
            if (issuer == null && prot.Count > 0)
            {
                issuer = prot[0];
                d.Log($"{issuer} が防護無線を発報した（{(statuses.TryGetValue(issuer, out var st0) ? st0 : "?")}）");
            }
            foreach (var (train, status) in statuses)
            {
                if (train == issuer) continue;
                if (status.StartsWith("防護無線") && othersStopped.Add(train)) d.Log($"{train} が防護無線で止まる: 「{status}」");
                if (othersStopped.Contains(train) && !status.StartsWith("防護無線") && prot.Count == 0 && othersResumed.Add(train)) d.Log($"{train} が動き出した: 「{status}」");
            }
            if (issuer == null || !statuses.TryGetValue(issuer, out var s)) return;
            if (stoppedAt == null && s.Contains($"{crossing} の特発により停車中"))
            {
                stoppedAt = at;
                d.Log($"{issuer} が {crossing} の手前で止まった「{s}」");
                return;
            }
            if (stoppedAt is { } st && releasedAt == null && at - st >= 1)
            {
                await d.PostAsync("release", new { crossing });
                releasedAt = at;
                d.Log($"{crossing} の特発を復帰させた（{issuer}「{s}」）");
                return;
            }
            if (releasedAt is not { } rel) return;
            if (dispatcher && clearedAt == null)
            {
                // 復帰を確かめる20秒（ロープレ時刻）より十分あと: 発報が続き、発報した列車は防護無線で止まっている
                if (at - rel < 1.5) return;
                heldAfterRelease = prot.Contains(issuer) && s.StartsWith("防護無線");
                d.Log($"復帰から{at - rel:0.0}分: {issuer}「{s}」・発報{(prot.Contains(issuer) ? "中" : "なし")}");
                await d.PostAsync("crossing-protection/clear", new { train = issuer });
                clearedAt = at;
                d.Log($"司令員が {issuer} の防護無線を解除した");
                return;
            }
            if (!resumed && !s.Contains("特発") && !s.StartsWith("防護無線"))
            {
                resumed = true;
                d.Log($"{issuer} が動き出した「{s}」");
            }
        }

        var steps = new List<Step>();
        if (dispatcher) steps.Add(new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }));
        steps.Add(new(0.5, $"{crossing} に「{reason}」の特発を作動させる", async d =>
        {
            await d.PostAsync("trigger", new { crossing, reason });
            d.Log($"{crossing} の特発を作動させた（{reason}）");
        }));
        for (var m = 1.0; m <= 20; m += 0.5)
        {
            var at = m;
            steps.Add(new(at, "自動運転列車と防護無線を見る", d => Watch(d, at)));
        }
        steps.Add(new(21, "防護無線を発報し、ほかの列車が止まり、解除のあと動き出した", async d =>
        {
            if (issuer == null) throw new InvalidOperationException($"{crossing} の深刻な特発で、どの自動運転列車も防護無線を発報しませんでした");
            if (stoppedAt == null) throw new InvalidOperationException($"{issuer} が {crossing} の手前で止まりませんでした: {await d.AiStatusAsync(issuer)}");
            if (othersStopped.Count == 0) throw new InvalidOperationException($"{issuer} の防護無線で止まった自動運転列車がありません");
            if (!d.RecordLines("incidents").Any(l => l.Contains($"防護無線: {issuer}（自動運転）が") && l.Contains($"{crossing} の特発")))
                throw new InvalidOperationException($"記録に「防護無線: {issuer}（自動運転）が … で発報」がありません");
            if (releasedAt == null) throw new InvalidOperationException("特発を復帰させていません");
            if (dispatcher && !heldAfterRelease) throw new InvalidOperationException($"司令員の出勤中なのに、特発の復帰のあと {issuer} の防護無線が続いていない（または {issuer} が止まっていない）");
            if (dispatcher && clearedAt == null) throw new InvalidOperationException("司令員が防護無線を解除していません");
            if (!resumed) throw new InvalidOperationException($"{issuer} が動き出していません: {await d.AiStatusAsync(issuer)}");
            if (othersResumed.Count == 0) throw new InvalidOperationException($"防護無線で止まっていた列車（{string.Join("・", othersStopped)}）が、解除のあと動き出していません");
            var (reports, prot) = await d.CrossingReportsAsync();
            if (prot.Contains(issuer)) throw new InvalidOperationException($"{issuer} の防護無線が残っています");
            var mine = reports.Where(r => r.Train == issuer).Select(r => r.Text).ToList();
            d.Log($"{issuer} の報告（新しい順）: {string.Join(" ／ ", mine)}");
            var resume = dispatcher ? "防護無線の解除を確認、運転再開" : "防護無線を解除（司令員不在のため自動）、運転再開";
            foreach (var want in new[] { "特発で停止", "防護無線発報", resume })
                if (!mine.Any(t => t.StartsWith(want))) throw new InvalidOperationException($"{issuer} の報告に「{want}」がありません");
            if (d.RecordLines("incidents").Any(l => l.Contains("遅れたので消しました") && (l.Contains($"にぎやかし: {issuer} は") || othersStopped.Any(o => l.Contains($"にぎやかし: {o} は")))))
                throw new InvalidOperationException("特発・防護無線で止まっていた列車が、遅れで消されました");
        }));

        return new Scenario(dispatcher ? "踏切の深刻な特発で防護発報（司令員が解除）" : "踏切の深刻な特発で防護発報（司令員不在）", "13:20", 23,
            $"{crossing} に「{reason}」の特発を出す。最初に見た自動運転列車が止まって防護無線を発報し、範囲のほかの列車も止まる。止まって1分後に特発を復帰させ、"
            + (dispatcher ? "司令員の出勤中は発報が続くのを見てから司令員が解除し、動き出すことを確かめる" : "司令員不在なので発報が自動で解除され、動き出すことを確かめる"), steps,
            PrepareData: dir => MarkProtect(dir, reason));
    }

    /// <summary>試験用に写した Reasons.json で、その理由に protect を付ける（本物の表では付けていない）。</summary>
    private static void MarkProtect(string dataDir, string reason)
    {
        var path = Path.Combine(dataDir, "Reasons.json");
        var text = File.ReadAllText(path);
        var key = $"\"reason\": \"{reason}\",";
        if (!text.Contains(key)) throw new InvalidOperationException($"Reasons.json に「{reason}」がありません");
        File.WriteAllText(path, text.Replace(key, key + " \"protect\": true,"));
    }

    /// <summary>
    /// 踏切の特発で自動運転列車が止まる（AiTrains.Crossing.cs。ユーザーが決めた。2026-12-05）。
    /// 駒野3号踏切（駒野〜河原崎。上りは上り閉塞26 の 63m 先）の特発を、1382C（館浜 13:24 発の上り）が来る前に作動させる。
    /// 1382C が踏切の手前で止まり（状態「駒野3号踏切 の特発により停車中」、記録「…踏切の手前で停止します」）、止まったのを見てから
    /// 特発を復帰させると、復帰を確かめて（記録「…運転を再開します」）動き出すこと、止まっていた分で遅れて消されないことを確かめる。
    /// 下りの列車も同じ踏切で止まるが、復帰させるまでは12分より短い。
    /// </summary>
    private static Scenario CrossingStop()
    {
        const string crossing = "駒野3号踏切";
        const string train = "1382C";
        double? stoppedAt = null, releasedAt = null;
        var resumed = false;

        async Task Watch(Driver d, double at)
        {
            var place = await d.AiPlaceAsync(train);
            if (place is not { } p) return;
            if (stoppedAt == null && p.Status.Contains($"{crossing} の特発により停車中"))
            {
                stoppedAt = at;
                d.Log($"{train} が {crossing} の手前で止まった: {p.Where}「{p.Status}」");
                return;
            }
            // 止まったのを見てから 1分たったら復帰させる
            if (stoppedAt is { } s && releasedAt == null && at - s >= 1)
            {
                await d.PostAsync("release", new { crossing });
                releasedAt = at;
                d.Log($"{crossing} の特発を復帰させた（{train}: {p.Where}「{p.Status}」）");
                return;
            }
            if (releasedAt != null && !resumed && !p.Status.Contains("特発"))
            {
                resumed = true;
                d.Log($"{train} が動き出した: {p.Where}「{p.Status}」");
            }
        }

        var steps = new List<Step>
        {
            new(0.5, $"{crossing} の特発を作動させる", async d =>
            {
                await d.PostAsync("trigger", new { crossing, reason = "試験（踏切に支障物）" });
                d.Log($"{crossing} の特発を作動させた");
            })
        };
        for (var m = 2.0; m <= 18; m += 0.5)
        {
            var at = m;
            steps.Add(new(at, $"{train} を見る", d => Watch(d, at)));
        }
        steps.Add(new(19, $"{train} が踏切の手前で止まり、復帰のあと確かめてから動き出した", async d =>
        {
            if (stoppedAt == null) throw new InvalidOperationException($"{train} が {crossing} の特発で止まりませんでした: {await d.AiStatusAsync(train)}");
            var seen = d.RecordLines("incidents").FirstOrDefault(l => l.Contains($"にぎやかし: {train} は {crossing} の特発を"));
            if (seen == null) throw new InvalidOperationException($"記録に「{train} は {crossing} の特発を…」がありません");
            d.Log($"記録: {seen}");
            if (!seen.Contains("踏切の手前で停止します")) throw new InvalidOperationException($"{train} が踏切の手前で止まりきれませんでした: {seen}");
            if (releasedAt == null) throw new InvalidOperationException("特発を復帰させていません");
            var cleared = d.RecordLines("incidents").FirstOrDefault(l => l.Contains($"にぎやかし: {train} は {crossing} の特発の復帰を確かめて、運転を再開します"));
            if (cleared == null) throw new InvalidOperationException($"記録に「{train} は {crossing} の特発の復帰を確かめて…」がありません: {await d.AiStatusAsync(train)}");
            d.Log($"記録: {cleared}");
            if (!resumed) throw new InvalidOperationException($"復帰させたあと、{train} が動き出していません: {await d.AiStatusAsync(train)}");
            if (d.RecordLines("incidents").Any(l => l.Contains($"にぎやかし: {train} は") && l.Contains("遅れたので消しました")))
                throw new InvalidOperationException($"{train} が遅れで消されました（特発で止まっていた分を遅れに数えた）");
        }));

        return new Scenario("踏切の特発で止まる", "13:20", 22,
            $"{train} が来る前に {crossing} の特発を作動させる。{train} が踏切の手前で止まり、止まったのを見て復帰させると、確かめてから動き出すことを確かめる", steps);
    }

    /// <summary>
    /// 特発臨の取消で、その特発臨の列車が出てくる後運用の差し替えを全部戻す（ユーザーが決めた。2026-12-04。#246）。
    /// 司令員が入れた差し替えも、同じ列車をあとから動かした関わらない差し替えも一緒に戻し、時刻表どおりの後運用に戻る。
    /// 後運用は、時刻表の計画の線（/api/admin/diagram/plan の turn）で見る。始めに読んだ全列車の後運用と、取り消したあとが同じなら、差し替えは1件も残っていない。
    /// 84運行の 1684C（館浜 16:44 → 大道寺 17:00:15）の後運用は 1785C、回1786（大道寺 17:33:50 着）の後運用は 86運行の 1787C。
    /// </summary>
    private static Scenario TokuhatsuCancel()
    {
        Dictionary<string, string?>? before = null; // 始めの後運用（時刻表どおり）

        async Task Expect(Driver d, string train, string? turn)
        {
            var now = (await d.TurnsAsync()).GetValueOrDefault(train);
            if (now != turn) throw new InvalidOperationException($"{train} の後運用が {now ?? "なし"} です（{turn ?? "なし"} のはず）");
        }
        async Task Turn(Driver d, string train, string next)
        {
            await d.PostAsync("route/turn", new { train, next });
            d.Log($"司令員が {train} の後運用を {next} に差し替えた");
        }
        async Task Cancel(Driver d, string number)
        {
            await d.PostAsync("rinji/cancel", new { number });
            d.Log($"特発臨 {number} を取り消した");
        }
        // 取り消したあと: 全列車の後運用が始めと同じ（差し替えが1件も残っていない）。出来事の記録に「特発臨 列番 の取消で戻す」が count 行あり、
        // そのうち「（司令員の差し替え）」が byDispatcher 行、mustHave を含む行がある
        async Task AllBack(Driver d, string number, int count, int byDispatcher, string? mustHave = null)
        {
            var now = await d.TurnsAsync();
            var diff = before!.Where(kv => now.TryGetValue(kv.Key, out var v) && v != kv.Value).Select(kv => $"{kv.Key}: {kv.Value ?? "なし"} → {now[kv.Key] ?? "なし"}").ToList();
            if (diff.Count > 0) throw new InvalidOperationException($"特発臨 {number} を取り消しても、後運用が時刻表どおりに戻っていません: {string.Join("、", diff)}");
            if (now.ContainsKey(number)) throw new InvalidOperationException($"取り消した特発臨 {number} が計画の線に残っています");
            var lines = d.RecordLines("incidents").Where(l => l.Contains($"特発臨 {number} の取消で戻す: ")).ToList();
            foreach (var l in lines) d.Log($"記録: {l}");
            if (lines.Count != count) throw new InvalidOperationException($"記録の「特発臨 {number} の取消で戻す」が {lines.Count}行です（{count}行のはず）");
            var mine = lines.Count(l => l.Contains("（司令員の差し替え）"));
            if (mine != byDispatcher) throw new InvalidOperationException($"記録の「（司令員の差し替え）」が {mine}行です（{byDispatcher}行のはず）");
            if (mustHave != null && !lines.Any(l => l.Contains(mustHave))) throw new InvalidOperationException($"記録に「{mustHave}」がありません");
            if (!d.RecordLines("incidents").Any(l => l.Contains($"特発臨を取消: {number}"))) throw new InvalidOperationException($"記録に「特発臨を取消: {number}」がありません");
        }
        static Dictionary<string, object?> Depot(string number) => new()
        {
            ["number"] = number, ["type"] = "普通", ["dest"] = "TH65", ["dep"] = "16:50", ["depot"] = "江原検", ["linkTurn"] = false
        };

        return new("特発臨の取消で後運用の差し替えが全部戻る", "16:30", 20,
            "特発臨の後運用を司令員が差し替えたあとで取り消すと、司令員の差し替えも、同じ列車を動かした差し替えも一緒に戻り、時刻表どおりの後運用に戻る（出庫の特発臨2つと、走っている 1684C からつないだ特発臨）",
        [
            new(0.3, "始めの後運用を読む（1684C は 1785C、回1786 は 1787C）", async d =>
            {
                before = await d.TurnsAsync();
                await Expect(d, "1684C", "1785C");
                await Expect(d, "回1786", "1787C");
                d.Log($"後運用を読んだ（{before.Count}本）");
            }),

            // ① 出庫の特発臨 9684 に、司令員が 1785C → 1787C と続けて差し替えて取り消す。2件とも「（司令員の差し替え）」で戻る
            new(0.6, "江原検から出庫の特発臨 9684 を立てる", async d => d.Log($"特発臨 9684: {await d.TokuhatsuAsync(Depot("9684"))}")),
            new(1, "9684 の後運用を 1785C にする（1684C は後運用なし）", async d =>
            {
                await Turn(d, "9684", "1785C");
                await Expect(d, "9684", "1785C");
                await Expect(d, "1684C", null);
            }),
            new(1.5, "9684 の後運用を 1787C にする（回1786 は 1785C）", async d =>
            {
                await Turn(d, "9684", "1787C");
                await Expect(d, "9684", "1787C");
                await Expect(d, "回1786", "1785C");
            }),
            new(2, "特発臨 9684 を取り消す", d => Cancel(d, "9684")),
            new(2.5, "後運用が時刻表どおりに戻り、記録に2件（司令員の差し替え）", d => AllBack(d, "9684", 2, 2)),
            new(2.7, "運転整理の記録: 差し替え2回は1件ずつ、取消で戻した2つは操作1回の1件に入る", async d =>
            {
                var turns = (await d.DiaChangesAsync()).Where(c => c.Kind == "turn" && c.Train == "9684").ToList();
                foreach (var c in turns) d.Log($"運転整理の記録: {c.Op} {c.SourceLabel} {c.Operation} {c.Text}");
                var sets = turns.Where(c => c.Action == "set" && c.SourceKind == "dispatcher" && c.Operation == "route/turn").ToList();
                if (sets.Count != 2 || sets[0].Op == sets[1].Op) throw new InvalidOperationException($"司令員の差し替えの記録が {sets.Count}件です（別々の2件のはず）");
                var clears = turns.Where(c => c.Action == "clear" && c.SourceLabel == "自動（特発臨）" && c.Operation == "rinji/cancel").ToList();
                if (clears.Count != 2 || clears[0].Op != clears[1].Op) throw new InvalidOperationException($"特発臨の取消で戻した記録が {clears.Count}件・{clears.Select(c => c.Op).Distinct().Count()}操作です（1操作に2つのはず）");
                if (clears.Any(c => c.BeforeOp is not { } b || !sets.Any(x => x.Op == b))) throw new InvalidOperationException("取消の記録が、差し替えの記録を指していません");
            }),

            // ② 出庫の特発臨 9686 を 1785C につないだあと、関わらない 1684C の後運用を 1787C に差し替えてから取り消す。1684C の差し替えも一緒に戻る
            new(3, "江原検から出庫の特発臨 9686 を立てる", async d => d.Log($"特発臨 9686: {await d.TokuhatsuAsync(Depot("9686"))}")),
            new(3.5, "9686 の後運用を 1785C にする", d => Turn(d, "9686", "1785C")),
            new(4, "1684C の後運用を 1787C にする（回1786 は後運用なし）", async d =>
            {
                await Turn(d, "1684C", "1787C");
                await Expect(d, "1684C", "1787C");
                await Expect(d, "回1786", null);
            }),
            new(4.5, "特発臨 9686 を取り消す", d => Cancel(d, "9686")),
            new(5, "1684C の差し替えも一緒に戻り、時刻表どおり", d => AllBack(d, "9686", 2, 2, "（同じ列車を動かしていたので一緒に戻す）")),

            // 車両の交換: 編成を充てた出庫の特発臨 9688 を 1785C（運行84）につなぐと、運行84 は 1785C から特発臨の編成になる。使用中の編成は充てられない。取り消すと元に戻る
            new(5.5, "出庫の特発臨 9688 に編成を充てて 1785C につなぐと、1785C から編成が替わる。取り消すと戻る", async d =>
            {
                var token = await d.CrewTokenAsync("試験の車両部（特発臨の編成）", "車両部");
                async Task<JsonElement> Cars() => await d.CrewOnlyCallAsync(token, HttpMethod.Get, "/api/sharyo/cars", null);
                async Task<string> Later() => (await Cars()).GetProperty("rows").EnumerateArray().First(r => r.GetProperty("unyo").GetString() == "84").GetProperty("later").GetString() ?? "";
                var sets = (await Cars()).GetProperty("catalog").GetProperty("sets").EnumerateArray()
                    .Select(x => (Set: x.GetProperty("set").GetString()!, Used: x.GetProperty("usedBy").ValueKind == JsonValueKind.String)).ToList();
                var out_ = (await Cars()).GetProperty("fleet").EnumerateArray().Where(f => f.GetProperty("out").GetBoolean()).Select(f => f.GetProperty("set").GetString()).ToHashSet();
                var free = sets.First(x => !x.Used && !out_.Contains(x.Set)).Set;
                var busy = sets.First(x => x.Used).Set;
                var refused = false;
                try { await d.TokuhatsuAsync(new(Depot("9688")) { ["sets"] = new[] { busy } }); }
                catch (Exception e) when (e.Message.Contains("走行中です")) { refused = true; }
                if (!refused) throw new InvalidOperationException($"走行中の {busy} を、特発臨に充てられてしまいました");
                await d.TokuhatsuAsync(new(Depot("9688")) { ["sets"] = new[] { free } });
                if (await Later() is { Length: > 0 } early) throw new InvalidOperationException($"つなぐ前から運行84 の編成が替わっています（{early}）");
                await Turn(d, "9688", "1785C");
                var later = await Later();
                if (!later.StartsWith("1785C から ") || !later.Contains(free)) throw new InvalidOperationException($"運行84 が 1785C から {free} になっていません（{later}）");
                d.Log($"運行84: {later}");
                // 車両部が、特発臨に充てた編成を同じ両数の編成に変える
                var catalog = (await Cars()).GetProperty("catalog").GetProperty("sets").EnumerateArray().ToList();
                var cars = catalog.First(x => x.GetProperty("set").GetString() == free).GetProperty("cars").GetInt32();
                var other = sets.FirstOrDefault(x => !x.Used && x.Set != free && !out_.Contains(x.Set) && catalog.First(y => y.GetProperty("set").GetString() == x.Set).GetProperty("cars").GetInt32() == cars).Set;
                if (other != null)
                {
                    await d.CrewOnlyCallAsync(token, HttpMethod.Post, "/api/sharyo/cars/rinji", new { number = "9688", text = other });
                    var changed = await Later();
                    if (!changed.Contains(other) || changed.Contains(free)) throw new InvalidOperationException($"特発臨 9688 の編成を {other} に変えられません（{changed}）");
                }
                await Cancel(d, "9688");
                if (await Later() is { Length: > 0 } left) throw new InvalidOperationException($"特発臨 9688 を取り消しても、運行84 の編成の交換が残っています（{left}）");
            }),
            new(5.8, "特発臨 9688 の差し替えも戻り、時刻表どおり", d => AllBack(d, "9688", 1, 1)),

            // 長野区からの出庫: 発駅は三郷（回送なので通過）。江ノ原検車区の編成は充てられない
            new(6.2, "長野区から出庫の特発臨 臨回9691 を、長野区の車両で立てる。時刻の少し前に三郷から走り出す", async d =>
            {
                Dictionary<string, object?> Nagano(string set) => new()
                {
                    ["number"] = "臨回9691", ["type"] = "回送", ["dest"] = "TH65", ["dep"] = "16:37", ["depot"] = "長野区", ["linkTurn"] = false, ["sets"] = new[] { set }
                };
                var refused = false;
                try { await d.TokuhatsuAsync(Nagano("5318F")); }
                catch (Exception e) when (e.Message.Contains("長野区からは出せません")) { refused = true; }
                if (!refused) throw new InvalidOperationException("江ノ原検車区の 5318F を、長野区からの出庫に充てられてしまいました");
                d.Log($"特発臨 臨回9691: {await d.TokuhatsuAsync(Nagano("4300形"))}");
            }),
            new(8, "臨回9691 が三郷から走り出している。取り消すと消える", async d =>
            {
                var where = await d.AiWhereAsync("臨回9691") ?? throw new InvalidOperationException("臨回9691 が三郷に出ていません");
                d.Log($"臨回9691: {where}");
                await Cancel(d, "臨回9691");
            }),

            // ③ 走っている 1684C を新野崎で特発臨 9684C に切り替え「後運用につなぐ」で 1785C につなぐ。司令員が 1787C に差し替えて取り消す。
            // 特発臨がつないだ差し替えには「（司令員の差し替え）」が付かない
            new(14.5, "走っている 1684C から、新野崎で特発臨 9684C を立てて後運用につなぐ", async d =>
            {
                d.Log($"1684C: {await d.AiWhereAsync("1684C") ?? "走っていない"}");
                d.Log($"特発臨 9684C: {await d.TokuhatsuAsync(new() { ["train"] = "1684C", ["station"] = "TH67", ["number"] = "9684C", ["type"] = "準急", ["dest"] = "TH65", ["linkTurn"] = true })}");
                await Expect(d, "9684C", "1785C");
            }),
            new(14.7, "特発臨 9684C の運行の編成を、車両部からも司令からも変えられる", async d =>
            {
                var token = await d.CrewTokenAsync("試験の車両部", "車両部");
                var boxes = await d.CrewOnlyCallAsync(token, HttpMethod.Get, "/api/sharyo/boxes", null);
                var unyo = boxes.GetProperty("unyos").EnumerateArray()
                    .FirstOrDefault(u => u.GetProperty("trains").EnumerateArray().Any(t => t.GetProperty("number").GetString() == "9684C"));
                if (unyo.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("箱ダイヤに 9684C の入った運行がありません");
                var u = unyo.GetProperty("unyo").GetString()!;
                if (!unyo.GetProperty("trains").EnumerateArray().Any(t => t.GetProperty("number").GetString() == "9684C" && t.GetProperty("rinji").GetBoolean()))
                    throw new InvalidOperationException($"箱ダイヤの運行{u} の 9684C に、特発臨の印（rinji）が付いていません");
                var sets = unyo.GetProperty("sets").GetString();
                var text = string.IsNullOrEmpty(sets) ? "4601F" : sets;
                await d.CrewOnlyCallAsync(token, HttpMethod.Post, "/api/sharyo/cars", new { unyo = u, text });
                d.Log($"運行{u}（9684C）を {text} に決めた");
                await d.CrewOnlyCallAsync(token, HttpMethod.Post, "/api/sharyo/cars", new { unyo = u, text = "" });
                async Task<bool> Refused(string path, object body)
                {
                    try { await d.PostAsync(path, body); return false; }
                    catch (Exception e) when (e is InvalidOperationException or HttpRequestException) { return true; }
                }
                if (!await Refused("rinji/cars", new { number = "1561", text })) throw new InvalidOperationException("司令が、特発臨でない 1561 の編成を変えられます");
                await d.PostAsync("rinji/cars", new { number = "9684C", text });
                d.Log($"司令が、特発臨 9684C の元の運行{u} を {text} に決めた");
                await d.CrewOnlyCallAsync(token, HttpMethod.Post, "/api/sharyo/cars", new { unyo = u, text = "" });
            }),
            new(15, "9684C の後運用を 1787C にする", d => Turn(d, "9684C", "1787C")),
            new(15.5, "特発臨 9684C を取り消す", d => Cancel(d, "9684C")),
            new(16, "後運用が時刻表どおりに戻り、記録に2件（司令員の差し替えは1件）", d => AllBack(d, "9684C", 2, 1))
        ]);
    }

    /// <summary>
    /// 特発臨を折り返してつなぐ（終点のあと「次運用も特発臨」。2026-12-20）。走っている 1684C から浜園で特発臨 9684C（新野崎行）を立て、
    /// 新野崎で入換して折り返す 9685C（駒野行）、駒野で折り返す 9686C（新野崎行）をつなぐ（終点の番線は空けておき、サーバーが選ぶ）。前の特発臨の後運用がつないだ特発臨になり、
    /// 運行（84）・タブレット・通告が出ること、9685C・9686C は自動運転の列車として時刻表から出さず、前の特発臨が折り返して走ること、
    /// 9684C を取り消すと、つないだ2本も一緒に取り消すことを確かめる。
    /// </summary>
    private static Scenario TokuhatsuChain()
    {
        bool seen85 = false, seen86 = false;
        async Task<Dictionary<string, string?>> Turns(Driver d) => await d.TurnsAsync();
        async Task<JsonElement> List(Driver d) => (await d.GetAdminAsync("rinji")).GetProperty("list");
        var steps = new List<Step>
        {
            new(14.5, "走っている 1684C から浜園で特発臨 9684C を立て、新野崎で折り返す 9685C、駒野で折り返す 9686C をつなぐ", async d =>
            {
                d.Log($"1684C: {await d.AiWhereAsync("1684C") ?? "走っていない"}");
                d.Log($"特発臨 9684C: {await d.TokuhatsuAsync(new() { ["train"] = "1684C", ["station"] = "TH70", ["number"] = "9684C", ["type"] = "準急", ["dest"] = "TH67", ["linkTurn"] = false })}");
                d.Log($"特発臨 9685C: {await d.TokuhatsuAsync(new() { ["after"] = "9684C", ["number"] = "9685C", ["type"] = "準急", ["dest"] = "TH75" })}");
                d.Log($"特発臨 9686C: {await d.TokuhatsuAsync(new() { ["after"] = "9685C", ["number"] = "9686C", ["type"] = "準急", ["dest"] = "TH67" })}");
                var again = await d.TryPostAsync("rinji", new { after = "9684C", number = "9687C", type = "準急", stops = new object[] { new { st = "TH67", stop = "停", dep = "17:30" }, new { st = "TH70", stop = "停", arr = "17:35" } } });
                if (again.Ok) throw new InvalidOperationException("9684C に、折返の特発臨を2本つなげてしまいました");
                d.Log($"2本目の折返は断られた: {again.Message}");
            }),
            new(15, "後運用が 9684C → 9685C → 9686C になり、運行84・タブレットに出る", async d =>
            {
                var turns = await Turns(d);
                if (turns.GetValueOrDefault("9684C") != "9685C") throw new InvalidOperationException($"9684C の後運用が {turns.GetValueOrDefault("9684C") ?? "なし"} です（9685C のはず）");
                if (turns.GetValueOrDefault("9685C") != "9686C") throw new InvalidOperationException($"9685C の後運用が {turns.GetValueOrDefault("9685C") ?? "なし"} です（9686C のはず）");
                foreach (var r in (await List(d)).EnumerateArray())
                    d.Log($"特発臨 {r.GetProperty("number").GetString()}: {r.GetProperty("from").GetString()} {r.GetProperty("station").GetString()} {r.GetProperty("track")}番線 {r.GetProperty("dep").GetString()} → {r.GetProperty("dest").GetString()}");
                var token = await d.CrewTokenAsync("試験の車両部（折返の特発臨）", "車両部");
                var boxes = await d.CrewOnlyCallAsync(token, HttpMethod.Get, "/api/sharyo/boxes", null);
                var u84 = boxes.GetProperty("unyos").EnumerateArray().FirstOrDefault(u => u.GetProperty("unyo").GetString() == "84");
                if (u84.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("箱ダイヤに運行84 がありません");
                foreach (var no in new[] { "9684C", "9685C", "9686C" })
                    if (!u84.GetProperty("trains").EnumerateArray().Any(t => t.GetProperty("number").GetString() == no && t.GetProperty("rinji").GetBoolean()))
                        throw new InvalidOperationException($"箱ダイヤの運行84 に、特発臨の {no} が入っていません");
                var tab = await d.CrewCallAsync(token, HttpMethod.Get, "/api/tid/tablet?train=9685C", null);
                var stops = tab.GetProperty("stops").EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToList();
                if (stops.FirstOrDefault() != "新野崎" || stops.LastOrDefault() != "駒野") throw new InvalidOperationException($"9685C のタブレットの駅が {string.Join("・", stops)} です（新野崎 → 駒野のはず）");
                d.Log($"9685C のタブレット: {string.Join("・", stops)}・運行{tab.GetProperty("unyo")}");
            }),
            new(22, "通告: 9684C・9685C の後運用（折り返す特発臨）が出る", async d =>
            {
                var notices = await d.NoticesAsync();
                foreach (var (a, b) in new[] { ("9684C", "9685C"), ("9685C", "9686C") })
                {
                    var n = notices.FirstOrDefault(x => x.Train == a && x.Ticket.Any(t => t.Contains(b)))
                        ?? throw new InvalidOperationException($"{a} の後運用 {b} の通告が出ていません（{string.Join(" / ", notices.Where(x => x.Train == a).SelectMany(x => x.Ticket))}）");
                    d.Log($"通告 第{n.Number}号 {a}: {string.Join(" / ", n.Ticket)}");
                }
            }),
            new(20.5, "9684C が走っている間、9685C は自動運転の列車として出ていない", async d =>
            {
                if (await d.AiWhereAsync("9685C") is { } w) throw new InvalidOperationException($"9684C が新野崎に着く前に、9685C が出ています（{w}）");
                d.Log($"9684C: {await d.AiWhereAsync("9684C") ?? "走っていない"}");
            }),
        };
        for (var m = 26.0; m <= 57; m += 1)
            steps.Add(new(m, "折り返した特発臨が走っているか見る", async d =>
            {
                if (!seen85 && await d.AiWhereAsync("9685C") is { } w85) { seen85 = true; d.Log($"9685C: {w85}"); }
                if (!seen86 && await d.AiWhereAsync("9686C") is { } w86) { seen86 = true; d.Log($"9686C: {w86}"); }
            }));
        steps.Add(new(57.5, "9685C・9686C が折り返して走った。9684C を取り消すと、つないだ2本も取り消す", async d =>
        {
            if (!seen85) throw new InvalidOperationException($"9684C が新野崎で 9685C に折り返していません（9684C: {await d.AiStatusAsync("9684C")}）");
            if (!seen86) throw new InvalidOperationException($"9685C が駒野で 9686C に折り返していません（9685C: {await d.AiStatusAsync("9685C")}）");
            await d.PostAsync("rinji/cancel", new { number = "9684C" });
            if ((await List(d)).GetArrayLength() != 0) throw new InvalidOperationException("9684C を取り消しても、つないだ特発臨が残っています");
            var turns = await Turns(d);
            if (turns.Keys.Any(k => k is "9684C" or "9685C" or "9686C")) throw new InvalidOperationException("取り消した特発臨が計画の線に残っています");
            foreach (var no in new[] { "9686C", "9685C", "9684C" })
                if (!d.RecordLines("incidents").Any(l => l.Contains($"特発臨を取消: {no}"))) throw new InvalidOperationException($"記録に「特発臨を取消: {no}」がありません");
        }));
        return new("特発臨を折り返してつなぐ", "16:30", 60,
            "走っている 1684C から特発臨 9684C を立て、終点で折り返す特発臨 9685C・9686C を続けてつなぐ。後運用・運行・タブレット・通告に出て、自動運転の列車が折り返して走り、取り消すと一緒に消える", steps);
    }

    /// <summary>司令員の操作を入れる場面。</summary>
    public static List<Scenario> Operations() =>
    [
        new("抑止して外す", "17:30", 40, "走っている列車3本を先の駅で抑止し、6分後に外す。外したあと、詰まりが残らない",
        [
            new(3, "3本を、2つ先の駅で抑止する", async d =>
            {
                foreach (var (train, st) in (await d.UpcomingAsync(minStations: 4)).Take(3))
                {
                    await d.PostAsync("route/hold", new { train, station = st[1].Id, hold = true });
                    d.Remember("held", train, st[1].Id);
                    d.Log($"{train} を {st[1].Name} で抑止");
                }
                NoTarget(d.Recall("held").Count, "抑止できる列車");
            }),
            // 通告の下書き: 最後の変更から実際の時刻で20秒（8倍速でロープレ時刻 約2.7分）で、列車ごとに出る
            new(6.5, "通告の下書きが、抑止した列車ごとに1つずつ出ている", async d =>
            {
                var (_, ready) = await d.NoticeDraftsAsync();
                foreach (var (train, station) in d.Recall("held"))
                {
                    var mine = ready.Where(r => r.Key == $"train {train}").ToList();
                    if (mine.Count != 1) throw new InvalidOperationException($"{train} の通告の下書きが {mine.Count}つです（1つのはず）");
                    if (!mine[0].Items.Any(i => i.Kind == "hold" && i.Station == station && i.Before == null && i.After == "抑止"))
                        throw new InvalidOperationException($"{train} の通告の下書きに抑止がありません（{string.Join(" / ", mine[0].Items.Select(i => i.Text))}）");
                    d.Log($"通告の下書き {mine[0].Id}: {string.Join(" / ", mine[0].Items.Select(i => i.Text))}");
                }
            }),
            new(6.6, "試し操作: もう1本を抑止してすぐ外す", async d =>
            {
                var held = d.Recall("held").Select(h => h.Train).ToHashSet();
                foreach (var (train, st) in await d.UpcomingAsync(minStations: 4))
                {
                    if (held.Contains(train)) continue;
                    await d.PostAsync("route/hold", new { train, station = st[1].Id, hold = true });
                    await d.PostAsync("route/hold", new { train, station = st[1].Id, hold = false });
                    d.Remember("tried", train, st[1].Id);
                    d.Log($"{train} を {st[1].Name} で抑止してすぐ外した（試し操作）");
                    break;
                }
                NoTarget(d.Recall("tried").Count, "試し操作をする列車");
            }),
            new(9, "抑止を外す", async d =>
            {
                foreach (var (train, station) in d.Recall("held"))
                {
                    await d.PostAsync("route/hold", new { train, station, hold = false });
                    d.Log($"{train} の抑止を外す");
                }
            }),
            new(9.5, "運転整理の記録に、抑止と解除が1件ずつ出所つきで残り、解除は抑止の記録を指す", async d =>
            {
                var changes = await d.DiaChangesAsync();
                foreach (var (train, station) in d.Recall("held"))
                {
                    var mine = changes.Where(c => c.Kind == "hold" && c.Train == train && c.Station == station).ToList();
                    var set = mine.FirstOrDefault(c => c.Action == "set" && c.After == "抑止" && c.SourceKind == "dispatcher" && c.Operation == "route/hold");
                    if (set == null) throw new InvalidOperationException($"{train} の抑止が運転整理の記録にありません（{string.Join(" / ", mine.Select(c => c.Text))}）");
                    var clear = mine.FirstOrDefault(c => c.Action == "clear" && c.Before == "抑止" && c.Op > set.Op);
                    if (clear == null) throw new InvalidOperationException($"{train} の抑止の解除が運転整理の記録にありません（{string.Join(" / ", mine.Select(c => c.Text))}）");
                    if (clear.BeforeOp != set.Op) throw new InvalidOperationException($"{train} の解除の記録が、抑止の記録 {set.Op} を指していません（{clear.BeforeOp?.ToString() ?? "なし"}）");
                    d.Log($"運転整理の記録: {set.Op} {set.Text} → {clear.Op} {clear.Text}");
                }
            }),
            new(10.2, "試し操作は通告の下書きにならない（記録には残る）", async d =>
            {
                var (pending, ready) = await d.NoticeDraftsAsync();
                var changes = await d.DiaChangesAsync();
                foreach (var (train, _) in d.Recall("tried"))
                {
                    if (pending.Concat(ready).Any(r => r.Key == $"train {train}"))
                        throw new InvalidOperationException($"抑止してすぐ外した {train} が通告の下書きに出ています");
                    if (changes.Count(c => c.Kind == "hold" && c.Train == train) != 2)
                        throw new InvalidOperationException($"抑止してすぐ外した {train} の運転整理の記録が2件ではありません");
                }
            })
        ]),

        // D6: 司令員の出勤中は、通告の下書きを待たせる（司令用管理画面の「通告の発行待ち」）。司令員が［発行］［発行しない］を選ぶ。
        // 待っている間に同じ列車の下書きがまた出たら、1つにまとめ直す（抑止して外したなら、差し引きで消える）。退勤したら、待っていた下書きはすぐ発行する
        new("司令員の出勤中は通告を待たせる", "17:30", 20, "司令員が出勤してから4本を先の駅で抑止する。通告は出ずに4つとも発行待ちになる。1本は発行・1本は発行しない・1本は抑止を外して消え、残る1本は退勤ですぐ発行される",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(2, "4本を、2つ先の駅で抑止する", async d =>
            {
                foreach (var (train, st) in (await d.UpcomingAsync(minStations: 4)).Take(4))
                {
                    await d.PostAsync("route/hold", new { train, station = st[1].Id, hold = true });
                    d.Remember("held", train, st[1].Id);
                    d.Log($"{train} を {st[1].Name} で抑止");
                }
                if (d.Recall("held").Count < 4) NoTarget(0, "抑止できる列車（4本）");
            }),
            // 下書きは最後の変更から実際の時刻で20秒（8倍速でロープレ時刻 約2.7分）。たくさん同時に走らせると、4本の抑止を送り終えるのが遅れ、
            // 下書きの見回り（1秒ごと）も遅れるので、時刻だけに頼らず、4本そろうまで実際の時間で待つ（全場面の試験で1回だけ 0つで落ちた）
            new(5.5, "通告は出ず、4本とも発行待ちになっている", async d =>
            {
                var keys = d.Recall("held").Select(h => $"train {h.Train}").ToList();
                await WaitNoticeAsync(d, w => keys.All(k => w.Waiting.Any(x => x.Key == k)), TimeSpan.FromSeconds(40));
                var (onDuty, waiting) = await d.NoticeWaitingAsync();
                if (!onDuty) throw new InvalidOperationException("司令員が出勤中になっていません（発行待ちの口の onDuty）");
                var notices = await d.NoticesAsync();
                foreach (var (train, _) in d.Recall("held"))
                {
                    if (notices.Any(n => n.Train == train)) throw new InvalidOperationException($"司令員の出勤中なのに、{train} の通告が発行されました");
                    var mine = waiting.Where(w => w.Key == $"train {train}").ToList();
                    if (mine.Count != 1) throw new InvalidOperationException($"{train} の発行待ちが {mine.Count}つです（1つのはず）");
                    if (!mine[0].Lines.Any(l => l.EndsWith(" 抑止"))) throw new InvalidOperationException($"{train} の発行待ちの見本に抑止がありません（{string.Join(" / ", mine[0].Lines)}）");
                    d.Log($"発行待ち {mine[0].Id}: {string.Join(" / ", mine[0].Lines)}");
                }
            }),
            new(5.7, "1本目は発行、2本目は発行しない、4本目は抑止を外す", async d =>
            {
                var held = d.Recall("held");
                var (_, waiting) = await d.NoticeWaitingAsync();
                long IdOf(string train) => waiting.First(w => w.Key == $"train {train}").Id;
                await d.PostAsync($"dia-notice-waiting/{IdOf(held[0].Train)}/issue", new { });
                d.Log($"{held[0].Train} の通告を発行した");
                await d.PostAsync($"dia-notice-waiting/{IdOf(held[1].Train)}/discard", new { });
                d.Log($"{held[1].Train} の通告を発行しないことにした");
                var again = await d.TryPostAsync($"dia-notice-waiting/{IdOf(held[1].Train)}/issue", new { });
                if (again.Ok) throw new InvalidOperationException("発行しないことにした下書きを、あとから発行できました");
                await d.PostAsync("route/hold", new { train = held[3].Train, station = held[3].Station, hold = false });
                d.Log($"{held[3].Train} の抑止を外した（待っている抑止の下書きと差し引きで消えるはず）");
            }),
            // 外した1本の下書きは、外してから20秒で出て、待っている下書きとまとめ直されて消える。これも消えるまで実際の時間で待つ
            new(9.5, "発行した1本だけ通告が出て、外した1本は発行待ちから消え、残る1本はまだ待っている", async d =>
            {
                var held = d.Recall("held");
                await WaitNoticeAsync(d, w => !w.Waiting.Any(x => x.Key == $"train {held[3].Train}"), TimeSpan.FromSeconds(40));
                var notices = await d.NoticesAsync();
                var (_, waiting) = await d.NoticeWaitingAsync();
                var issued = notices.FirstOrDefault(n => n.Train == held[0].Train);
                if (issued == null || !issued.Ticket.Any(t => t.EndsWith(" 抑止"))) throw new InvalidOperationException($"{held[0].Train} の抑止の通告が発行されていません");
                d.Log($"{held[0].Train}: 第{issued.Number}号 {string.Join(" / ", issued.Ticket)}");
                if (notices.Any(n => n.Train == held[1].Train)) throw new InvalidOperationException($"発行しないことにした {held[1].Train} の通告が出ています");
                if (notices.Any(n => n.Train == held[3].Train)) throw new InvalidOperationException($"抑止して外した {held[3].Train} の通告が出ています");
                if (waiting.Any(w => w.Key == $"train {held[3].Train}"))
                    throw new InvalidOperationException($"抑止して外した {held[3].Train} が発行待ちに残っています（{string.Join(" / ", waiting.First(w => w.Key == $"train {held[3].Train}").Lines)}）");
                if (waiting.Any(w => w.Key == $"train {held[1].Train}")) throw new InvalidOperationException($"発行しないことにした {held[1].Train} が発行待ちに残っています");
                if (!waiting.Any(w => w.Key == $"train {held[2].Train}")) throw new InvalidOperationException($"{held[2].Train} が発行待ちにありません");
                if (notices.Any(n => n.Train == held[2].Train)) throw new InvalidOperationException($"司令員の出勤中なのに、{held[2].Train} の通告が発行されました");
                // 自動運転列車あての券は、発行したらサーバーが受領にする（発行待ちのものは、発行されるまで受領にしない＝通告の表にない）
                await AutoReceiptAsync(d, issued.Number, held[0].Train);
            }),
            new(9.7, "司令員が退勤する（1本は発行待ちのまま）", async d => { await d.DispatcherOffAsync(); d.Log("司令員が退勤した"); }),
            // 見直しは2秒ごと。負荷で遅れても落ちないよう、空になるまで実際の時間で待つ
            new(10.5, "退勤で、待っていた1本の通告がすぐ発行され、発行待ちは空になる", async d =>
            {
                var held = d.Recall("held");
                await WaitNoticeAsync(d, w => !w.OnDuty && w.Waiting.Count == 0, TimeSpan.FromSeconds(20));
                var (onDuty, waiting) = await d.NoticeWaitingAsync();
                if (onDuty) throw new InvalidOperationException("退勤したのに、発行待ちの口が出勤中のままです");
                if (waiting.Count > 0) throw new InvalidOperationException($"退勤したのに発行待ちが残っています（{string.Join(" / ", waiting.Select(w => w.Key))}）");
                var n = (await d.NoticesAsync()).FirstOrDefault(n => n.Train == held[2].Train);
                if (n == null || !n.Ticket.Any(t => t.EndsWith(" 抑止"))) throw new InvalidOperationException($"退勤しても {held[2].Train} の抑止の通告が発行されていません");
                d.Log($"{held[2].Train}: 第{n.Number}号 {string.Join(" / ", n.Ticket)}（退勤で発行）");
                await AutoReceiptAsync(d, n.Number, held[2].Train);
            }),
            new(11, "抑止を外す", async d =>
            {
                foreach (var (train, station) in d.Recall("held").Take(3))
                    await d.PostAsync("route/hold", new { train, station, hold = false });
            })
        ]),

        // 単線の交換駅では変えない: 対向列車のいる番線に変えると、指示どおりに両方が動けなくなる（司令員が見て決める所なので、試験では触らない）
        new("番線を変える", "12:00", 40, "複線の駅で、これから止まる駅の番線を、選べるほかの番線に変える（3回、2本ずつ。通過の駅・終着の駅は選ばない）",
        [
            new(2, "2本の番線を変える", d => ChangeTracksAsync(d, 2)),
            new(8, "2本の番線を変える", d => ChangeTracksAsync(d, 2)),
            new(14, "2本の番線を変える", d => ChangeTracksAsync(d, 2))
        ]),
        // 司令員がいないので、対向列車のいる番線に変えて両方が動けなくなったら、サーバーが番線の指示を取り消す
        new("対向列車の番線に変える", "12:00", 40, "単線の駅で、これから着く駅の番線を、そこで行き違う対向列車と同じ番線に変える（3回、1本ずつ）",
        [
            new(2, "対向列車と同じ番線に変える", ChangeToOpposingTrackAsync),
            new(8, "対向列車と同じ番線に変える", ChangeToOpposingTrackAsync),
            new(14, "対向列車と同じ番線に変える", ChangeToOpposingTrackAsync)
        ]),

        new("臨時停車と打ち切り", "07:30", 40, "通過する駅に臨時停車を入れ、1本を途中の駅で打ち切る",
        [
            new(2, "3本に臨時停車、1本を打ち切り", async d =>
            {
                var trains = await d.UpcomingAsync(minStations: 4);
                // 臨時停車: これから通過する駅（まだ進路を取っていない駅）
                var n = 0;
                foreach (var (train, st) in trains)
                {
                    var pass = st.Skip(1).FirstOrDefault(s => s.StopType == "通過" && !s.Locked);
                    if (pass == null) continue;
                    // 2本目は運転停車（停まるだけ）。通告の文面で乗降扱いと分かれることを見る
                    var kind = n == 1 ? "運転停車" : "停車";
                    await d.PostAsync("route/stop", new { train, station = pass.Id, kind });
                    d.Remember(n == 1 ? "opStop" : "tempStop", train, pass.Id);
                    d.Log($"{train} を {pass.Name} に臨時停車（{(n == 1 ? "運転停車" : "乗降扱い")}）");
                    if (++n >= 3) break;
                }
                NoTarget(n, "臨時停車を入れられる列車");
                // 打ち切り: 終着の2つ手前より前の、止まる駅
                var cuts = 0;
                foreach (var (train, st) in trains.AsEnumerable().Reverse())
                {
                    var cut = st.Skip(1).Take(st.Count - 3).FirstOrDefault(s => s.StopType != "通過" && !s.Locked);
                    if (cut == null) continue;
                    await d.PostAsync("route/stop", new { train, station = cut.Id, kind = "打ち切り" });
                    d.Remember("cut", train, cut.Id);
                    d.Log($"{train} を {cut.Name} で打ち切り");
                    cuts++;
                    break;
                }
                NoTarget(cuts, "打ち切りを入れられる列車");
            }),
            new(3, "運転整理の記録に、臨時停車（所定は通過）と打ち切りが残る", async d =>
            {
                var changes = await d.DiaChangesAsync();
                foreach (var (key, after, scheduled) in new[] { ("tempStop", "停車", "通過"), ("opStop", "運転停車", "通過"), ("cut", "打ち切り", (string?)null) })
                    foreach (var (train, station) in d.Recall(key))
                    {
                        var c = changes.FirstOrDefault(c => c.Kind == "stop" && c.Train == train && c.Station == station && c.Action == "set" && c.After == after);
                        if (c == null) throw new InvalidOperationException($"{train} の{after}が運転整理の記録にありません");
                        if (scheduled != null && c.Scheduled != scheduled) throw new InvalidOperationException($"{train} の{after}の記録の所定が {c.Scheduled ?? "なし"} です（{scheduled} のはず）");
                        if (c.SourceKind != "dispatcher" || c.Operation != "route/stop") throw new InvalidOperationException($"{train} の{after}の記録の出所・操作が違います（{c.SourceLabel}・{c.Operation}）");
                        d.Log($"運転整理の記録: {c.Op} {c.Text}");
                    }
            }),
            // 下書きは最後の変更から実際の時刻で20秒（8倍速なら、ロープレ時刻で3分ほど）。余裕を見て4分後に見る
            new(6, "通告が列車ごとに出て、運転通告券と、その駅の運転通告書に書式どおりの文面が載る", async d =>
            {
                var notices = await d.NoticesAsync();
                foreach (var (key, body, field) in new[] { ("tempStop", "臨時停車（乗降扱い）", "停車"), ("opStop", "臨時停車（運転停車）", "停車"), ("cut", "打ち切り", "打切") })
                    foreach (var (train, station) in d.Recall(key))
                    {
                        var n = notices.FirstOrDefault(n => n.Kind == "train" && n.Train == train && n.Ticket.Any(t => t.EndsWith(" " + body) || t.Contains(" " + body + "（")));
                        if (n == null)
                            throw new InvalidOperationException($"{train} の「{body}」の通告がありません（{string.Join(" / ", notices.Where(x => x.Train == train).SelectMany(x => x.Ticket))}）");
                        if (!System.Text.RegularExpressions.Regex.IsMatch(n.Number, @"^\d{6}-\d{2,}$"))
                            throw new InvalidOperationException($"通告番号 {n.Number} が「261205-01」の形ではありません");
                        if (!n.Letters.TryGetValue(station, out var letter) || !letter.Any(l => l.Field == field && l.Text.StartsWith($"{train}列車 {body}")))
                            throw new InvalidOperationException($"第{n.Number}号の {station} あての運転通告書に「{train}列車 {body}」（{field}の欄）がありません");
                        if (n.Cancelled) throw new InvalidOperationException($"第{n.Number}号が取消になっています");
                        d.Remember("notice", train, n.Number);
                        d.Log($"通告 第{n.Number}号: 券「{string.Join(" / ", n.Ticket)}」・書 {string.Join("・", n.Letters.Keys)}");
                    }
                // 番号はその日の通し番（重ならない）
                var dup = notices.GroupBy(n => n.Number).FirstOrDefault(g => g.Count() > 1);
                if (dup != null) throw new InvalidOperationException($"通告番号 {dup.Key} が2つあります");
            }),
            // 運転通告券（D4）: その列車の行路を持った乗務員のタブレットに届き、［受領］が司令用管理画面の受領の一覧に出る
            new(6.5, "運転通告券が、その列車の行路を持つ乗務員のタブレットに届き、受領できる", async d =>
            {
                var (train, _) = d.Recall("tempStop").First();
                var number = d.Recall("notice").First(x => x.Train == train).Station;
                var token = await d.CrewTokenAsync("試験の運転士（通告券）");
                // 列番を入れて行路を持つ（埋まっていれば臨変）。行路がなければ、タブレットに出している列車（train）で引く
                var byDuty = true;
                try { await d.CrewCallAsync(token, HttpMethod.Post, "/api/tid/crew/take", new { train }); }
                catch (InvalidOperationException ex) { byDuty = false; d.Log($"{train} の行路を持てないので、タブレットに出した列車で引く（{ex.Message}）"); }
                d.Remember("tabletToken", token, byDuty ? "" : train);
                var q = byDuty ? "" : $"?train={Uri.EscapeDataString(train)}";
                var got = await d.CrewCallAsync(token, HttpMethod.Get, "/api/tid/notices" + q, null);
                var t = got.GetProperty("tickets").EnumerateArray().FirstOrDefault(x => x.GetProperty("number").GetString() == number);
                if (t.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"{train} の第{number}号がタブレットに届いていません（{string.Join("・", got.GetProperty("tickets").EnumerateArray().Select(x => x.GetProperty("number").GetString()))}）");
                if (t.GetProperty("to").GetString() != $"第{train}列車 運転士" || t.GetProperty("issuer").GetString() != "館浜司令")
                    throw new InvalidOperationException($"第{number}号の宛先・発行者が違います（{t.GetProperty("to").GetString()}・{t.GetProperty("issuer").GetString()}）");
                if (t.GetProperty("receipt").ValueKind != JsonValueKind.Null) throw new InvalidOperationException($"第{number}号が、押す前から受領になっています");
                await d.CrewCallAsync(token, HttpMethod.Post, $"/api/tid/notices/{number}/receive", new { train = byDuty ? null : train });
                var after = await d.CrewCallAsync(token, HttpMethod.Get, "/api/tid/notices" + q, null);
                var t2 = after.GetProperty("tickets").EnumerateArray().First(x => x.GetProperty("number").GetString() == number);
                if (t2.GetProperty("receipt").ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"第{number}号を受領したのに、タブレットで受領になっていません");
                var admin = await d.NoticeReceiptsAsync();
                var row = admin.GetProperty("tickets").EnumerateArray().First(x => x.GetProperty("number").GetString() == number);
                var who = row.GetProperty("receipts").EnumerateArray().Select(r => r.GetProperty("name").GetString()).ToList();
                if (!who.Contains("試験の運転士（通告券）")) throw new InvalidOperationException($"受領の一覧の第{number}号に、受領した人が出ていません（{string.Join("・", who)}）");
                // ほかの列車あての券は受領できない
                var other = (await d.NoticesAsync()).FirstOrDefault(n => n.Kind == "train" && n.Train != train && !got.GetProperty("trains").EnumerateArray().Any(x => x.GetString() == n.Train));
                if (other != null)
                {
                    var refused = false;
                    try { await d.CrewCallAsync(token, HttpMethod.Post, $"/api/tid/notices/{other.Number}/receive", new { }); } catch (InvalidOperationException) { refused = true; }
                    if (!refused) throw new InvalidOperationException($"{other.Train}列車あての第{other.Number}号を、{train} の乗務員が受領できてしまいました");
                }
                d.Log($"運転通告券 第{number}号: {(byDuty ? "行路" : "列番")}で届き、受領 {t2.GetProperty("receipt").GetProperty("gameTime").GetString()}（受領の一覧: {string.Join("・", who)}）");
            }),
            new(7, "乗降扱いの臨時停車を1本、運転停車に変える（訂正）", async d =>
            {
                var (train, station) = d.Recall("tempStop").First();
                await d.PostAsync("route/stop", new { train, station, kind = "運転停車" });
                d.Remember("corrected", train, station);
                d.Log($"{train} の臨時停車を運転停車に変える");
            }),
            new(11, "訂正の通告が新しい番号で出て、前の通告を取り消し（取消の印）、正しい中身を載せ直す", async d =>
            {
                var notices = await d.NoticesAsync();
                var (train, station) = d.Recall("corrected").First();
                var old = d.Recall("notice").First(x => x.Train == train).Station; // 前の通告の番号
                var fix = notices.FirstOrDefault(n => n.Train == train && n.Cancels.Contains(old));
                if (fix == null) throw new InvalidOperationException($"{train} の第{old}号を取り消す通告がありません");
                if (fix.Number == old) throw new InvalidOperationException("訂正の通告が前と同じ番号です");
                if (!fix.Ticket.Contains($"第{old}号を取消") || !fix.Ticket.Any(t => t.Contains("臨時停車（運転停車）")))
                    throw new InvalidOperationException($"第{fix.Number}号の券に、取消と正しい中身がありません（{string.Join(" / ", fix.Ticket)}）");
                if (!fix.Letters.TryGetValue(station, out var letter) || !letter.Any(l => l.Field == "その他" && l.Text == $"第{old}号を取り消す。"))
                    throw new InvalidOperationException($"第{fix.Number}号の {station} あての運転通告書に「第{old}号を取り消す。」がありません");
                var prev = notices.First(n => n.Number == old);
                if (!prev.Cancelled || prev.CancelledBy != fix.Number) throw new InvalidOperationException($"第{old}号に取消の印（第{fix.Number}号）が付いていません");
                // 信号制御盤のある駅なら、盤の FAX にも同じ運転通告書が届き、前の通告書に取消の印が付く
                if (await d.RelayFaxAsync(station) is { } fax)
                {
                    if (!fax.TryGetValue(fix.Number, out var fl) || !fl.Lines.Any(l => l.Field == "その他" && l.Text == $"第{old}号を取り消す。"))
                        throw new InvalidOperationException($"{station} の信号制御盤の FAX に第{fix.Number}号（第{old}号を取り消す。）が届いていません");
                    if (!fax.TryGetValue(old, out var ol) || !ol.Cancelled)
                        throw new InvalidOperationException($"{station} の信号制御盤の FAX の第{old}号に取消の印が付いていません");
                    d.Log($"{station} の信号制御盤の FAX: 第{fix.Number}号が届き、第{old}号は取消");
                }
                d.Log($"訂正 第{fix.Number}号: {string.Join(" / ", fix.Ticket)}（第{old}号は取消）");
            }),
            new(11.5, "タブレットで、前の券に取消の印が付き、訂正の券がまだ受領していない券として届く", async d =>
            {
                var (train, _) = d.Recall("corrected").First();
                var (token, shown) = d.Recall("tabletToken").First();
                var got = await d.CrewCallAsync(token, HttpMethod.Get, "/api/tid/notices" + (shown.Length > 0 ? $"?train={Uri.EscapeDataString(shown)}" : ""), null);
                var list = got.GetProperty("tickets").EnumerateArray().Where(x => x.GetProperty("train").GetString() == train).ToList();
                var old = d.Recall("notice").First(x => x.Train == train).Station;
                var prev = list.FirstOrDefault(x => x.GetProperty("number").GetString() == old);
                if (prev.ValueKind != JsonValueKind.Object || !prev.GetProperty("cancelled").GetBoolean())
                    throw new InvalidOperationException($"タブレットの第{old}号に取消の印がありません");
                var fix = list.FirstOrDefault(x => x.GetProperty("cancels").EnumerateArray().Any(c => c.GetString() == old));
                if (fix.ValueKind != JsonValueKind.Object) throw new InvalidOperationException($"訂正の券がタブレットに届いていません");
                if (fix.GetProperty("receipt").ValueKind != JsonValueKind.Null) throw new InvalidOperationException("訂正の券が、押す前から受領になっています");
                if (list.IndexOf(fix) > list.IndexOf(prev)) throw new InvalidOperationException("タブレットの券が新しい順に並んでいません");
                d.Log($"タブレット: 第{fix.GetProperty("number").GetString()}号（訂正・未受領）・第{old}号（取消）");
            })
        ]),

        new("時刻を飛ばす", "17:30", 40, "走らせている途中で、ロープレ時刻を1時間半先に飛ばす（列車を途中の駅から出し直す）",
        [
            // 17:30 の始めから 4.1分後（17:34:06）に飛ばす。ダイヤの出現は 17:33:03（1799C）の次が 17:35:12（1782C）で、この間は出現がない。
            // 5分後（17:35:00）だと 1782C の出現と重なり、出た直後の対向待ちのまま消えて「詰まりで消した」になることがあった
            new(4.1, "ロープレ時刻を 19:00 にする", async d =>
            {
                await d.PostAsync("clock", new { time = "19:00:00", running = true });
                d.Log("ロープレ時刻を 19:00 に設定");
            })
        ]),

        // 11/28 本番: ユーザーが 1325A（三郷から来る下り）を、ゲームで始められる赤山町3番線で 13:30 に始めた。三郷から来る 1341 が
        // 赤山町3番線に入れず、単線区間の三郷〜赤山町・赤山町〜西赤山で待ち合って詰まった。
        // 1325A は、自動運転の 1325A が三郷から走って赤山町に着くまで出現待ち（在線も出さない）にし、着いたら引き継ぐ
        new("赤山町で先に始める", "13:30", 35, "三郷から来る 1325A を、ユーザーが赤山町3番線で先に始める（1341 が三郷から来る前）。自動運転の 1325A が三郷から着くまで出現待ちにし、着いたら引き継ぐ",
        [
            new(0.5, "ユーザーの 1325A を赤山町3番線で始める", async d =>
            {
                await d.JoinPlayerAsync("1325A", ["TH58_9LCT"]);
                d.Log("1325A（ユーザーの代わり）が赤山町3番線で運転画面に入った");
            }),
            new(5, "1325A が出現待ちになっている", async d =>
            {
                var reason = await d.AppearReasonAsync("1325A");
                if (reason?.StartsWith("三郷から来る自動運転の", StringComparison.Ordinal) != true)
                    throw new InvalidOperationException($"1325A が赤山町で待っていません（出現待ちの理由: {reason ?? "なし"}）");
                d.Log($"1325A は出現待ち: {reason}");
            }),
            new(24, "1325A を引き継いだ（自動運転の 1325A が三郷から着いた）", async d =>
            {
                if (await d.AppearReasonAsync("1325A") is { } reason) throw new InvalidOperationException($"1325A がまだ出現待ちです: {reason}");
                if (await d.AiTrainsAsync() is var ai && ai.Contains("1325A")) throw new InvalidOperationException("自動運転の 1325A が残っています");
                // 引き継いだ列車のゲームに、赤山町の出発の進路を送っている（自動運転の列車のときに開いた進路を、外してしまわない）
                var routes = d.PlayerRoutes();
                if (!routes.Any(r => r.Interlocking.StartsWith("赤山町", StringComparison.Ordinal) && r.RouteName == "5L"))
                    throw new InvalidOperationException($"引き継いだ 1325A のゲームに、赤山町の出発 5L が来ていません（来ている進路: {string.Join(" ", routes.Select(r => r.Interlocking + " " + r.RouteName))}）");
                d.Log("1325A を引き継いだ（赤山町の出発 5L が来ている）。ユーザーの代わりは運転画面を出る（継続乗務の在線を残し、3分で自動運転の列車が引き継ぐ）");
                d.LeavePlayer();
            })
        ]),

        new("赤山町で確定してから遅れて入る", "13:30", 35, "1325A の列番を確定しただけで、運転画面にはまだ入らない。自動運転の 1325A は三郷から時刻どおり出て、赤山町で待つ。着いたあとでユーザーが赤山町で入ったら、すぐ引き継ぐ",
        [
            new(0.5, "1325A の列番を確定する（運転画面にはまだ入らない）", async d =>
            {
                await d.JoinPlayerAsync("1325A", [], inGame: false);
                d.Log("1325A を確定した（運転画面の外）");
            }),
            new(20.5, "自動運転の 1325A が三郷から時刻どおり出ている", async d =>
            {
                if (!(await d.AiTrainsAsync()).Contains("1325A")) throw new InvalidOperationException("自動運転の 1325A が出ていません（確定した列番なので出さないまま）");
                d.Log($"自動運転の 1325A: {await d.AiStatusAsync("1325A")}");
            }),
            new(23, "ユーザーが赤山町3番線で運転画面に入る", async d =>
            {
                d.Log($"自動運転の 1325A: {await d.AiStatusAsync("1325A")}");
                d.EnterPlayer(["TH58_9LCT"]);
                d.Log("1325A（ユーザーの代わり）が赤山町3番線で運転画面に入った");
            }),
            new(26, "1325A を引き継いだ", async d =>
            {
                if (await d.AppearReasonAsync("1325A") is { } reason) throw new InvalidOperationException($"1325A がまだ出現待ちです: {reason}");
                if ((await d.AiTrainsAsync()).Contains("1325A")) throw new InvalidOperationException($"自動運転の 1325A が残っています: {await d.AiStatusAsync("1325A")}");
                d.Log("1325A を引き継いだ。ユーザーの代わりは運転画面を出る");
                d.LeavePlayer();
            })
        ]),

        // 三郷から出す下り（出現前の自動運転列車）は、出す前から、その先で通る単線区間（赤山町〜西赤山）の走行順にも入る。
        // 入らないと、西赤山の上りが先に単線区間を取り、ダイヤの行き違いが崩れていた（11/28）。
        // 1206A（上り・西赤山 12:19 発）→ 1103A（下り・三郷 12:24 発）→ 1242（上り）の順が、ダイヤの区間に入る順
        new("三郷から来る下りの走行順", "12:15", 25, "三郷に出す前の 1103A が、赤山町〜三郷だけでなく赤山町〜西赤山の走行順にも、ダイヤの順で入り、そのとおりに走る",
        [
            new(1, "出現前の 1103A が、赤山町〜西赤山の走行順で 1206A のあと・1242 の前にいる", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                int At(string t) => order.IndexOf(t);
                if (At("1103A") < 0 || At("1206A") < 0 || At("1242") < 0 || !(At("1206A") < At("1103A") && At("1103A") < At("1242")))
                    throw new InvalidOperationException($"赤山町〜西赤山の走行順が違います: {string.Join(" ", order)}");
                if (!(await d.SectionOrderAsync("TH58", "TH57")).Contains("1103A"))
                    throw new InvalidOperationException("赤山町〜三郷の走行順に 1103A がいません");
                d.Log($"赤山町〜西赤山の走行順: {string.Join(" ", order)}");
            }),
            new(17, "1103A が赤山町〜西赤山を通り終えている（1242 より先に通った）", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                if (order.Contains("1103A")) throw new InvalidOperationException($"1103A がまだ赤山町〜西赤山を通っていません: {string.Join(" ", order)}");
                d.Log($"12:32 の赤山町〜西赤山の走行順: {string.Join(" ", order)}");
            })
        ]),

        // 11/29 本番: 司令員が単線区間の走行順を入れると、両端の駅の出発順序が黙って作られ、それを「司令員が入れた出発順序」と思った処理が
        // 番線を待避の番線へ変えていた。走行順だけを入れた駅は、出発順序を手で決めたことにしない（番線も変えない）。走行順どおりには走る。
        // 赤山町〜西赤山（TH59〜TH58）で、1206A → 1103A → 1242 の、いまの自動の走行順をそのまま手で入れる
        new("司令員が走行順を入れる", "12:15", 25, "赤山町〜西赤山の走行順を手で入れる。両端の駅の出発順序は手で決めたことにならず、走行順の列車の番線も変わらず、走行順どおりに走る",
        [
            new(1, "赤山町〜西赤山の走行順を、いまの並びのまま手で入れる", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                if (!(order.IndexOf("1206A") is var a and >= 0 && order.IndexOf("1103A") is var b and >= 0 && order.IndexOf("1242") is var c and >= 0 && a < b && b < c))
                    throw new InvalidOperationException($"赤山町〜西赤山の走行順が思っていた並びと違います: {string.Join(" ", order)}");
                await d.PostAsync("route/section-order", new { a = "TH59", b = "TH58", trains = order });
                foreach (var (train, st) in await d.UpcomingAsync(minStations: 0))
                foreach (var s in st.Where(s => order.Contains(train) && s.Id is "TH58" or "TH59" && s.Track != null))
                    d.Remember("track", train, $"{s.Id}:{s.Track}");
                d.Log($"走行順を入れた: {string.Join(" ", order)}");
            }),
            new(2, "両端の駅に、手で決めた出発順序が出ていない", async d =>
            {
                foreach (var id in new[] { "TH58", "TH59" })
                    if (await d.FixedOrderAsync(id) is { } fixedText)
                        throw new InvalidOperationException($"{id} に手で決めた出発順序が出ています（走行順から作った）: {fixedText}");
                var order = await d.SectionOrderAsync("TH59", "TH58");
                if (!order.Contains("1103A")) throw new InvalidOperationException($"入れた走行順が出ていません: {string.Join(" ", order)}");
                d.Log("両端の駅の出発順序は自動のまま");
            }),
            new(17, "1103A が 1242 より先に赤山町〜西赤山を通った。走行順の列車の番線が変わっていない", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                if (order.Contains("1103A")) throw new InvalidOperationException($"1103A がまだ赤山町〜西赤山を通っていません: {string.Join(" ", order)}");
                var now = (await d.UpcomingAsync(minStations: 0)).ToDictionary(t => t.Train, t => t.Stations);
                foreach (var (train, was) in d.Recall("track"))
                {
                    var (id, track) = (was.Split(':')[0], was.Split(':')[1]);
                    if (now.GetValueOrDefault(train)?.FirstOrDefault(s => s.Id == id) is { Track: { } t } && t.ToString() != track)
                        throw new InvalidOperationException($"{train} の {id} の番線が {track}番線 → {t}番線 に変わりました");
                }
                d.Log($"12:32 の赤山町〜西赤山の走行順: {string.Join(" ", order)}");
            })
        ]),

        // 走行順の表に出ている出現前の列車を並べ替えて「この順で決定」を押すと、出現前の列車だけ外して保存し、所定の順に戻っていた。
        // 決めた順のまま入り、出たあともその順で走る。
        // 三郷〜赤山町（TH58〜TH57）と赤山町〜西赤山（TH59〜TH58）で、出現前の 1103A を、ダイヤとは逆に 1206A より先にして入れる
        // （赤山町〜西赤山だけを入れ替えると、三郷〜赤山町は 1206A が先のままなので、互いに待つ輪になり断られる）
        new("走行順に出現前の列車を入れる", "12:15", 25, "三郷〜赤山町・赤山町〜西赤山の走行順に、出現前の 1103A を 1206A より先にして入れる。決めた順が保たれ、1103A が 1206A より先に走る",
        [
            // 1206A は西赤山で 1103A を10分ほど待つ。司令員がいないと、10分遅れた自動運転列車は消える
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(1, "出現前の 1103A を先頭にして、三郷〜赤山町・赤山町〜西赤山の走行順を入れる", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                if (!(order.IndexOf("1206A") is var a and >= 0 && order.IndexOf("1103A") is var b and >= 0 && order.IndexOf("1242") is var c and >= 0 && a < b && b < c))
                    throw new InvalidOperationException($"赤山町〜西赤山の走行順が思っていた並びと違います: {string.Join(" ", order)}");
                foreach (var (a2, b2) in new[] { ("TH58", "TH57"), ("TH59", "TH58") })
                {
                    var mine = new List<string> { "1103A" };
                    mine.AddRange((await d.SectionOrderAsync(a2, b2)).Where(t => t != "1103A"));
                    await d.PostAsync("route/section-order", new { a = a2, b = b2, trains = mine });
                    d.Log($"{a2}〜{b2} の走行順を入れた: {string.Join(" ", mine)}");
                }
            }),
            .. new double[] { 1.5, 4, 8, 10 }.Select(m => new Step(m, "1103A が 1206A より先のまま（1103A が通り終えるまで）", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                int i = order.IndexOf("1103A"), j = order.IndexOf("1206A");
                if (m <= 4 && i < 0) throw new InvalidOperationException($"1103A が走行順にいません: {string.Join(" ", order)}");
                if (i >= 0 && j < 0) throw new InvalidOperationException($"1206A が 1103A より先に通りました: {string.Join(" ", order)}");
                if (i > j) throw new InvalidOperationException($"決めた順が、所定の順に戻りました: {string.Join(" ", order)}");
                d.Log($"赤山町〜西赤山の走行順: {string.Join(" ", order)}");
            })),
            new(18, "1103A に続いて 1206A も赤山町〜西赤山を通った", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                if (order.Contains("1103A") || order.Contains("1206A")) throw new InvalidOperationException($"まだ赤山町〜西赤山を通っていません: {string.Join(" ", order)}");
                if (await d.StationsOfAsync("1206A") == null) throw new InvalidOperationException("1206A が走っていません（途中で消えた）");
                d.Log($"赤山町〜西赤山の走行順: {string.Join(" ", order)}");
            })
        ]),

        // 赤山町で待っている間にロープレ時刻を飛ばすと、三郷から走ってくる自動運転の列車も消える。飛ばした先の時刻で 1325A がもう赤山町を
        // 過ぎているはずでも、待っているユーザーのために、もう一度三郷から走らせて引き継ぐ（待ちっぱなしにしない）
        // 引き継いだあとは見ない（ユーザーの代わりは運転しないので、長く走らせると赤山町に止まったままになり、後ろが詰まる）
        new("赤山町で待つ間に時刻を飛ばす", "13:30", 13, "ユーザーが赤山町3番線で 1325A を待っている間に、ロープレ時刻を 14:20 に飛ばす。自動運転の 1325A をもう一度三郷から走らせて引き継ぐ",
        [
            new(0.5, "ユーザーの 1325A を赤山町3番線で始める", async d =>
            {
                await d.JoinPlayerAsync("1325A", ["TH58_9LCT"]);
                d.Log("1325A（ユーザーの代わり）が赤山町3番線で運転画面に入った");
            }),
            new(5, "ロープレ時刻を 14:20 にする", async d =>
            {
                await d.PostAsync("clock", new { time = "14:20:00", running = true });
                d.Log("ロープレ時刻を 14:20 に設定");
            }),
            new(9, "1325A を引き継いだ（自動運転の 1325A がもう一度三郷から着いた）", async d =>
            {
                if (await d.AppearReasonAsync("1325A") is { } reason) throw new InvalidOperationException($"1325A がまだ出現待ちです: {reason}");
                if (await d.AiTrainsAsync() is var ai && ai.Contains("1325A")) throw new InvalidOperationException("自動運転の 1325A が残っています");
                d.Log("1325A を引き継いだ。ユーザーの代わりは運転画面を出る");
                d.LeavePlayer();
            })
        ]),

        new("赤山町で確定したまま来ない", "13:30", 35, "1325A の列番を確定したまま、運転画面に入らない。自動運転の 1325A は赤山町で発車時刻から3分待ち、そのあと自動運転のまま先へ行く（3番線をふさぎ続けない）",
        [
            new(0.5, "1325A の列番を確定する（運転画面には入らない）", async d =>
            {
                await d.JoinPlayerAsync("1325A", [], inGame: false);
                d.Log("1325A を確定した（運転画面の外）");
            }),
            new(23, "自動運転の 1325A が赤山町でユーザーを待っている", async d =>
            {
                var status = await d.AiStatusAsync("1325A");
                if (status?.Contains("ユーザーの列車（1325A）を待っています") != true) throw new InvalidOperationException($"自動運転の 1325A が赤山町で待っていません: {status ?? "走っていない"}");
                d.Log($"自動運転の 1325A: {status}");
            }),
            new(30, "自動運転の 1325A が待つのをやめて先へ行った", async d =>
            {
                var status = await d.AiStatusAsync("1325A");
                if (status?.Contains("待っています") == true) throw new InvalidOperationException($"自動運転の 1325A がまだ赤山町で待っています: {status}");
                d.Log($"自動運転の 1325A: {status ?? "もういない"}");
            })
        ]),

        // 11/28 本番: 1797D（6両）が江ノ原信号場10番線で 2096 に変わり、20:15 に入換 11R で13番線へ入った。6両は13番線に入りきらず、
        // 最後尾が入換の進路の回路（TH66S_51イT）に残ったまま止まるので、「入換が終わった（番線に入った）」にならず、出発 2R を出さずに
        // 30分止まった（そのあいだ単線区間の対向列車も待たされた）。番線に入って止まったら、入換は終わりとする
        new("江ノ原信号場で6両が入換", "19:50", 40, "6両の 2096 が江ノ原信号場10番線から入換 11R で13番線へ入り、入りきらずに止まっても、出発 2R を出して走る",
        [
            new(33, "2096 が江ノ原信号場を出た", async d =>
            {
                if (await d.StationsOfAsync("2096") is { } st && st.FirstOrDefault(s => s.Name.StartsWith("江ノ原")) is { } en)
                    throw new InvalidOperationException($"2096 がまだ江ノ原信号場を出ていません（番線 {en.Track}）");
                d.Log("2096 は江ノ原信号場を出た");
            })
        ]),

        // 赤山町を通過する特急（1209A）でも、ユーザーは赤山町3番線からしか始められない。列番を確定していれば、三郷を出る前に
        // 赤山町3番線の臨時停車にし、自動運転の列車がそこで止まってユーザーに引き継ぐ
        new("赤山町で通過の特急を始める", "13:10", 22, "赤山町を通過する 1209A の列番を確定しておき、赤山町3番線で運転画面に入る。自動運転の 1209A は赤山町3番線に臨時停車して引き継ぐ",
        [
            new(0.5, "1209A の列番を確定する（運転画面にはまだ入らない）", async d =>
            {
                await d.JoinPlayerAsync("1209A", [], inGame: false);
                d.Log("1209A を確定した（運転画面の外）");
            }),
            new(14, "ユーザーが赤山町3番線で運転画面に入る", async d =>
            {
                d.EnterPlayer(["TH58_9LCT"]);
                d.Log($"1209A（ユーザーの代わり）が赤山町3番線で運転画面に入った。出現待ち: {await d.AppearReasonAsync("1209A") ?? "なし"}");
            }),
            new(20, "1209A を引き継いだ（自動運転の 1209A が赤山町3番線に止まった）", async d =>
            {
                if (await d.AppearReasonAsync("1209A") is { } reason) throw new InvalidOperationException($"1209A がまだ出現待ちです: {reason}");
                if ((await d.AiTrainsAsync()).Contains("1209A")) throw new InvalidOperationException($"自動運転の 1209A が残っています: {await d.AiStatusAsync("1209A")}");
                d.Log("1209A を引き継いだ。ユーザーの代わりは運転画面を出る");
                d.LeavePlayer();
            })
        ]),

        new("自動運転の切り入れ", "12:00", 30, "自動運転列車をナシにして全部消し、1分後にアリに戻す",
        [
            new(5, "自動運転列車をナシにする", async d => { await d.PostAsync("ai-trains/mode", new { on = false }); d.Log("ナシにした"); }),
            new(6, "自動運転列車をアリに戻す", async d => { await d.PostAsync("ai-trains/mode", new { on = true }); d.Log("アリに戻した"); })
        ]),

        // 11/28 本番: 津崎1番線（待避線）で 1310A に抜かれる 1274 が、待避中に浜園の出発 3R を取り、浜園1番線に入る 1310A の出発をふさいでいた
        // （浜園は出発も場内と一緒に開ける駅。手前の駅の出発が先、の決まりが出発に効いていなかった）。
        // 1274: 津崎 13:03:45 着・13:06:30 発（1番線）、1310A: 津崎 13:05:10 通過・浜園 13:06:05 通過（1番線）
        new("津崎で待避する列車は浜園の出発を取らない", "12:58", 12, "津崎1番線で 1310A の通過を待つ 1274 が、浜園の出発を先に取らない。1310A が先に浜園を通る",
        [
            new(6.75, "待避中の 1274 が浜園の出発を取っていない", async d =>
            {
                var status = await d.StatusAtAsync("1274", "TH70");
                if (status != null && (status.Contains("出発開通") || status.Contains("出発要求中")))
                    throw new InvalidOperationException($"津崎で待避中の 1274 が浜園の出発を取っています（{status}）");
                d.Log($"1274 の浜園: {status ?? "なし"}・津崎: {await d.StatusAtAsync("1274", "TH71") ?? "なし"}");
            }),
            new(10.5, "1310A が浜園を通った", async d =>
            {
                if (await d.StatusAtAsync("1310A", "TH70") is { } st) throw new InvalidOperationException($"1310A がまだ浜園を通っていません（{st}）");
                d.Log($"1310A は浜園を通った。1274 の浜園: {await d.StatusAtAsync("1274", "TH70") ?? "なし"}");
            })
        ]),

        // 11/29 本番の報告: ユーザーが列番を入れた（次の列番がユーザーの列車になった）自動運転の列車が「ここで消します」のまま消えず、
        // 新野崎1番線に止まり続けて後ろが詰まった。今は、列番を入れただけではユーザーの列車としない（2026-12-23 ユーザー）ので、そのまま折り返して走る。
        // 1260: 新野崎1番線 12:31:25 着 → 入換で引き上げて 1261（12:52）。1261 をユーザーが入れたまま来ない
        new("列番を入れただけの折り返しを走らせる", "12:20", 38, "1261 の列番を確定したまま来ない。新野崎1番線に着いた自動運転の 1260 は、入換で引き上げて 1261 になり、時刻どおり走る",
        [
            new(0.5, "1261 の列番を確定する（運転画面にはまだ入らない）", async d =>
            {
                await d.JoinPlayerAsync("1261", [], inGame: false);
                d.Log($"1261 を確定した（運転画面の外）。自動運転の 1260: {await d.AiStatusAsync("1260") ?? "いない"}");
            }),
            new(37, "1260 は 1261 になり、新野崎を出ている", async d =>
            {
                var ai = await d.AiTrainsAsync();
                if (ai.Contains("1260")) throw new InvalidOperationException($"自動運転の 1260 のままです: {await d.AiStatusAsync("1260")}");
                if (!ai.Contains("1261")) throw new InvalidOperationException("自動運転の 1261 が走っていません（列番を入れただけで消した）");
                if (await d.StatusAtAsync("1261", "TH67") is { } st) throw new InvalidOperationException($"1261 がまだ新野崎を出ていません（{st}）");
                d.Log($"自動運転の 1261: {await d.AiStatusAsync("1261")}");
            })
        ]),

        // 赤山町の引き継ぎを、ほかの駅にも広げたもの（2026-12-23 ユーザー）。1284C: 館浜 12:44:00 発 → 浜園1番線 12:52:10 着・12:52:40 発 → 大道寺 13:00:15 着
        new("途中の駅で先に始めて抜ける", "12:42", 20, "自動運転の 1284C が浜園に着く前に、ユーザーが浜園1番線で 1284C を始める。着くまで出現待ちにし、着いたら引き継ぐ。運転画面を出たら、残った在線を操作ですぐに自動運転へ引き継ぐ",
        [
            new(0.5, "1284C の列番を確定する（運転画面にはまだ入らない）", async d => await d.JoinPlayerAsync("1284C", [], inGame: false)),
            new(6, "自動運転の 1284C が走っている。ユーザーが浜園1番線で運転画面に入る", async d =>
            {
                if (!(await d.AiTrainsAsync()).Contains("1284C")) throw new InvalidOperationException("自動運転の 1284C が走っていません（列番を入れただけで消した）");
                d.EnterPlayer(["TH70_1RAT"]);
            }),
            new(7.5, "1284C が出現待ちで、自動運転の 1284C は走り続けている", async d =>
            {
                var reason = await d.AppearReasonAsync("1284C");
                if (reason?.StartsWith("自動運転の ", StringComparison.Ordinal) != true) throw new InvalidOperationException($"1284C が浜園で待っていません（出現待ちの理由: {reason ?? "なし"}）");
                if (!(await d.AiTrainsAsync()).Contains("1284C")) throw new InvalidOperationException("着く前に、自動運転の 1284C を消しています");
                d.Log($"1284C は出現待ち: {reason}");
            }),
            new(11.5, "1284C を引き継いだ。浜園の出発の進路が来ている。運転画面を出る", async d =>
            {
                if (await d.AppearReasonAsync("1284C") is { } reason) throw new InvalidOperationException($"1284C がまだ出現待ちです: {reason}");
                if ((await d.AiTrainsAsync()).Contains("1284C")) throw new InvalidOperationException($"自動運転の 1284C が残っています: {await d.AiStatusAsync("1284C")}");
                var routes = d.PlayerRoutes();
                if (!routes.Any(r => r.Interlocking.StartsWith("浜園", StringComparison.Ordinal))) throw new InvalidOperationException($"引き継いだ 1284C のゲームに、浜園の進路が来ていません（{string.Join(" ", routes.Select(r => r.RouteName))}）");
                d.LeavePlayer();
            }),
            new(12.5, "残った在線を、操作で自動運転に引き継ぐ", async d =>
            {
                var ids = await d.GhostIdsAsync("1284C");
                if (ids.Count != 1) throw new InvalidOperationException($"1284C の継続乗務の在線が {ids.Count}本です");
                await d.PostAsync("continue/auto", new { id = ids[0] });
                if ((await d.GhostsAsync()).Contains("1284C") || !(await d.AiTrainsAsync()).Contains("1284C")) throw new InvalidOperationException("1284C を自動運転に引き継いでいません");
                d.Log($"自動運転の 1284C: {await d.AiStatusAsync("1284C")}");
            }),
            new(18, "自動運転の 1284C が浜園を出ている", async d =>
            {
                if (await d.StatusAtAsync("1284C", "TH70") is { } st) throw new InvalidOperationException($"1284C がまだ浜園を出ていません（{st}）");
                d.Log($"自動運転の 1284C: {await d.AiStatusAsync("1284C") ?? "いない"}");
            })
        ]),

        // 11/29 本番の報告: ユーザーが運転画面を出たあとの継続乗務の在線が、引き継がれないまま残り、番線をふさいで詰まりのきっかけになった。
        // 運転画面の外で同じ列番を入れたまま接続している（在線を残して出た本人）と、番線の在線の引き継ぎが「プレイヤーが運転しています」で
        // いつまでも失敗していた。2283C は館浜2番線 22:33:25 着 → 折り返し 2382B（23:00 発）。館浜2番線は次に 24:00 まで使わない。
        // 引き継ぎは在線を残してから実際の時刻で3分（8倍速ならロープレ時刻で24分）
        new("館浜で継続乗務の在線を引き継ぐ", "22:20", 52, "2382B を確定しておき、館浜2番線で運転画面に入って出る（接続したまま）。自動運転の 2283C は着いて 2382B になり、入ったユーザーに引き継ぐ。残した 2382B の在線は3分で自動運転の列車が引き継ぐ",
        [
            new(0.5, "2382B の列番を確定する（運転画面にはまだ入らない）", async d =>
            {
                await d.JoinPlayerAsync("2382B", [], inGame: false);
                d.Log($"2382B を確定した（運転画面の外）。自動運転の 2283C: {await d.AiStatusAsync("2283C") ?? "いない"}");
            }),
            new(15, "自動運転の 2283C が館浜2番線で 2382B になっている。ユーザーが館浜2番線で運転画面に入る", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("2283C")) throw new InvalidOperationException($"自動運転の 2283C が消えていません: {await d.AiStatusAsync("2283C")}");
                d.EnterPlayer(["TH76_5LBT"]);
                if (!(await d.AiTrainsAsync()).Contains("2382B")) throw new InvalidOperationException("自動運転の 2382B がいません（列番を入れただけで消した）");
                d.Log("2382B（ユーザーの代わり）が館浜2番線で運転画面に入った");
            }),
            new(17, "2382B が在線に出ている。運転画面を出る（接続したまま、列番も入れたまま）", async d =>
            {
                if (await d.AppearReasonAsync("2382B") is { } reason) throw new InvalidOperationException($"2382B が出現待ちです: {reason}");
                d.LeavePlayer();
                d.Log("2382B は運転画面を出た");
            }),
            new(19, "2382B の継続乗務の在線が残っている", async d =>
            {
                if (!(await d.GhostsAsync()).Contains("2382B")) throw new InvalidOperationException("2382B の継続乗務の在線が残っていません");
                d.Log("2382B の在線が館浜2番線に残っている");
            }),
            new(48, "残した 2382B の在線を、自動運転の列車が引き継いだ", async d =>
            {
                if ((await d.GhostsAsync()).Contains("2382B")) throw new InvalidOperationException("2382B の継続乗務の在線が残ったままです（引き継いでいない）");
                d.Log($"2382B の在線は残っていない。自動運転の 2382B: {await d.AiStatusAsync("2382B") ?? "いない"}");
                if (!(await d.AiTrainsAsync()).Contains("2382B")) throw new InvalidOperationException("自動運転の 2382B が走っていません（在線を引き継がずに消した）");
            })
        ]),

        // 11/29 ユーザーの報告: 臨時列車の 回1181 を運転し、浜園で 1181B に変えたあと、自動運転の列車が出てきた。列番を変えると前の列番は
        // ユーザーの列車でなくなり、始発駅の発車から10分以内なら、自動運転でまた出していた（続きの列番がもう走っているのを見ていなかった）。
        // 所定のダイヤで同じ形: 回1314A（館浜2番線 13:36 発 → 駒野 6T）→ 折り返して 回1415A。館浜2番線の 1215A（13:16:50 着）が 回1314A になる
        new("列番を変えたあと前の列番を出さない", "13:30", 16, "ユーザーの代わりが 回1314A で館浜2番線に出て、館浜の発車前に 回1415A（駒野 6T）に列番を変える。自動運転の 回1314A を館浜にまた出さない",
        [
            new(0.5, "回1314A で館浜2番線に出る", async d =>
            {
                await d.JoinPlayerAsync("回1314A", ["TH76_5LBT"]);
                d.Log($"回1314A（ユーザーの代わり）が館浜2番線で運転画面に入った。自動運転の 1215A: {await d.AiStatusAsync("1215A") ?? "いない"}");
            }),
            new(3, "回1314A が在線に出ている。回1415A に列番を変えて駒野 6T に出る", async d =>
            {
                if (await d.AppearReasonAsync("回1314A") is { } reason) throw new InvalidOperationException($"回1314A が出現待ちのままです: {reason}");
                d.RenamePlayer("回1415A", ["TH75_6T"]);
                d.Log("回1415A に列番を変えた（駒野 6T）");
            }),
            new(8, "自動運転の 回1314A を出していない（館浜 13:36 発の2分前を過ぎた）", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("回1314A")) throw new InvalidOperationException($"自動運転の 回1314A を出しています: {await d.AiStatusAsync("回1314A")}");
                d.Log("自動運転の 回1314A は出ていない");
            }),
            new(14, "まだ 回1314A を出していない（発車から10分の間）", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("回1314A")) throw new InvalidOperationException($"自動運転の 回1314A を出しています: {await d.AiStatusAsync("回1314A")}");
                d.Log("自動運転の 回1314A は出ていない");
                d.LeavePlayer();
            })
        ]),

        // 12/20 本番: 館浜→駒野の入庫の 回2220A をユーザーが走らせ、駒野に着いて行路の次の 回2299（別の運用。駒野 6T 22:33 発）に変えると、
        // 自動運転の 回2220A が館浜1番線に出て、同じ列車が2度走った。回2299 は 回2220A の続きでないので、続きの列番を見る確かめ
        // （上の「列番を変えたあと前の列番を出さない」）では分からない。ユーザーが動かした列番は、もう走ったものとして出さない
        new("入庫したあと同じ列番を出さない", "22:20", 20, "ユーザーの代わりが 回2220A で館浜1番線から駒野へ入庫し、駒野で 回2299 に列番を変える。発車から10分の間、自動運転の 回2220A を館浜に出さない",
        [
            new(0.5, "回2220A で館浜1番線に出る", async d =>
            {
                await d.JoinPlayerAsync("回2220A", ["TH76_5LAT"]);
                d.Log($"回2220A（ユーザーの代わり）が館浜1番線で運転画面に入った。自動運転の 回2220A: {await d.AiStatusAsync("回2220A") ?? "いない"}");
            }),
            new(9.5, "回2220A が館浜を発車する（22:29:30）", async d =>
            {
                if (await d.AppearReasonAsync("回2220A") is { } reason) throw new InvalidOperationException($"回2220A が出現待ちのままです: {reason}");
                d.DrivePlayer(["TH76_22T"], 45);
                d.Log("回2220A が館浜を発車した（TH76_22T を 45km/h）");
            }),
            new(11.5, "回2220A が駒野5番線に着き、回2299 に列番を変えて駒野 6T に出る", d =>
            {
                d.DrivePlayer(["TH75_5T"], 0);
                d.RenamePlayer("回2299", ["TH75_6T"]);
                d.Log("駒野に着いて、回2299 に列番を変えた（駒野 6T）");
                return Task.CompletedTask;
            }),
            new(14, "自動運転の 回2220A を出していない（回2299 に変えたあと）", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("回2220A")) throw new InvalidOperationException($"自動運転の 回2220A を出しています: {await d.AiStatusAsync("回2220A")}");
                d.Log("自動運転の 回2220A は出ていない");
            }),
            new(19, "まだ 回2220A を出していない（館浜 22:30 発から10分の間）", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("回2220A")) throw new InvalidOperationException($"自動運転の 回2220A を出しています: {await d.AiStatusAsync("回2220A")}");
                d.Log("自動運転の 回2220A は出ていない");
                d.LeavePlayer();
            })
        ]),

        // 11/29 ユーザーの話: 大道寺 Y線で、折返しの列番に打ち替えずに（大道寺止めの列番のまま）館浜方面のシナリオを始めると、
        // 自動進路構成が Y線から大道寺止めの番線（2番線）へ戻す入換を取っていた。時刻表の形: 1182C は館浜から来て大道寺2番線止め、
        // Y線へ引き上げて 1283C。Y線は 1183C（10:59 入換）が出たあと、1182C（11:43 着）まで空いている
        new("終着の引上線で列番が前のまま", "11:10", 12, "1182C のまま大道寺 Y線に出る。Y線から番線への入換を出さず、クライアントに列車番号確認（折返しは 1283C）を出す",
        [
            new(0.5, "1182C のまま大道寺 Y線に出る", async d =>
            {
                await d.JoinPlayerAsync("1182C", ["TH65_YT"]);
                d.Log("1182C（ユーザーの代わり）が大道寺 Y線で運転画面に入った");
            }),
            new(3, "入換の進路を出さず、列車番号確認を出している", async d =>
            {
                if (await d.AppearReasonAsync("1182C") is { } reason) throw new InvalidOperationException($"1182C が出現待ちのままです: {reason}");
                var daidoji = d.PlayerRoutes().Where(r => r.Interlocking.Contains("大道寺") || r.RouteName.StartsWith("32L") || r.RouteName.StartsWith("29L")).Select(r => r.RouteName).ToList();
                if (daidoji.Count > 0) throw new InvalidOperationException($"1182C に大道寺の進路を出しています: {string.Join("・", daidoji)}");
                if (d.PlayerNumberCheck() is not { } check || !check.Contains("1283C"))
                    throw new InvalidOperationException($"列車番号確認が出ていません（{d.PlayerNumberCheck() ?? "なし"}）");
                d.Log($"進路なし。列車番号確認: {check.Replace("\n", " / ")}");
            }),
            new(6, "1283C に打ち直すと、Y線から4番線への入換を扱う（列車番号確認は消える）", d =>
            {
                d.RenamePlayer("1283C", ["TH65_YT"]);
                d.Log("1283C に列番を変えた（大道寺 Y線のまま）");
                return Task.CompletedTask;
            }),
            new(9, "1283C の列車番号確認は出ていない", async d =>
            {
                if (d.PlayerNumberCheck() is { } check) throw new InvalidOperationException($"1283C に列車番号確認が出ています: {check}");
                d.Log($"1283C の大道寺の状態: {await d.StatusAtAsync("1283C", "TH65") ?? "なし"}");
                d.LeavePlayer();
            })
        ]),

        // 回832 は大道寺3番線に着いて、そのまま 連875C（増結車）になる。E線へ引き上げて 3番線へ戻していた（2026-11-30）
        new("着いた番線のまま増結車になる", "08:24", 9, "大道寺3番線に着いた 回832 が、引き上げずに 3番線で 連875C になり、875C の連結を待つ",
        [
            new(2.5, "回832 は E線へ引き上げていない", async d =>
            {
                var status = await d.AiStatusAsync("回832");
                if (status != null && status.Contains("入換")) throw new InvalidOperationException($"回832 が入換（引上げ）をしています: {status}");
                d.Log($"回832: {status ?? "いない"}・連875C: {await d.AiStatusAsync("連875C") ?? "いない"}");
            }),
            new(5.5, "3番線で 連875C になり、連結を待っている", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("回832")) throw new InvalidOperationException($"回832 のままです: {await d.AiStatusAsync("回832")}");
                var status = await d.AiStatusAsync("連875C");
                if (status == null || !status.Contains("連結待ち") && !status.Contains("3番線"))
                    throw new InvalidOperationException($"連875C が 3番線で連結を待っていません: {status ?? "いない"}");
                d.Log($"連875C: {status}");
            })
        ]),

        // 11/29 本番: 司令員が出勤中に単線区間の走行順を入れると、サーバーが両端の駅の出発順序を黙って作り、それを司令員の指示と思った
        // 処理（出発順序で後ろの列車を待避の番線へ移す）が、番線を勝手に変えていた（PR #205 で、出勤中はその処理を使わない）。
        // 所定の形: 大道寺を下りで 1250（江ノ原検 12:01 発・大道寺 12:04 発・1番線）→ 1206A（館浜 12:00 発・大道寺 12:12 発・1番線）の順に出る。
        // 1250 は 11:59:08 に江ノ原信号場で出てきて、12:01:08 に大道寺の場内を取る。司令員が、その間に 1206A を先にする
        // （走行順からそろえる出発順序には、そのとき走っている列車しか入らないので、1250 が出てきてから入れる）。
        // 出勤中は、司令員が入れていない番線・順序・抑止・接続の切りの変化を、決まり「司令員の出勤中」が見張る
        new("司令員の出勤中に走行順を入れる", "11:56", 30, "司令員が出勤してから、大道寺〜藤江の走行順で 1206A を 1250 より先にする。大道寺の番線は変わらない（司令員が入れていない指示の変化がない）",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(3.6, "大道寺〜藤江の走行順で、1206A を 1250 より先にする", SwapDaidojiAsync),
            new(7, "1250・1206A の大道寺の番線", LogDaidojiAsync),
            new(29, "司令員はまだ出勤している", async d =>
            {
                if (!await d.DispatcherOnDutyAsync()) throw new InvalidOperationException("司令員が退勤しています（場面の途中で自動退勤した）");
                d.Log("司令員は出勤したまま");
            })
        ]),

        // 退勤したら、残った指示はそのまま残す（ユーザーが決めた。2026-11-30）。退勤しただけで番線・順序などが変わったら、決まり「退勤のあと」で破り。
        // 例外は、詰まり（互いに待つ形）を司令員不在の自動でほどいたときだけ（Rules.ExcuseUnstuck）
        new("走行順を入れたまま退勤する", "11:56", 30, "司令員が出勤して大道寺〜藤江の走行順で 1206A を 1250 より先にし、1250 が大道寺の場内を取る前に退勤する。退勤しただけで大道寺の番線などが変わらない",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(3.6, "大道寺〜藤江の走行順で、1206A を 1250 より先にする", SwapDaidojiAsync),
            new(4.2, "司令員が退勤する（走行順は入れたまま）", async d => { await d.DispatcherOffAsync(); d.Log("司令員が退勤した"); await LogDaidojiAsync(d); }),
            new(7, "1250・1206A の大道寺の番線", LogDaidojiAsync)
        ]),

        // 詰まり（互いに待つ輪）: 手で決めた出発順序で、入換で入る前の始発列車を、その入換先の番線にいる列車より先にする。
        // 大道寺4番線: 1103A（12:36:40 着・12:37:40 発）が出てから、Y線の 1299C（12:43 発）が入換で4番線へ入る。
        // 出発順序を 1299C → 1103A にすると、1103A は出発順序で 1299C を、1299C は4番線を先に使う 1103A を待つ。
        // 司令員がいなくても、サーバーは手の並びを直さない（順序を決めるのはダイヤと司令員だけ）。「詰まり」と出したまま、
        // 1103A が10分遅れた所で消え（遅れた列車を消す決まり）、1299C が出る
        new("手で決めた順序の輪は不在でも直さない", "12:15", 42, "大道寺の出発順序を、入換前の 1299C → 4番線の 1103A にする。司令員がいなくても、サーバーは順序を直さない。1103A が10分遅れて消え、1299C が出る",
        [
            new(18, "大道寺の出発順序を 1299C → 1103A にする", JamDaidojiOrderAsync),
            new(29, "大道寺の出発順序は 1299C → 1103A のまま", async d =>
            {
                var o = await d.FixedOrderAsync("TH65");
                if (o == null || !o.Contains("1299C 1103A")) throw new InvalidOperationException($"大道寺の出発順序が変わりました: {o ?? "（なし）"}");
                d.Log($"大道寺の出発順序: {o}");
            }),
            new(41, "1299C が大道寺を出た", async d => await PassedAsync(d, "1299C", "TH65"))
        ], Expected: [("詰まりの輪", "1103A"), ("詰まりの輪", "1299C"), ("詰まりで消した", "1103A"), ("詰まり", "1103A"), ("詰まり", "1299C")]),

        // 同じ輪を、司令員の出勤中に作る。サーバーは順序を直さず（決まり「司令員の出勤中」）、進路を取る順番の表に「詰まり」と出す。
        // 司令員が順序を自動に戻すと、1103A・1299C とも出る
        new("手で決めた順序の輪を司令員に知らせる", "12:15", 35, "司令員の出勤中に、大道寺の出発順序を 1299C → 1103A にする。順序は直さず「詰まり」と出し、司令員が自動に戻すと出る",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(18, "大道寺の出発順序を 1299C → 1103A にする", JamDaidojiOrderAsync),
            new(29, "1103A に「詰まり」が出ている（輪になっていれば）", async d =>
            {
                var jams = await d.QueueJamsAsync();
                var mine = jams.Where(j => j.Train is "1103A" or "1299C").ToList();
                d.Log(mine.Count > 0 ? $"詰まり: {string.Join("、", mine.Select(j => $"{j.Train}（{j.Jam}）"))}"
                    : $"1103A・1299C に詰まりは出ていない（輪にならなかった。表の詰まり: {string.Join("、", jams.Select(j => j.Train))}）");
                if (await d.FixedOrderAsync("TH65") is { } o && o.Contains("1103A 1299C"))
                    throw new InvalidOperationException($"司令員の出勤中に、大道寺の出発順序が直されました: {o}");
            }),
            new(30, "司令員が大道寺の出発順序を自動に戻す", async d =>
            {
                await d.PostAsync("route/order", new { station = "TH65", trains = (string[]?)null });
                d.Log("大道寺の出発順序を自動に戻した");
            }),
            new(34, "1103A が大道寺を出た", async d => await PassedAsync(d, "1103A", "TH65"))
        ]),

        // 11/30 本番の大渋滞（19:26）: 司令員が、単線区間ごとに食い違う走行順（大道寺〜藤江では 1873 → 1886C、日野森〜高見沢では 1886C → 1873 など）を
        // 入れ、列車が互いに待って止まった。入れる時に、入れたあとの全体の並びで互いに待つ輪にならないかを確かめ、なるなら 400 で断る（RouteEngine.OrderCheck）。
        // 所定の形: 1873（下り）と 1970（上り）は水越で行き違う（1873 は 高見沢 19:11 発 → 水越 19:13:45 着、1970 は 藤江 19:11:50 発 → 水越 19:13:45 着）。
        // ① 水越〜高見沢 を 1970 → 1873 にする（行き違いを高見沢に移すだけ。輪にならないので入る）
        // ② 藤江〜水越 を 1873 → 1970 にする（1970 は藤江で 1873 が藤江に着くのを、1873 は高見沢で 1970 が高見沢に着くのを待つ輪になるので、断られる）
        // 断られた並びは入っておらず、列車は詰まらずに流れる。司令員は出勤したまま（サーバーは手の並びを直さない。決まり「司令員の出勤中」）
        new("食い違う走行順は入れる時に断る", "18:55", 40, "水越〜高見沢を 1970 → 1873 にしたあと、藤江〜水越を 1873 → 1970 にすると、互いに待つ輪になるので断られ、訳に列番が出る。断られた並びは入らず、列車は詰まらずに流れる",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(10, "水越〜高見沢を 1970 → 1873 にする（輪にならないので入る）", async d =>
            {
                var order = await SwapInSectionAsync(d, "TH63", "TH62", first: "1970", second: "1873");
                var (ok, status, msg) = await d.TryPostAsync("route/section-order", new { a = "TH63", b = "TH62", trains = order });
                if (!ok) throw new InvalidOperationException($"水越〜高見沢の走行順（輪にならない並び）が断られました（{status}）: {msg}");
                d.Log($"水越〜高見沢の走行順: {string.Join(" → ", await d.SectionOrderAsync("TH63", "TH62"))}");
            }),
            new(10.3, "藤江〜水越を 1873 → 1970 にする（輪になるので断られる）", async d =>
            {
                var order = await SwapInSectionAsync(d, "TH64", "TH63", first: "1873", second: "1970");
                var (ok, status, msg) = await d.TryPostAsync("route/section-order", new { a = "TH64", b = "TH63", trains = order });
                if (ok) throw new InvalidOperationException($"藤江〜水越の走行順 {string.Join(" → ", order)} が断られずに入りました（1873 と 1970 が互いに待つ輪になる並び）");
                if (status != 400 || !msg.Contains("1873") || !msg.Contains("1970"))
                    throw new InvalidOperationException($"断られ方が違います（{status}。訳に 1873・1970 が出ていない）: {msg}");
                d.Log($"断られた（{status}）: {msg}");
            }),
            new(11, "断られた並びは入っていない（藤江〜水越は 1970 が先のまま）", async d =>
            {
                var order = await d.SectionOrderAsync("TH64", "TH63");
                int i = order.IndexOf("1970"), j = order.IndexOf("1873");
                if (i < 0 || j < 0 || i > j) throw new InvalidOperationException($"藤江〜水越の走行順が、断られた並びになっています: {string.Join(" → ", order)}");
                d.Log($"藤江〜水越の走行順: {string.Join(" → ", order)}");
            }),
            // 入った ① をそのまま残したときの流れは、場面「走行順を入れたあと、あとから出た列車に順を抜かれない」で見る。
            // この場面は「断られた並びで詰まらない」を見るので、司令員が ① も自動に戻す
            new(11.3, "司令員が水越〜高見沢も自動に戻す", async d =>
            {
                await d.PostAsync("route/section-order", new { a = "TH63", b = "TH62", trains = (string[]?)null });
                d.Log($"水越〜高見沢の走行順（自動）: {string.Join(" → ", await d.SectionOrderAsync("TH63", "TH62"))}");
            }),
            .. Enumerable.Range(0, 9).Select(i => new Step(12 + i * 2, "1873・1970 に「詰まり」が出ていない", NoteJamAsync)),
            new(34, "1873 が藤江を、1970 が高見沢を出た（詰まらずに流れた）", async d =>
            {
                if (d.Recall("jam").FirstOrDefault() is { Train: not null } j) throw new InvalidOperationException($"「詰まり」が出ました: {j.Station}");
                await PassedAsync(d, "1873", "TH64");
                await PassedAsync(d, "1970", "TH62");
                if (!await d.DispatcherOnDutyAsync()) throw new InvalidOperationException("司令員が退勤しています（場面の途中で自動退勤した）");
            })
        ]),

        // 2026-11-30 の試験で見つけた不具合（直した。RouteEngine.PlaceManual）: 司令員の出勤中に、水越〜高見沢の走行順を 1970 → 1873 → 1918A にする
        // （行き違いを水越から高見沢へ移す。手の並びに入るのは、そのとき走っている3本だけ）。1873 が区間を出て並びから片づけられたあと、
        // 入れ物は 1970 → 1918A。1970 は区間を通り終えて（高見沢にいて）自動の順にいないのに、並べ直しがその 1970 を末尾に足してその位置まで使ったので、
        // 1918A が並びの末尾（出現前の列車よりも後ろ）に回り、水越でまだ出ていない列車まで待ち続けた。赤山町〜西赤山ではダイヤどおり 1918A が 1797D より先で、
        // 区間ごとに前後が食い違って 1918A と 1797D が互いに待ち、高見沢の 1970・日野森の 1987C も 1918A を待って12分より長く止まった。
        // 直したあと: 通り終えた列車は手の並びで数えず、1918A は自動の順（ダイヤの時刻）の位置のまま。1918A・1970・1987C は止まらずに流れる
        new("走行順を入れたあと、あとから出た列車に順を抜かれない", "18:55", 40, "司令員の出勤中に、水越〜高見沢の走行順を 1970 → 1873 → 1918A にする。1970・1873 が通り終えても、1918A は出現前の列車の後ろに回らず、1918A・1970・1987C が止まらずに流れる",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(10, "水越〜高見沢を 1970 → 1873 にする", async d =>
            {
                var order = await SwapInSectionAsync(d, "TH63", "TH62", first: "1970", second: "1873");
                await d.PostAsync("route/section-order", new { a = "TH63", b = "TH62", trains = order });
                d.Log($"水越〜高見沢の走行順: {string.Join(" → ", await d.SectionOrderAsync("TH63", "TH62"))}");
            }),
            // 1918A が水越を出るまで、水越〜高見沢の走行順で、1918A が出現前の列車より後ろに回っていないか（前は 19:16 ごろから末尾に回った）
            .. Enumerable.Range(0, 10).Select(i => new Step(16 + i * 2, "1918A が水越〜高見沢の走行順で出現前の列車の後ろに回っていない", NotBehindPendingAsync)),
            new(30, "水越〜高見沢の並びと 1918A の待ち", async d =>
                d.Log($"水越〜高見沢: {string.Join(" → ", await d.SectionOrderAsync("TH63", "TH62"))}・1918A: {await d.AiStatusAsync("1918A") ?? "いない"}")),
            new(38, "1918A が高見沢を、1970 が日野森を、1987C が高見沢を出た（止まらずに流れた）", async d =>
            {
                await PassedAsync(d, "1918A", "TH62");
                await PassedAsync(d, "1970", "TH61");
                await PassedAsync(d, "1987C", "TH62");
            })
        ]),

        // 接続の待つ上限（RouteEngine.Connections。相手の遅れ見込みが10分を超えたら、司令員不在なら自動で切る）。
        // 大道寺: 1991C（準急 館浜行。4番線 19:23 発）は、1873（3番線 19:21:30 着）を待つ（ダイヤの「(接)普道③21着」）。
        // 1873 を、1970 と水越で行き違ったあとの藤江（19:18:15 着・2番線）で出発抑止したままにすると、大道寺に着く見込みが 19:28 すぎに10分より遅れる。
        // （日野森で抑止すると、先の単線区間で 1873 の後ろの走行順の 1970 が水越で待ち続けて、ほかの列車まで止まる。抑止は区間に入る駅でしか見ないため）
        new("接続の相手が遅れたら不在で切る", "18:55", 40, "1873 を藤江で出発抑止したままにする。大道寺で 1873 を待つ 1991C の接続は、1873 の遅れ見込みが10分を超えたら、司令員がいないので自動で切れて 1991C が出る",
        [
            new(3, "1873 を藤江で出発抑止する", d => HoldAsync(d, "1873", "TH64", true, "depart")),
            new(36, "接続が自動で切れて、1991C が大道寺を出た", async d =>
            {
                var cut = d.RecordLines("incidents").FirstOrDefault(l => l.Contains("自動（詰まりの接続の切り）: 接続: 大道寺 1991C の 1873 待ちを自動で切りました"));
                if (cut == null) throw new InvalidOperationException($"接続を自動で切った記録がありません（1991C: {await d.StatusAtAsync("1991C", "TH65") ?? "大道寺にいない"}）");
                if (!cut.Contains("司令員不在") || !cut.Contains("待つ上限")) throw new InvalidOperationException($"切った訳が違います: {cut}");
                d.Log($"記録: {cut}");
                await PassedAsync(d, "1991C", "TH65");
            }),
            new(36.5, "1873 の抑止を外す", d => HoldAsync(d, "1873", "TH64", false, "depart"))
        ], Expected: [("詰まり", "1873")]),

        // 同じ形を司令員の出勤中に。サーバーは切らず、接続待ちの一覧に overLimit（待つ上限を超えた）と相手の遅れ見込みを出し、
        // 出来事の記録に「接続の待つ上限」を書く。司令員が切ると 1991C が出る
        new("接続の相手が遅れたら司令員に知らせる", "18:55", 40, "司令員の出勤中に 1873 を藤江で出発抑止したままにする。1991C の接続は切られず、一覧に「待つ上限を超えた」と出る。司令員が切ると出る",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(3, "1873 を藤江で出発抑止する", d => HoldAsync(d, "1873", "TH64", true, "depart")),
            new(35, "接続は切られず、待つ上限を超えたと知らせている", async d =>
            {
                if (await d.ConnectionRowAsync("1991C") is not { } row) throw new InvalidOperationException($"接続待ちの一覧に 1991C がいません（1991C: {await d.StatusAtAsync("1991C", "TH65") ?? "大道寺にいない"}）");
                if (row.GetProperty("cut").GetBoolean()) throw new InvalidOperationException("司令員の出勤中に、接続が切られました");
                if (!row.GetProperty("overLimit").GetBoolean()) throw new InvalidOperationException($"一覧の overLimit が立っていません: {row}");
                var late = row.GetProperty("feederLateSeconds");
                if (late.ValueKind != JsonValueKind.Number || late.GetInt32() <= 600) throw new InvalidOperationException($"相手の遅れ見込みが10分を超えていません: {late}");
                if (!d.RecordLines("incidents").Any(l => l.Contains("接続の待つ上限: 大道寺 1991C の 1873 待ち")))
                    throw new InvalidOperationException("出来事の記録に「接続の待つ上限」がありません");
                d.Log($"1991C: overLimit・1873 の遅れ見込み {late.GetInt32() / 60}分。大道寺: {await d.StatusAtAsync("1991C", "TH65")}");
                d.Remember("conn", "1991C", row.GetProperty("key").GetString() ?? "");
            }),
            new(35.5, "司令員が接続を切る", async d =>
            {
                var key = d.Recall("conn").FirstOrDefault().Station ?? throw new InvalidOperationException("接続の組が分かりません");
                await d.PostAsync("route/connection", new { key, cut = true });
                d.Log("司令員が 1991C の 1873 待ちを切った");
            }),
            new(38, "1991C が大道寺を出た", async d => await PassedAsync(d, "1991C", "TH65")),
            new(38.5, "1873 の抑止を外す", d => HoldAsync(d, "1873", "TH64", false, "depart"))
        ], Expected: [("詰まり", "1873")]),

        // 遅れた自動運転列車を消す（AiTrains.RemoveIfLate。ダイヤからの遅れが10分を超えたら、司令員不在なら消す。抑止で止めている分は遅れに数えない）。
        // 1382C（館浜 13:24 発・浜園 13:32:10 着 1番線）を浜園の場内で抑止し、すぐ後ろの 1320A（浜園 13:36:05 通過 1番線）を駅間で止める。
        // 1320A は遅れが10分を超えたら消える（止まったまま消えるので、決まり「詰まりで消した」「詰まり」に出るのは見込みどおり）。
        // 抑止している 1382C は消えず、外したあとも消えない（1382C は場内抑止で信号の手前に止まったままなので、決まり「詰まり」に出るのも見込みどおり）
        new("遅れた自動運転列車を不在で消す", "13:20", 35, "1382C を浜園の場内で16分抑止する。後ろで止まった 1320A は遅れが10分を超えて消え、抑止している 1382C は消えない",
        [
            new(6, "1382C を浜園の場内で抑止する", d => HoldAsync(d, "1382C", "TH70", true, "arrive")),
            new(27, "1320A が遅れで消えた。1382C は消えていない", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("1320A")) throw new InvalidOperationException($"1320A が消えていません: {await d.AiStatusAsync("1320A")}（遅れ {await LateAsync(d, "1320A")}）");
                var line = d.RecordLines("incidents").FirstOrDefault(l => l.Contains("にぎやかし: 1320A は") && l.Contains("遅れたので消しました（司令員不在"));
                if (line == null) throw new InvalidOperationException("1320A を遅れで消した記録がありません");
                d.Log($"記録: {line}");
                if (!(await d.AiTrainsAsync()).Contains("1382C")) throw new InvalidOperationException("抑止している 1382C が消えました（抑止の分を遅れに数えた）");
                d.Log($"1382C: {await d.AiStatusAsync("1382C")}（遅れ {await LateAsync(d, "1382C")}）");
            }),
            new(27.5, "1382C の抑止を外す", d => HoldAsync(d, "1382C", "TH70", false, "arrive")),
            new(32, "抑止を外したあとも、1382C は消えていない", async d =>
            {
                if (!(await d.AiTrainsAsync()).Contains("1382C")) throw new InvalidOperationException("抑止を外したあと、1382C が消えました（抑止の分を遅れに数えた）");
                d.Log($"1382C: {await d.AiStatusAsync("1382C")}（遅れ {await LateAsync(d, "1382C")}）");
            })
        ], Expected: [("詰まりで消した", "1320A"), ("詰まり", "1320A"), ("詰まり", "1382C")]),

        // 同じ形を司令員の出勤中に。1320A は消えず「運休の候補」として一覧に出し、記録に1回だけ書く。司令員が退勤したら消える
        new("遅れた自動運転列車を司令員に運休の候補と知らせる", "13:20", 35, "司令員の出勤中に 1382C を浜園の場内で抑止する。後ろの 1320A は消えず「運休の候補」と出る。司令員が退勤すると消える",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(6, "1382C を浜園の場内で抑止する", d => HoldAsync(d, "1382C", "TH70", true, "arrive")),
            new(27, "1320A は消えず、運休の候補に出ている", async d =>
            {
                if (await d.AiTrainAsync("1320A") is not { } t) throw new InvalidOperationException("司令員の出勤中に、1320A が消えました");
                if (!t.GetProperty("cancelCandidate").GetBoolean() || t.GetProperty("lateMinutes") is not { ValueKind: JsonValueKind.Number } lm || lm.GetInt32() < 10)
                    throw new InvalidOperationException($"1320A が運休の候補に出ていません: {t}");
                var notes = d.RecordLines("incidents").Where(l => l.Contains("にぎやかし: 1320A は") && l.Contains("運休の候補")).ToList();
                if (notes.Count != 1) throw new InvalidOperationException($"記録の「運休の候補」が {notes.Count}回です（1回のはず）");
                d.Log($"1320A: 運休の候補（{lm.GetInt32()}分遅れ）。記録: {notes[0]}");
            }),
            new(27.5, "司令員が退勤する", async d => { await d.DispatcherOffAsync(); d.Log("司令員が退勤した"); }),
            new(29, "退勤したら 1320A が消えた", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("1320A")) throw new InvalidOperationException($"退勤したあとも 1320A が消えていません: {await d.AiStatusAsync("1320A")}");
                d.Log("1320A は消えた");
            }),
            new(29.5, "1382C の抑止を外す", d => HoldAsync(d, "1382C", "TH70", false, "arrive"))
        ], Expected: [("詰まりで消した", "1320A"), ("詰まり", "1320A"), ("詰まり", "1382C")]),

        // 止まったままのユーザーの列車は、出発順序・単線の走行順で待たない（RouteEngine.Stalled。発車時刻から10分動かなければ）。
        // ユーザーの代わりが 回1314A（館浜2番線 13:36 発）で館浜に出て、動かない。ダイヤで後の 1384C（館浜3番線 13:44 発）は出発順序で 回1314A を待つが、
        // 回1314A が発車時刻から10分（13:46）動かなければ、待つのをやめて出る。発車時刻前は数えない（入った 13:30 からではない）
        // 待たなくなるのは順序の待ちだけ。館浜では、回1314A の出発の進路（まだ出していないもの）と 1384C の出発の進路が重なるので、
        // 1384C はそのあと「進路が重なる（回1314A）」で待つ（物の上の待ちは変えない決まり）。ここでは、出発順序の待ちが消えたことまでを見る
        new("止まったユーザーの列車を順序で待たない", "13:30", 22, "ユーザーの代わりが 回1314A で館浜2番線に出て動かない。発車時刻から10分たつと、1384C は出発順序では 回1314A を待たなくなる",
        [
            new(0.5, "回1314A で館浜2番線に出る（動かない）", async d =>
            {
                await d.JoinPlayerAsync("回1314A", ["TH76_5LBT"]);
                d.Log("回1314A（ユーザーの代わり）が館浜2番線で運転画面に入った");
            }),
            new(3, "回1314A が在線に出ている", async d =>
            {
                if (await d.AppearReasonAsync("回1314A") is { } reason) throw new InvalidOperationException($"回1314A が出現待ちのままです: {reason}");
                d.Log("回1314A は在線に出た");
            }),
            new(15, "まだ止まったままとみなしていない（発車時刻 13:36 から9分）。1384C は 回1314A を待っている", async d =>
            {
                if (StalledLine(d, "回1314A") is { } early) throw new InvalidOperationException($"発車時刻から10分たつ前に、止まったままとみなしました: {early}");
                var why = $"{await d.StatusAtAsync("1384C", "TH76")} {await d.AiStatusAsync("1384C")}";
                if (!why.Contains("回1314A")) throw new InvalidOperationException($"1384C が館浜で 回1314A を待っていません（この場面で確かめたいことが起きていない）: {why}");
                d.Log($"1384C: {why}");
            }),
            new(19, "回1314A を止まったままとみなした", d =>
            {
                if (StalledLine(d, "回1314A") is not { } line) throw new InvalidOperationException("進路の記録に「止まったユーザーの列車: 回1314A …待ちません」がありません");
                d.Log($"記録: {line}");
                return Task.CompletedTask;
            }),
            new(20, "1384C は出発順序では 回1314A を待っていない", async d =>
            {
                var why = $"{await d.StatusAtAsync("1384C", "TH76") ?? "館浜を出た"}／{await d.AiStatusAsync("1384C") ?? "いない"}";
                if (why.Contains("出発順序待ち（回1314A")) throw new InvalidOperationException($"1384C がまだ出発順序で 回1314A を待っています: {why}");
                d.Log($"1384C: {why}");
                d.LeavePlayer();
            })
        ]),

        // 手動進路の取消で入る抑止（RouteEngine.ManualHold）。司令員不在で、ほかの列車がこの列車を待ち続けたら（30秒）、外す。
        // 館浜3番線の 1382C（13:24 発）の出発進路を、開いたところで手動進路の取消で取り消す（出発抑止が入る）。
        // 同じ3番線に 1385C（13:39:25 着）が着けずに待つので、待ち始めて30秒（8倍速でロープレ時刻の4分）で抑止が外れ、1382C が出る
        new("手動進路の取消の抑止を不在で外す", "13:20", 30, "館浜3番線の 1382C の出発進路を手動進路の取消で取り消す（出発抑止が入る）。同じ番線に着く 1385C が待つので、司令員がいないので抑止が外れ、1382C が出る",
        [
            new(3.6, "1382C の館浜の出発進路を、手動進路の取消で取り消す", CancelDepartureAsync),
            new(27, "抑止が自動で外れて、1382C が館浜を出た", async d =>
            {
                var line = d.RecordLines("incidents").FirstOrDefault(l => l.Contains("自動（手動進路の取消）: 抑止: 1382C 館浜"));
                if (line == null) throw new InvalidOperationException($"抑止を外した記録がありません（1382C: {await d.StatusAtAsync("1382C", "TH76") ?? "館浜にいない"}・1385C: {await d.AiStatusAsync("1385C") ?? "いない"}）");
                if (!line.Contains("司令員不在")) throw new InvalidOperationException($"外した訳が違います: {line}");
                d.Log($"記録: {line}");
                if (await d.StatusAtAsync("1382C", "TH76") is { } st) throw new InvalidOperationException($"1382C がまだ館浜を出ていません: {st}");
            })
        ], Expected: [("詰まり", "1382C")]), // 取り消してから 1385C が待ち始めるまで（13:24〜13:38ごろ）、1382C は抑止で止まったまま

        // ダイヤ運転中のダイヤのない列車（時刻表にない列番）は、単線区間へ出ると対向のダイヤの列車をふさぐなら、手前の駅で待つ（RouteEngine.DiaYieldHold）。
        // ユーザーの代わりが、時刻表にない下りの 9991 で藤江2番線に出て、10:02:30 に出発要求をする（大道寺へ向かう）。
        // 大道寺からは、対向の上りのダイヤの列車 1050 が始発で 10:04:00 に出る（大道寺1番線。藤江1番線 10:06:30 着）。始発の列車は発車の少し前まで
        // 出発の進路を取らないので、その間は区間にも大道寺の出発にも対向列車がいない。9991 が大道寺に着く見込み（藤江を出てから2分ほど）は
        // 1050 が大道寺を出る 10:04:00 より遅いので、9991 は藤江で「ダイヤの列車（1050）に道をゆずる」で待つ
        // （1050 が出発の進路を取ったあとは、「対向列車（1050）が大道寺を出発」「単線区間に対向列車（1050）」の待ち）。
        // 1050 が藤江に着いたら、次の対向の 1008A（大道寺 10:12 発）までは時間があるので、出発の進路が出る。
        // ふつうに走るダイヤの列車は、次の駅に着く前にそこの出発の進路を取るので、「道をゆずる」の文はほかの待ちに先を越されやすい
        // （12:05〜12:35 の藤江で試すと、どれも「水越1番線に対向列車」「対向列車が水越を出発」などで待った。動きは同じ）。始発の列車で確かめる
        // 同じ向きのダイヤの列車 1065（藤江2番線 10:06:55〜10:07:20 停車）は、出発順序で 9991 を待たない。ただし 9991 が藤江2番線にいる間は、
        // 場内が「在線（9991）」で待つ（物の上の待ち）。9991 なしより、藤江を出るのが20秒ほど遅れる（ゆずる時間が長いと、もっと遅れうる）
        // ユーザーの代わりは走らないので、出発の進路が出たら運転画面を出て、残る継続乗務の在線を消す
        // （ダイヤ運転中は運転画面を出ても在線が出発の進路ごと残り、ダイヤのない列番は自動運転に引き継がれない。止まり続けると、あとのダイヤの列車がふさがる）
        new("ダイヤのない列車が単線で道をゆずる", "09:55", 18, "時刻表にない 9991 で藤江2番線に出て出発要求をする。大道寺から始発で来る対向の 1050 に道をゆずって藤江で待ち、ダイヤの列車は 9991 を待たない。すき間ができたら出発の進路が出る",
        [
            new(2, "時刻表にない 9991 で藤江2番線に出る（動かない）", async d =>
            {
                await d.JoinPlayerAsync("9991", ["TH64_15LT"]);
                d.Log("9991（ユーザーの代わり・ダイヤのない列車）が藤江2番線で運転画面に入った");
            }),
            new(4, "9991 が在線に出ている", d => NoDiaAppearedAsync(d, "9991", "TH64")),
            new(7.5, "9991 が藤江で出発要求をする", d => NoDiaRequestAsync(d)),
            .. Every(7.6, 15, 0.1, "9991 の藤江の待ちと、ダイヤの列車を見る",
                d => WatchNoDiaAsync(d, "9991", "TH64", "藤江", ["12L", "13L"], ["1050", "1065"])),
            new(16, "9991 は対向のダイヤの列車に道をゆずってから出発の進路が出た。ダイヤの列車は 9991 を待っていない", async d =>
            {
                var waits = d.Recall("wait").Select(x => x.Station).ToList();
                if (!waits.Any(w => w.Contains("ダイヤの列車（1050）に道をゆずる")))
                    throw new InvalidOperationException($"9991 が藤江で対向のダイヤの列車に道をゆずっていません（見た待ち: {string.Join("／", waits)}）");
                await NoDiaDoneAsync(d, "9991", "TH64", [("1050", "TH64_22T", "10:07:05"), ("1065", "TH64_21T", "10:07:20")]);
            })
        ]),

        // 12-20 本番: ユーザーの列車 5273（大道寺4番線 22:37:55 着 → 後運用 5272B 22:43 発・上り）が、列番を 5272B に変える前に、
        // 対向の 2095C（藤江 22:46:05 発 → 大道寺4番線 22:48:50 着）の藤江の出発を開けて、単線区間の両端で互いに動けなくなった。
        // ダイヤでは 5272B が先（藤江で行き違う）。直したあとは、まだ乗っていない 5272B もダイヤの時刻で藤江〜大道寺の走行順に入り、
        // 大道寺4番線で折り返す 5273 は対向列車と同じに数えるので、2095C は 5272B が出るまで藤江の出発を開けない。
        // 本番と同じく、列番を変えるのは 2095C の藤江の発車時刻（22:46:05）より後にする（それまで 2095C の藤江の出発が開かず、
        // 「折り返す列車（5273 → 5272B）」か「走行順待ち（… 5272B（乗務前）が先）」で待つことを見る）。
        // ユーザーの代わりは走らないので、5272B に出発の進路が出たら運転画面を出て、残る継続乗務の在線を消す（2095C はそのあと大道寺へ。
        // 消したあと、自動運転の 5272B が大道寺に出ても、藤江で 2095C と行き違うので詰まらない）。
        // ユーザーは 5273 が着く前に始めるので、自動運転の 5273 が着くまで出現待ちになる（2026-12-23 ユーザー）。その間も、着いて引き継いだあとも、
        // 5272B は「乗務前」で走行順に入る
        new("ユーザーの列車の折り返しを単線区間で待つ", "22:30", 27, "ユーザーの代わりが 5273 で大道寺4番線にいる（後運用 5272B 22:43 発）。対向の 2095C は、5272B が出るまで藤江の出発を開けない。5272B に列番を変えると出発の進路が出る",
        [
            new(2.5, "5273 で大道寺4番線に出る（動かない）", async d =>
            {
                await d.JoinPlayerAsync("5273", ["TH65_12LT"]);
                d.Log("5273（ユーザーの代わり）が大道寺4番線で運転画面に入った");
            }),
            new(4, "5273 は、自動運転の 5273 が着くまで出現待ち", async d =>
            {
                var reason = await d.AppearReasonAsync("5273");
                if (reason?.StartsWith("自動運転の ", StringComparison.Ordinal) != true) throw new InvalidOperationException($"5273 が大道寺で待っていません（出現待ちの理由: {reason ?? "なし"}）");
                if (!(await d.AiTrainsAsync()).Contains("5273")) throw new InvalidOperationException("着く前に、自動運転の 5273 を消しています");
            }),
            new(5, "出現待ちの間も、藤江〜大道寺の走行順に、まだ乗っていない 5272B が 2095C より先に入っている", d => BeforeInFujieAsync(d, "5272B", "2095C")),
            new(9.5, "着いた自動運転の 5273 を引き継ぎ、在線に出ている", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("5273")) throw new InvalidOperationException($"自動運転の 5273 が残っています: {await d.AiStatusAsync("5273")}");
                await NoDiaAppearedAsync(d, "5273", "TH65");
            }),
            new(10, "藤江〜大道寺の走行順に、まだ乗っていない 5272B が 2095C より先に入っている", d => BeforeInFujieAsync(d, "5272B", "2095C")),
            .. Every(4.2, 16.4, 0.1, "2095C の藤江の出発が開かない（5272B が先。出現待ちの間も）", d => TurnbackWatchAsync(d, false)),
            new(16.45, "2095C は藤江で、折り返す 5273（5272B）を待っている", async d =>
            {
                var st = await d.StatusAtAsync("2095C", "TH64") ?? throw new InvalidOperationException("2095C の列車別設定に藤江がありません");
                if (!st.Contains("5272B") && !st.Contains("5273"))
                    throw new InvalidOperationException($"2095C の藤江の待ちが、5273（5272B）を待つものではありません: {st}（見た待ち: {string.Join("／", d.Recall("wait").Select(x => $"{x.Train}: {x.Station}"))}）");
                d.Log($"2095C の藤江: {st}");
            }),
            new(16.5, "5272B に列番を変える（大道寺4番線のまま）", d =>
            {
                d.RenamePlayer("5272B", ["TH65_12LT"]);
                d.Log("5272B に列番を変えた");
                return Task.CompletedTask;
            }),
            .. Every(17.1, 21, 0.1, "5272B の出発の進路を待つ（2095C の藤江の出発は開かない）", d => TurnbackWatchAsync(d, true)),
            new(21.5, "5272B に大道寺の出発の進路が出た", d =>
                d.Recall("departed").Count > 0 ? Task.CompletedTask
                    : throw new InvalidOperationException($"5272B に大道寺の出発の進路が出ません（見た待ち: {string.Join("／", d.Recall("wait").Select(x => $"{x.Train}: {x.Station}"))}）")),
            new(26.5, "2095C は藤江を出た（詰まっていない）", d => PassedAsync(d, "2095C", "TH64"))
        ]),

        // 上と同じ所で、全列車が自動運転。後運用の 5272B も、5273 が着いて列番が変わる前から、ダイヤの時刻で走行順に入る（2026-12-23 ユーザー）
        new("自動運転列車の後運用を走行順に入れる", "22:30", 24, "自動運転の 5273 が大道寺4番線に着く前から、折り返しの 5272B が藤江〜大道寺の走行順で 2095C より先にいる。2095C は 5272B と藤江で行き違う",
        [
            .. new double[] { 3, 6, 9, 12 }.Select(m => new Step(m, "藤江〜大道寺の走行順に、5272B が 2095C より先に入っている", d => BeforeInFujieAsync(d, "5272B", "2095C"))),
            new(23.5, "2095C は藤江を出た（詰まっていない）", d => PassedAsync(d, "2095C", "TH64"))
        ]),

        // 上と同じ所で、ユーザーが後運用の列番（5272B）で先に始める。自動運転の 5273 が着いて終わったら、消えたあとの間を置かずに引き継ぐ
        new("後運用の列番で先に始めて単線区間の順を守る", "22:30", 22, "自動運転の 5273 が大道寺4番線に着く前に、ユーザーが後運用の 5272B を同じ番線で始める。着くまで出現待ちにし、着いたら引き継ぐ。対向の 2095C は、5272B が出るまで藤江の出発を開けない",
        [
            new(2.5, "5272B で大道寺4番線に出る（動かない）", async d => await d.JoinPlayerAsync("5272B", ["TH65_12LT"])),
            new(4, "5272B は、自動運転の 5273 が着くまで出現待ち", async d =>
            {
                var reason = await d.AppearReasonAsync("5272B");
                if (reason?.StartsWith("自動運転の ", StringComparison.Ordinal) != true) throw new InvalidOperationException($"5272B が大道寺で待っていません（出現待ちの理由: {reason ?? "なし"}）");
                if (!(await d.AiTrainsAsync()).Contains("5273")) throw new InvalidOperationException("着く前に、自動運転の 5273 を消しています");
            }),
            new(5, "出現待ちの間も、藤江〜大道寺の走行順に 5272B が 2095C より先に入っている", d => BeforeInFujieAsync(d, "5272B", "2095C")),
            new(10, "着いた自動運転の 5273 を引き継ぎ、5272B が在線に出ている", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("5273")) throw new InvalidOperationException($"自動運転の 5273 が残っています: {await d.AiStatusAsync("5273")}");
                await NoDiaAppearedAsync(d, "5272B", "TH65");
            }),
            new(10.1, "藤江〜大道寺の走行順に、5272B が 2095C より先に入っている", d => BeforeInFujieAsync(d, "5272B", "2095C")),
            .. Every(10.2, 16, 0.1, "5272B の出発の進路を待つ（2095C の藤江の出発は開かない）", d => TurnbackWatchAsync(d, true)),
            new(16.5, "5272B に大道寺の出発の進路が出た", d =>
                d.Recall("departed").Count > 0 ? Task.CompletedTask
                    : throw new InvalidOperationException($"5272B に大道寺の出発の進路が出ません（見た待ち: {string.Join("／", d.Recall("wait").Select(x => $"{x.Train}: {x.Station}"))}）"))
        ]),

        // まだ乗っていないユーザーの列車も、始発駅の出発順序にダイヤの時刻で入る（12-20 大道寺の詰まりの直しで足した）。
        // 回1107A（駒野5番線 11:49 発。回1106A が 11:38:10 に着いて折り返す）の前の 回1106A を、ユーザーが駒野5番線で引き継ぎ、列番を変えないまま止まる。
        // 回1107A は同じ運行番号の続きなので自動運転では出さず、「乗務前」として出発順序に入る。下りの 1161（駒野3番線 11:53 発）の出発 2L は、
        // 回1107A の出発 3L と本線で重なるので、1161 は「出発順序待ち（回1107A（乗務前）が先）」で待つ。ユーザーが乗らないまま
        // 発車時刻から10分（AiTrains.UserPendingGiveUp）過ぎると、回1107A は外れて 1161 が出る（ずっと待たせない）
        new("まだ乗っていないユーザーの始発列車を出発順序で待つ", "11:30", 35, "駒野に着いた 回1106A をユーザーが引き継ぎ、折り返しの 回1107A に列番を変えないままにする。駒野で 1161 は 回1107A（乗務前）を出発順序で待ち、発車時刻から10分で外れて出る",
        [
            new(0.5, "回1106A を駒野5番線で始める（自動運転の 回1106A が着いたら引き継ぐ）", async d =>
            {
                await d.JoinPlayerAsync("回1106A", ["TH75_5T"]);
                d.Log("回1106A（ユーザーの代わり）が駒野5番線で運転画面に入った");
            }),
            .. Every(19, 28.6, 0.1, "1161 の駒野の出発が、回1107A の発車時刻から10分たつまで開かない", async d =>
            {
                if (await d.StatusAtAsync("1161", "TH75") is not { } st) return;
                if (d.Recall("wait").All(x => x.Station != st))
                {
                    d.Remember("wait", "1161", st);
                    d.Log($"1161 の駒野: {st}");
                }
                if (st.Contains("出発開通")) throw new InvalidOperationException($"1161 の駒野の出発が、回1107A（乗務前）の発車時刻から10分たつ前に開きました（{st}）");
            }),
            new(24, "1161 は駒野で 回1107A（乗務前）を出発順序で待っている", d =>
                d.Recall("wait").Any(x => x.Station.Contains("回1107A（乗務前）")) ? Task.CompletedTask
                    : throw new InvalidOperationException($"1161 が駒野で 回1107A（乗務前）を待っていません（見た待ち: {string.Join("／", d.Recall("wait").Select(x => x.Station))}）")),
            new(34.5, "回1107A の発車時刻から10分で外れ、1161 は駒野を出た", d => PassedAsync(d, "1161", "TH75"))
        ]),

        // ダイヤ運転中、ダイヤの列車は、出発順序でダイヤのない列車を待たない（RouteEngine.DiaSkipsNoDia・DiaPassesNoDia）。
        // ユーザーの代わりが、時刻表にない上りの 9992 で津崎1番線（上りの待避線）に出て、動かない。上りのダイヤの列車 1320A（津崎 13:35:10 通過）・
        // 1360（13:43:25〜13:43:50 停車）・1384C（13:50:50 通過）は、みな2番線を使うので、1番線の 9992 を追い越して流れる（試9392 はダイヤにあるが、試験では走らない）
        // （出発順序・前を走る列車として 9992 を待たない）。13:47 に 9992 が出発要求をしたら、出発の進路が出る（1384C の前でも後でもよい。
        // いつまでも出ない、にならない）。出たら運転画面を出て、残る継続乗務の在線を消す。13:30〜14:00 は、津崎1番線を使うダイヤの列車がいない（次は 1364 の 14:03 着）
        // 浜園の上りは1線なので、9992 を追い越す前のダイヤの列車には、浜園の見込みに「先行列車（9992）が先」が出る（津崎で追い越せば消える。待ちではない）
        new("ダイヤのない列車を複線の駅で追い越す", "13:30", 28, "時刻表にない 9992 で津崎1番線に出て動かない。2番線を通る上りのダイヤの列車は 9992 を待たずに流れる。9992 が出発要求をしたら出発の進路が出る",
        [
            new(0.3, "時刻表にない 9992 で津崎1番線に出る（動かない）", async d =>
            {
                await d.JoinPlayerAsync("9992", ["TH71_1RAT"]);
                d.Log("9992（ユーザーの代わり・ダイヤのない列車）が津崎1番線で運転画面に入った");
            }),
            new(3, "9992 が在線に出ている", d => NoDiaAppearedAsync(d, "9992", "TH71")),
            .. Every(3.2, 26, 0.2, "9992 の津崎の待ちと、上りのダイヤの列車を見る",
                d => WatchNoDiaAsync(d, "9992", "TH71", "津崎", ["4R"], ["1320A", "1360", "1384C"])),
            new(8, "1320A は津崎を通った（9992 を待たない）", d => PassedAsync(d, "1320A", "TH71")),
            new(16.5, "1360 は津崎を出た（9992 を待たない）", d => PassedAsync(d, "1360", "TH71")),
            new(17, "9992 が津崎で出発要求をする", d => NoDiaRequestAsync(d)),
            new(27, "9992 に出発の進路が出た。ダイヤの列車は 9992 を待っていない", d => NoDiaDoneAsync(d, "9992", "TH71", [("1320A", "TH71_23T", "13:35:10"), ("1360", "TH71_23T", "13:43:50"), ("1384C", "TH71_23T", "13:50:50")]))
        ]),

        // 運転停車（ダイヤの「運停」）: 自動運転列車も止まり、発車時刻になるまで出ない（ユーザーが決めた。2026-12-03。#238 で直した）。
        // 回1095（大道寺で 895C から列番が変わる回送）は、新野崎4番線に 10:43:30 着・10:48:50 発の運転停車（客扱いなし）。
        // 直す前は、運転停車を通過として走り、新野崎に止まらなかった
        new("運転停車で発車時刻まで止まる", "10:28", 26, "回1095 は新野崎4番線で運転停車（10:43:30 着・10:48:50 発）。着いてから発車時刻まで止まり、時刻より前に出ない",
        [
            .. Every(16.5, 20.5, 0.5, "回1095 が新野崎に止まっている（発車時刻 10:48:50 より前に出ていない）", d => StaysAtAsync(d, "回1095", "新野崎")),
            new(25, "回1095 が新野崎を発車時刻より後に出た", d => DepartedAfterAsync(d, "回1095", "新野崎", "10:48:50"))
        ]),

        // 0時をまたぐ自動運転列車（#238 で直した）: ダイヤの24時台の時刻（"24:01:30"）を読めず「時刻なし」になり、発車時刻を待たなかった。
        // 2365（高見沢 24:01:30・水越 24:04:00・藤江 24:06:05 発、大道寺 24:08:50 着）と 2398（津崎 24:03:50・浜園 24:06:00・新野崎 24:11:40 発、
        // 大道寺 24:15:55 着）が、0時を過ぎた駅を発車時刻より前に出ない（決まり「早発」で全部の止まる駅を見る）。
        // ダイヤには、24時台に始発駅を出る列車がない（いちばん遅い始発は 2365 の日野森 23:59:00）ので、24時台の始発は見られない
        new("0時をまたぐ自動運転列車", "23:50", 26, "2365・2398 が、0時を過ぎた24時台の時刻の駅を、発車時刻より前に出ない（決まり「早発」）。0時を過ぎてから2駅以上を出たのを見る",
        [
            new(25.5, "2365・2398 が0時を過ぎてから止まる駅を出た（発車時刻より前に出ていない）", d =>
            {
                foreach (var train in new[] { "2365", "2398" })
                {
                    var after = d.DeparturesOf(train).Where(x => x.Sec >= 86400).ToList();
                    d.Log($"{train} が0時を過ぎてから出た駅: {(after.Count == 0 ? "なし" : string.Join("、", after.Select(x => $"{x.Station} {x.At}")))}");
                    if (after.Count < 2) throw new InvalidOperationException($"{train} が0時を過ぎてから止まる駅を出たのを {after.Count}駅しか見ていません（{d.DeparturesOf(train).Count}駅を見た）。決まり「早発」で見ていません");
                }
                return Task.CompletedTask;
            })
        ]),

        // 列番が別の列番の一部になる2本（872 と 3872）が、同じ駅（新野崎）で入換と出発をする（#241 で、入換の列車を待つかの判断が、
        // 区切りなしの Contains で 872 が 3872 に当たっていたのを直した）。3872 は新野崎1番線に 08:30:30 に着き、入換で4番線へ移って 3873 で 08:46:20 に出る。
        // 872 は新野崎2番線 08:34:50 発（3872 の接続を受ける）。どちらも詰まらず、872 は新野崎を出て、3873 も新野崎を出る
        new("列番の一部が同じ2本が新野崎で入換と出発", "08:20", 32, "3872 が新野崎1番線に着いて入換で4番線へ移り 3873 で出る間に、872 が新野崎2番線から出る。872 が 3872 の入換を待ち続けず、どちらも出る",
        [
            new(10.5, "3872 が新野崎に着いた", async d => d.Log($"3872: {await d.AiWhereAsync("3872") ?? "いない"}（{await d.AiStatusAsync("3872") ?? "-"}）・872: {await d.AiWhereAsync("872") ?? "いない"}")),
            new(19, "872 が新野崎を出た（3872 の入換を待ち続けていない）", d => PassedAsync(d, "872", "TH67")),
            new(31, "3872 が入換をして、3873 で新野崎を出た", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("3872")) throw new InvalidOperationException($"3872 が入換をしていません: {await d.AiWhereAsync("3872")}（{await d.AiStatusAsync("3872")}）");
                await PassedAsync(d, "3873", "TH67");
            })
        ]),

        // 接続を切ったあとロープレ時刻を設定すると、接続待ちが戻る（ユーザーが決めた。2026-12-03。#241 で直した。
        // ロープレ時刻の設定は、手で入れた指示をまとめて消す。接続の切りも、司令員が切った組も自動で切った組も戻す）。
        // 大道寺の 1991C（19:23 発）は 1873（19:21:30 着）を待つ（ダイヤの「(接)」）。試験が切ってから、ロープレ時刻を 19:16 に設定する
        new("接続を切ったあとロープレ時刻を設定すると戻る", "18:55", 26, "大道寺で 1991C が 1873 を待つ接続を切り、ロープレ時刻を 19:16 に設定する。接続待ちが戻る（切れていない）",
        [
            new(19.5, "1991C の 1873 待ちを切る", async d =>
            {
                if (await d.ConnectionRowAsync("1991C") is not { } row) throw new InvalidOperationException("接続待ちの一覧に 1991C がいません");
                var key = row.GetProperty("key").GetString() ?? "";
                await d.PostAsync("route/connection", new { key, cut = true });
                if (await d.ConnectionRowAsync("1991C") is not { } after || !after.GetProperty("cut").GetBoolean()) throw new InvalidOperationException("接続を切れませんでした");
                d.Log($"1991C の接続を切った（{key}）");
            }),
            new(20, "ロープレ時刻を 19:16 に設定する", async d =>
            {
                await d.PostAsync("clock", new { time = "19:16:00", running = true });
                d.Log("ロープレ時刻を 19:16 に設定");
            }),
            new(24, "1991C の 1873 待ちが戻っている", async d =>
            {
                var line = d.RecordLines("incidents").FirstOrDefault(l => l.Contains("1991C の 1873 待ち") && l.Contains("接続の切り"));
                d.Log($"記録: {line ?? "（戻した記録なし）"}");
                if (await d.ConnectionRowAsync("1991C") is not { } row) throw new InvalidOperationException("ロープレ時刻を設定したあと、接続待ちの一覧に 1991C がいません");
                if (row.GetProperty("cut").GetBoolean()) throw new InvalidOperationException("ロープレ時刻を設定しても、接続が切れたままです");
            })
        ]),

        // 人間卒業モード（区間）: 画面からの申請と、司令用管理画面の区間の許可の両方がそろったときだけ、その駅を自動の進路から切り離す
        // （申請は信号制御盤の解放の鍵 R と同じ働き）。そのあいだ、ボタン1つ（op=take）で進路が開き、取消（op=cancel）でてこが定位へ戻る。
        // 許可を取り消すと、画面で倒したてこは定位へ戻り、自動の進路に戻る
        new("人間卒業モードの申請と許可", "12:00", 5, "司令員の出勤中に、館浜〜大道寺の区間で、大道寺の申請だけ・許可だけでは自動の進路から切り離さず、両方そろうと切り離す（申請のない館浜は切り離さない）。ボタン1つで進路が開き、取消でてこが戻る。人間卒業モードの間は信号制御盤のてこを断る。許可を取り消すと自動に戻る",
        [
            new(0.2, "司令員を出勤させる（司令員が手で許可する）", async d => { await d.DispatcherOnAsync(); d.Log("試験の中で作った司令員が出勤した（いないと、申請だけで自動で許可される）"); }),
            new(0.4, "申請だけでは、自動の進路から切り離さない", async d =>
            {
                var r = await d.RelayOpAsync("TH65", new { op = "graduate", id = "on" }, adminKey: false);
                if (!r.Ok) throw new InvalidOperationException($"申請が断られました: {r.Message}");
                if (await d.PanelControlledAsync("TH65")) throw new InvalidOperationException("許可がないのに、大道寺が自動の進路から切り離されました");
                var take = await d.RelayOpAsync("TH65", new { op = "take", id = "7R" }, adminKey: false);
                if (take.Ok) throw new InvalidOperationException("許可がないのに、ボタンで進路が取れました");
                d.Log($"申請だけ: 切り離さない。ボタンは断られる（{take.Message}）");
            }),
            new(0.6, "許可とそろうと、自動の進路から切り離す", async d =>
            {
                await d.PostAsync("route/graduate", new { section = "TH76-TH65", allow = true });
                await Task.Delay(500);
                if (!await d.PanelControlledAsync("TH65")) throw new InvalidOperationException("申請と許可がそろったのに、大道寺が自動の進路から切り離されていません");
                if (await d.PanelControlledAsync("TH76")) throw new InvalidOperationException("申請のない館浜まで、自動の進路から切り離されました");
                var lever = await d.RelayOpAsync("TH65", new { op = "signal", id = "7", dir = "R" }, adminKey: false);
                if (lever.Ok) throw new InvalidOperationException("人間卒業モードの間に、信号制御盤のてこが倒せました（両方から扱えてしまう）");
                d.Log($"申請と許可がそろって、大道寺だけを自動の進路から切り離した。信号制御盤のてこは断る（{lever.Message}）");
                await GraduateSwitchAsync(d, "TH65", "7R");
            }),
            new(0.8, "ボタン1つで進路が開き、取消でてこが戻る", d => GraduateTakeAsync(d, "TH65", ["30R", "29LB", "7R", "8R", "21RX", "13LC", "2R", "1RA"])),
            new(2.5, "許可を取り消すと、てこが戻り、自動の進路に戻る", async d =>
            {
                await d.RelayOpAsync("TH65", new { op = "take", id = "7R" }, adminKey: false);   // 倒したまま許可を取り消す
                await d.PostAsync("route/graduate", new { section = "TH76-TH65", allow = false });
                await Task.Delay(800);
                if (await d.PanelControlledAsync("TH65")) throw new InvalidOperationException("許可を取り消したのに、大道寺が自動の進路から切り離されたままです");
                var st = await d.RelayStateAsync("TH65");
                var reversed = st.GetProperty("sig").EnumerateObject().Where(p => p.Value.GetString() != "N").Select(p => p.Name).ToList();
                if (reversed.Count > 0) throw new InvalidOperationException($"許可を取り消したのに、てこ {string.Join("・", reversed)} が倒れたままです");
                d.Log("許可を取り消した: てこは全部定位、自動の進路に戻った");
            }),
            new(2.8, "申請を取り下げる", async d => { await d.RelayOpAsync("TH65", new { op = "graduate", id = "off" }, adminKey: false); d.Log("申請を取り下げた"); })
        ]),

        // 人間卒業モードの切替中: 自動進路構成が大道寺で進路を取っている（ラインライトが白い）ときに申請と許可をそろえると、すぐには動かず切替中になる。
        // 切替中はボタン（op=take）を断り、自動の進路を列車が通り終わったら動作中になる（2026-12-06 ユーザーの指示）
        new("人間卒業モードの切替中", "12:00", 8, "司令員の出勤中に、大道寺で自動の進路が出ているときに館浜〜大道寺を許可すると、切替中になってボタンを断り、自動の進路を列車が通り終わってから動作中になる",
        [
            new(0.2, "司令員を出勤させる（司令員が手で許可する）", async d => { await d.DispatcherOnAsync(); d.Log("試験の中で作った司令員が出勤した"); }),
            new(0.4, "大道寺に自動の進路が出たら、申請と許可をそろえる", async d =>
            {
                List<string> auto = [];
                for (var i = 0; i < 80 && auto.Count == 0; i++)   // 実際の時間で40秒まで（8倍速ならロープレ時刻で5分あまり）
                {
                    var st = await d.RelayStateAsync("TH65");
                    var own = st.GetProperty("set").EnumerateArray().Select(x => x.GetString()).ToHashSet();
                    auto = st.GetProperty("lit").EnumerateArray().Select(x => x.GetProperty("r").GetString() ?? "").Where(r => !own.Contains(r)).ToList();
                    if (auto.Count == 0) await Task.Delay(500);
                }
                if (auto.Count == 0) throw new InvalidOperationException("大道寺に自動の進路が出ませんでした（切替中を試せません）");
                await d.RelayOpAsync("TH65", new { op = "graduate", id = "on" }, adminKey: false);
                await d.PostAsync("route/graduate", new { section = "TH76-TH65", allow = true });
                await Task.Delay(300);
                var g = (await d.RelayStateAsync("TH65")).GetProperty("graduate");
                if (!g.GetProperty("switching").GetBoolean())
                    throw new InvalidOperationException($"自動の進路（{string.Join("・", auto)}）が出ているのに、切替中になりませんでした");
                if (!await d.PanelControlledAsync("TH65")) throw new InvalidOperationException("切替中なのに、大道寺が自動の進路から切り離されていません（新しい自動の進路を取ってしまう）");
                d.Log($"自動の進路（{string.Join("・", auto)}）が出ているときに許可した: 切替中になり、自動の進路から切り離した");
                await GraduateSwitchAsync(d, "TH65", "7R");
            }),
            new(0.6, "動作中になったら、ボタン1つで進路が開く", d => GraduateTakeAsync(d, "TH65", ["30R", "29LB", "7R", "8R", "21RX", "13LC", "2R", "1RA"])),
            new(0.8, "許可を取り消し、申請を取り下げる", async d =>
            {
                await d.PostAsync("route/graduate", new { section = "TH76-TH65", allow = false });
                await d.RelayOpAsync("TH65", new { op = "graduate", id = "off" }, adminKey: false);
                d.Log("許可を取り消し、申請を取り下げた");
            })
        ]),

        // 来ない列車の自動の進路を解く（2026-12-06 ユーザーの決定）: 自動進路構成が進路を取ったあと、その列車が来なくなる（遅れて消された・手前で止まったまま）と、
        // 進路が開いたまま残り、人間卒業モードの切替中・司令員不在の駅扱いの開放の許可待ちが終わらなかった。駅を人に渡す途中は、
        // 列車がまだ接近していない自動の進路をサーバーが解く（RouteEngine.ReleaseForHandOver）。
        // 時刻表の形: 回1750 は新野崎4番線 17:00 発 → 江ノ原信号場 → 大道寺 17:04 着。江ノ原信号場の場内 1RC は新野崎を出たところで取り、その接近鎖錠の区間はもっと先（大道寺の場内は江ノ原信号場に来てから取るので、取ったときにはもう接近している）。ユーザーの代わりが新野崎4番線に出て、出発の進路（6R）の先まで出たところで止まったままにする
        // （江ノ原信号場の進路は取るが、列車は来ない）。止まったままの 回1750 のうしろに列車が詰まるのは、この場面の見込みどおり
        new("来ない列車の自動の進路を解く", "16:50", 16, "回1750（ユーザーの代わり）が新野崎を出たところで止まったままになり、江ノ原信号場の進路が開いたまま残る。人間卒業モードを申請・許可すると、その進路を解いて動作中になる。取り下げたあと、司令員不在で信号扱いが江ノ原信号場に出勤すると、その進路を解いて駅扱いを開放する",
        [
            new(0.2, "司令員を出勤させ、回1750 で新野崎4番線に出る", async d =>
            {
                await d.DispatcherOnAsync();
                await d.GiveRelayKeyRoleAsync();
                d.Remember("mode", await d.StationModeAsync("TH66S"), "TH66S");
                await d.JoinPlayerAsync("回1750", ["TH67_4LT"]);
                d.Log("試験の中で作った司令員が出勤し、回1750（ユーザーの代わり）が新野崎4番線で運転画面に入った（動かない）");
            }),
            new(9.6, "新野崎の出発の進路が出たら、その先まで出て止まる。江ノ原信号場の進路が出たら、人間卒業モードを申請・許可する（列車は来ない）", async d =>
            {
                var il67 = await d.InterlockOfAsync("TH67");
                if (!await Driver.WaitUntilAsync(() => Task.FromResult(d.PlayerRoutes().Any(x => x.Interlocking == il67 && x.RouteName == "6R")), 90))
                    throw new InvalidOperationException($"回1750 に新野崎の出発の進路 6R が出ません（{await d.StatusAtAsync("回1750", "TH67") ?? "-"}）");
                d.EnterPlayer(["TH67_SST"]);
                d.Log("回1750 が新野崎の出発の進路 6R の先（TH67_SST）まで出て、止まった");
                var routes = await StuckRoutesAsync(d);
                await d.RelayOpAsync("TH66S", new { op = "graduate", id = "on" }, adminKey: false);
                await d.PostAsync("route/graduate", new { section = "TH76-TH65", allow = true });
                d.Log($"回1750 の江ノ原信号場の進路（{string.Join("・", routes)}）が出ている。江ノ原信号場を申請し、館浜〜大道寺を許可した");
                await WaitStuckReleasedAsync(d, "人間卒業モード");
                for (var i = 0; ; i++)
                {
                    var g = (await d.RelayStateAsync("TH66S")).GetProperty("graduate");
                    if (g.GetProperty("active").GetBoolean()) { d.Log($"江ノ原信号場が動作中になった（{i * 0.5:0.#}秒）"); break; }
                    var left = g.GetProperty("left").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                    if (left.Intersect(routes).Any() && i > 20) throw new InvalidOperationException($"解いたはずの 回1750 の進路（{string.Join("・", left.Intersect(routes))}）が、切替中の残りに出ています");
                    if (i >= 240) throw new InvalidOperationException($"実際の時間で2分待っても、江ノ原信号場が切替中のままです（残り: {string.Join("・", left)}）");
                    await Task.Delay(500);
                }
            }),
            new(12.0, "許可を取り消し、申請を取り下げる（回1750 の江ノ原信号場の進路を取り直す）", async d =>
            {
                await d.PostAsync("route/graduate", new { section = "TH76-TH65", allow = false });
                await d.RelayOpAsync("TH66S", new { op = "graduate", id = "off" }, adminKey: false);
                var routes = await StuckRoutesAsync(d);
                d.Log($"許可を取り消し、申請を取り下げた: 回1750 の江ノ原信号場の進路（{string.Join("・", routes)}）をまた取った");
            }),
            new(12.5, "司令員が退勤し、信号扱いが江ノ原信号場に出勤すると、来ない列車の進路を解いて駅扱いを開放する。信号扱いが退勤すると元に戻す", async d =>
            {
                await d.DispatcherOffAsync();
                await d.RelayAttendAsync("TH66S", true);
                await WaitStuckReleasedAsync(d, "駅扱いの開放");
                if (!await Driver.WaitUntilAsync(async () => await d.ReleaseStateAsync("TH66S") == "auto", 150))
                    throw new InvalidOperationException("実際の時間で150秒待っても、江ノ原信号場の駅扱いが開放されません");
                d.Log("江ノ原信号場の駅扱いを開放した（司令員不在）");
                await d.RelayAttendAsync("TH66S", false);
                var mode = d.Recall("mode")[0].Train;
                if (!await Driver.WaitUntilAsync(async () => await d.StationModeAsync("TH66S") == mode && !await d.PanelControlledAsync("TH66S"), 10))
                    throw new InvalidOperationException($"信号扱いが退勤したのに、江ノ原信号場が元の扱い（{mode}）と自動の進路に戻りません");
                d.Log($"信号扱いが退勤した: 江ノ原信号場は元の扱い（{mode}）と自動の進路に戻った");
                d.LeavePlayer();
                await Task.Delay(1000);
                foreach (var id in await d.GhostIdsAsync("回1750")) await d.PostAsync("continue/delete", new { id });
                d.Log("回1750 の運転画面を出て、残した在線を消した");
            })
        ], Expected: [("詰まり", "*")]),

        // 人間卒業モードの三郷: 三郷には信号制御盤がないが、藤江〜三郷の区間で申請と許可がそろうと、画面のボタンで4つの進路（12R・13R・14L・12L）を取れる。
        // 信号制御盤のてこの操作は断る（盤がない）
        new("人間卒業モードの三郷の4進路", "12:00", 5, "司令員の出勤中に、藤江〜三郷の区間を許可し、三郷を申請すると、三郷を自動の進路から切り離し、ボタンで 12R・13R・14L・12L を取れる。盤のてこの操作は断る。許可を取り消すと自動に戻る",
        [
            new(0.2, "司令員を出勤させる（司令員が手で許可する）", async d => { await d.DispatcherOnAsync(); d.Log("試験の中で作った司令員が出勤した"); }),
            new(0.4, "藤江〜三郷を許可し、三郷を申請する", async d =>
            {
                await d.PostAsync("route/graduate", new { section = "TH64-TH57", allow = true });
                var r = await d.RelayOpAsync("TH57", new { op = "graduate", id = "on" }, adminKey: false);
                if (!r.Ok) throw new InvalidOperationException($"三郷の申請が断られました: {r.Message}");
                await Task.Delay(500);
                if (!await d.PanelControlledAsync("TH57")) throw new InvalidOperationException("申請と許可がそろったのに、三郷が自動の進路から切り離されていません");
                await GraduateSwitchAsync(d, "TH57", "13R");
                var lever = await d.RelayOpAsync("TH57", new { op = "signal", id = "13", dir = "R" }, adminKey: false);
                if (lever.Ok) throw new InvalidOperationException("信号制御盤のない三郷で、てこの操作が通りました");
                d.Log($"三郷を自動の進路から切り離した。盤のてこの操作は断る（{lever.Message}）");
            }),
            new(0.6, "三郷の4進路をボタンで取る", async d =>
            {
                var done = new List<string>();
                foreach (var name in new[] { "12R", "13R", "14L", "12L" })
                    if (await GraduateTakeAsync(d, "TH57", [name], must: false)) done.Add(name);
                if (done.Count < 2) throw new InvalidOperationException($"三郷で、ボタンで進路ができたのが {done.Count} つだけでした（{string.Join("・", done)}）");
                d.Log($"三郷: {string.Join("・", done)} をボタンで取って取り消せた" + (done.Count < 4 ? "（ほかは列車がいて試せなかった）" : ""));
            }),
            new(3.5, "許可を取り消すと、自動の進路に戻る", async d =>
            {
                await d.PostAsync("route/graduate", new { section = "TH64-TH57", allow = false });
                await d.RelayOpAsync("TH57", new { op = "graduate", id = "off" }, adminKey: false);
                await Task.Delay(800);
                if (await d.PanelControlledAsync("TH57")) throw new InvalidOperationException("許可を取り消したのに、三郷が自動の進路から切り離されたままです");
                d.Log("許可を取り消し、申請を取り下げた: 三郷は自動の進路に戻った");
            })
        ]),

        // 人間卒業モードと駅扱いの駅: 駅扱い（司令用管理画面で駅扱い、かつ信号制御盤の解放の鍵が R）の駅は、信号制御盤の操作だけが効き、
        // 人間卒業モードの画面のボタン（op=take・cancel）は断る（2026-12-05 ユーザーの指示）。
        // 駅扱いになると申請は取り下げ、駅扱いの間は申請を断る。鍵を N に戻すと、倒れたてこは定位・転てつてこは自動へ戻り、
        // 人間卒業モードではなく自動の進路に戻る（2026-12-11 ユーザーの決定。本番の新野崎で、反位のまま残ったてこの進路が自動の間も出続けた）
        new("人間卒業モードは駅扱いの駅を扱わない", "12:00", 5, "館浜〜大道寺を許可し、大道寺を申請したあと、大道寺を駅扱いにして解放の鍵を R にすると、申請は取り下げ、画面のボタンと申請は断り、信号制御盤のてこは効く。てこを倒したまま鍵を N に戻すと、てこは定位・転てつてこは自動に戻り、自動の進路に戻る。申請し直すと画面から扱える",
        [
            new(0.2, "司令員を出勤させ、信号扱いの役職を振る（信号扱いには出勤しない）", async d =>
            {
                await d.DispatcherOnAsync();
                await d.GiveRelayKeyRoleAsync();
                d.Log("試験の中で作った司令員が出勤し、信号扱いの役職を振った（司令員が手で許可する）");
            }),
            new(0.4, "許可と申請をそろえ、大道寺を駅扱いにして鍵を R にする", async d =>
            {
                await d.PostAsync("route/graduate", new { section = "TH76-TH65", allow = true });
                await d.RelayOpAsync("TH65", new { op = "graduate", id = "on" }, adminKey: false);
                d.Remember("mode", "TH65", await d.StationModeAsync("TH65"));
                await d.PostAsync("route/station-mode", new { station = "TH65", mode = "local", central = false });
                foreach (var (id, dir) in new[] { ("insert", "R"), ("turn", "R") })
                {
                    var k = await d.RelayOpAsync("TH65", new { op = "key", id, dir }, adminKey: false);
                    if (!k.Ok) throw new InvalidOperationException($"解放の鍵（{id}）が断られました: {k.Message}");
                }
                await Task.Delay(500);
                var st = await d.RelayStateAsync("TH65");
                if (st.GetProperty("graduate").GetProperty("active").GetBoolean()) throw new InvalidOperationException("駅扱いで鍵が R なのに、大道寺の人間卒業モードが動いたままです");
                if (st.GetProperty("graduate").GetProperty("on").GetBoolean()) throw new InvalidOperationException("駅扱いになったのに、大道寺の人間卒業モードの申請が残っています（鍵を N に戻すと自動ではなく人間卒業モードになる）");
                d.Log("大道寺を駅扱いにして、解放の鍵を R にした（人間卒業モードは止まり、申請は取り下げ）");
            }),
            new(0.6, "画面のボタンは断り、信号制御盤のてこは効く", async d =>
            {
                var take = await d.RelayOpAsync("TH65", new { op = "take", id = "7R" }, adminKey: false);
                if (take.Ok) throw new InvalidOperationException("駅扱いの大道寺で、人間卒業モードのボタンが通りました");
                var cancel = await d.RelayOpAsync("TH65", new { op = "cancel", id = "7R" }, adminKey: false);
                if (cancel.Ok) throw new InvalidOperationException("駅扱いの大道寺で、人間卒業モードの取消が通りました");
                var apply = await d.RelayOpAsync("TH65", new { op = "graduate", id = "on" }, adminKey: false);
                if (apply.Ok) throw new InvalidOperationException("駅扱いの大道寺で、人間卒業モードの申請が通りました");
                var lever = await d.RelayOpAsync("TH65", new { op = "signal", id = "7", dir = "R" }, adminKey: false);
                if (!lever.Ok) throw new InvalidOperationException($"駅扱いの大道寺で、信号制御盤のてこが断られました: {lever.Message}");
                // てこ 7 を倒したまま着点 X を押して 7R を取り、転てつてこ 41 も反位にしておく（戻さずに鍵を N にする）
                await d.RelayOpAsync("TH65", new { op = "dest", id = "X" }, adminKey: false);
                var pt = await d.RelayOpAsync("TH65", new { op = "point", id = "41", dir = "R" }, adminKey: false);
                if (!pt.Ok) throw new InvalidOperationException($"駅扱いの大道寺で、転てつてこ 41 が断られました: {pt.Message}");
                var st = await d.RelayStateAsync("TH65");
                if (st.GetProperty("sig").GetProperty("7").GetString() != "R") throw new InvalidOperationException("信号制御盤のてこ 7 が倒れません");
                d.Log($"画面のボタン・申請は断った（{take.Message}／{apply.Message}）。信号制御盤のてこ 7 を倒して 7R を選び、転てつてこ 41 を反位にした");
            }),
            new(1.0, "てこを倒したまま鍵を N に戻すと、てこが戻り、自動の進路に戻る", async d =>
            {
                foreach (var (id, dir) in new[] { ("turn", "L"), ("remove", "L") })
                {
                    var k = await d.RelayOpAsync("TH65", new { op = "key", id, dir }, adminKey: false);
                    if (!k.Ok) throw new InvalidOperationException($"解放の鍵（{id}）が断られました: {k.Message}");
                }
                await d.PostAsync("route/station-mode", new { station = "TH65", mode = d.Recall("mode").FirstOrDefault().Station ?? "train" });
                await Task.Delay(800);
                var st = await d.RelayStateAsync("TH65");
                var reversed = st.GetProperty("sig").EnumerateObject().Where(p => p.Value.GetString() != "N").Select(p => p.Name).ToList();
                if (reversed.Count > 0) throw new InvalidOperationException($"鍵を N に戻したのに、てこ {string.Join("・", reversed)} が倒れたままです（盤の進路が自動の間も出続ける）");
                var manual = st.GetProperty("ptLever").EnumerateObject().Where(p => p.Value.GetString() != "A").Select(p => p.Name).ToList();
                if (manual.Count > 0) throw new InvalidOperationException($"鍵を N に戻したのに、転てつてこ {string.Join("・", manual)} が自動に戻っていません");
                // 7R は解けたか、接近区間に列車がいれば接近鎖錠の時素で解ける途中（timers）。てこが戻っても残ったままなら失敗
                var timers = st.GetProperty("timers").EnumerateObject().Select(p => p.Name).ToHashSet();
                if (st.GetProperty("set").EnumerateArray().Any(x => x.GetString() == "7R") && !timers.Contains("7R"))
                    throw new InvalidOperationException("鍵を N に戻したのに、盤で取った 7R が解けずに残っています");
                if (st.GetProperty("graduate").GetProperty("on").GetBoolean() || st.GetProperty("graduate").GetProperty("active").GetBoolean())
                    throw new InvalidOperationException("鍵を N に戻したら、自動ではなく人間卒業モードになりました");
                if (await d.PanelControlledAsync("TH65")) throw new InvalidOperationException("鍵を N に戻したのに、大道寺が自動の進路から切り離されたままです");
                d.Log($"鍵を N に戻して抜き、駅の扱いを元に戻した: てこは定位・転てつてこは自動、7R は{(timers.Contains("7R") ? "接近鎖錠の時素で解ける途中" : "解けた")}。自動の進路に戻った");
            }),
            new(1.5, "申請し直すと、画面から扱える", async d =>
            {
                var r = await d.RelayOpAsync("TH65", new { op = "graduate", id = "on" }, adminKey: false);
                if (!r.Ok) throw new InvalidOperationException($"鍵を N に戻したあとの申請が断られました: {r.Message}");
                await GraduateSwitchAsync(d, "TH65", "7R");
                d.Log("申請し直した: 人間卒業モードがまた動く");
            }),
            new(2.5, "許可を取り消し、申請を取り下げる", async d =>
            {
                await d.PostAsync("route/graduate", new { section = "TH76-TH65", allow = false });
                await d.RelayOpAsync("TH65", new { op = "graduate", id = "off" }, adminKey: false);
                await Task.Delay(500);
                if (await d.PanelControlledAsync("TH65")) throw new InvalidOperationException("許可を取り消したのに、大道寺が自動の進路から切り離されたままです");
                d.Log("許可を取り消し、申請を取り下げた");
            })
        ]),

        // 司令員がいないときの駅扱いの開放（信号制御盤。2026-12-05 ユーザーと決めた）: 信号扱いでその駅に出勤したことが申請。
        // 司令員の出勤中は、申請は司令用管理画面に「申請あり」と出るだけで、駅の扱いは変えない（司令員が手で許可する）。
        // 司令員がいないと、その駅の自動の進路を止め（盤で扱っているのと同じ）、サーバーが取った進路が全部解けたら駅扱いにして、
        // その駅あての運転通告書（kind "station"）を FAX に出す。信号扱いが退勤すると、元の扱いに戻し、自動の進路に戻す
        new("司令員不在の駅扱いの開放（信号制御盤）", "12:00", 14, "司令員の出勤中に信号扱いが大道寺に出勤しても駅の扱いは変わらない。司令員が退勤すると、大道寺の自動の進路を止め、進路が全部解けたら駅扱いにして、FAX に開放の運転通告書を出す。解放の鍵を R にすると盤のてこが効く。信号扱いが退勤すると元の扱いと自動の進路に戻る",
        [
            new(0.2, "司令員を出勤させ、信号扱いの役職を振る", async d =>
            {
                await d.DispatcherOnAsync();
                await d.GiveRelayKeyRoleAsync();
                d.Remember("mode", await d.StationModeAsync("TH65"), "TH65");
                d.Log($"試験の中で作った司令員が出勤し、信号扱いの役職を振った（大道寺は {d.Recall("mode")[0].Train}）");
            }),
            new(0.4, "司令員の出勤中は、信号扱いが出勤しても駅の扱いを変えない", async d =>
            {
                await d.RelayAttendAsync("TH65", true);
                await Task.Delay(3000);
                var row = await d.StationModeRowAsync("TH65");
                if (!row.GetProperty("applied").GetBoolean()) throw new InvalidOperationException("信号扱いが大道寺に出勤したのに、司令用管理画面に申請が出ません");
                if (row.GetProperty("release").ValueKind == JsonValueKind.String) throw new InvalidOperationException($"司令員の出勤中なのに、駅扱いの開放が自動で動きました（{row.GetProperty("release").GetString()}）");
                if (row.GetProperty("mode").GetString() == "local") throw new InvalidOperationException("司令員の出勤中なのに、大道寺が自動で駅扱いになりました");
                if (await d.PanelControlledAsync("TH65")) throw new InvalidOperationException("司令員の出勤中なのに、大道寺の自動の進路が止まりました");
                d.Log("司令員の出勤中: 申請あり と出るだけで、駅の扱い・自動の進路はそのまま");
            }),
            new(1.0, "司令員が退勤すると、自動の進路を止めて、解けたら駅扱いにする", async d =>
            {
                await d.DispatcherOffAsync();
                if (!await Driver.WaitUntilAsync(async () => await d.ReleaseStateAsync("TH65") != null, 10))
                    throw new InvalidOperationException("司令員が退勤したのに、大道寺の駅扱いの開放が始まりません");
                if (!await d.PanelControlledAsync("TH65")) throw new InvalidOperationException("開放の申請の間に、大道寺の自動の進路が止まっていません");
                var first = await d.ReleaseStateAsync("TH65");
                d.Log($"司令員が退勤した: 大道寺の自動の進路を止めた（{(first == "auto" ? "すぐ開放" : "許可待ち")}）");
                if (!await Driver.WaitUntilAsync(async () => await d.ReleaseStateAsync("TH65") == "auto", 150))
                    throw new InvalidOperationException("実際の時間で150秒待っても、大道寺の駅扱いが開放されません（自動で取った進路が解けない）");
                if (await d.StationModeAsync("TH65") != "local") throw new InvalidOperationException("開放したのに、大道寺が駅扱いになっていません");
                if (!await d.PanelControlledAsync("TH65")) throw new InvalidOperationException("開放したあと、鍵を R にする前に、大道寺の自動の進路が戻りました");
                var fax = await d.RelayFaxAsync("TH65") ?? throw new InvalidOperationException("大道寺の FAX が読めません");
                var hit = fax.Where(f => f.Value.Lines.Any(l => l.Text.Contains("駅扱いを開放する"))).ToList();
                if (hit.Count != 1) throw new InvalidOperationException($"大道寺の FAX に、駅扱いの開放の運転通告書が {hit.Count} 枚あります（1枚のはず）");
                d.Log($"大道寺を駅扱いにして、FAX に 第 {hit[0].Key} 号（{string.Join(" ", hit[0].Value.Lines.Select(l => l.Text))}）が届いた");
            }),
            new(4.0, "解放の鍵を R にすると、信号制御盤のてこが効く", async d =>
            {
                foreach (var (id, dir) in new[] { ("insert", "R"), ("turn", "R") })
                {
                    var k = await d.RelayOpAsync("TH65", new { op = "key", id, dir }, adminKey: false);
                    if (!k.Ok) throw new InvalidOperationException($"解放の鍵（{id}）が断られました: {k.Message}");
                }
                var lever = await d.RelayOpAsync("TH65", new { op = "signal", id = "7", dir = "R" }, adminKey: false);
                if (!lever.Ok) throw new InvalidOperationException($"開放した大道寺で、信号制御盤のてこが断られました: {lever.Message}");
                await d.RelayOpAsync("TH65", new { op = "signal", id = "7", dir = "L" }, adminKey: false);
                foreach (var (id, dir) in new[] { ("turn", "L"), ("remove", "L") }) await d.RelayOpAsync("TH65", new { op = "key", id, dir }, adminKey: false);
                d.Log("解放の鍵を R にして、てこ 7 を倒して戻せた。鍵は N に戻して抜いた");
            }),
            new(4.5, "信号扱いが退勤すると、元の扱いに戻し、自動の進路に戻す", async d =>
            {
                await d.RelayAttendAsync("TH65", false);
                var mode = d.Recall("mode")[0].Train;
                if (!await Driver.WaitUntilAsync(async () => await d.StationModeAsync("TH65") == mode && !await d.PanelControlledAsync("TH65"), 10))
                    throw new InvalidOperationException($"信号扱いが退勤したのに、大道寺が元の扱い（{mode}）と自動の進路に戻りません");
                if (await d.ReleaseStateAsync("TH65") != null) throw new InvalidOperationException("信号扱いが退勤したのに、駅扱いの開放が残っています");
                d.Log($"信号扱いが退勤した: 大道寺は {mode} に戻り、自動の進路に戻った");
            })
        ]),

        // 司令員がいないときの人間卒業モードの開放: 画面の［申請］（区間の駅を全部申請）だけで、区間の自動の進路を止め、全部解けたら区間を許可して、
        // 区間の駅あての運転通告書を出す（画面は /api/relay/graduate/区間/release で受け取る）。申請を取り下げると許可を取り消し、自動の進路に戻す
        new("司令員不在の人間卒業モードの開放", "12:00", 14, "司令員がいないとき、藤江〜三郷の区間の駅を全部申請すると、区間の自動の進路を止め、進路が全部解けたら区間を許可して開放の運転通告書を出し、画面の口に通告が出る。申請を取り下げると許可を取り消し、自動の進路に戻る",
        [
            new(0.2, "合い札を作る（司令員は出勤させない）", async d => { await d.DispatcherOnAsync(); await d.DispatcherOffAsync(); d.Log("試験の中で作った人でログインした（出勤はしない）"); }),
            new(0.4, "藤江〜三郷の区間の駅を全部申請すると、自動の進路を止めて、解けたら許可する", async d =>
            {
                string[] stations = ["TH64", "TH63", "TH62", "TH61", "TH59", "TH58", "TH57"];
                foreach (var st in stations)
                {
                    var r = await d.RelayOpAsync(st, new { op = "graduate", id = "on" }, adminKey: false);
                    if (!r.Ok) throw new InvalidOperationException($"{st} の申請が断られました: {r.Message}");
                }
                async Task<string?> State() => (await d.GraduateReleaseAsync("TH64-TH57")).GetProperty("state") is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
                if (!await Driver.WaitUntilAsync(async () => await State() != null, 10)) throw new InvalidOperationException("申請したのに、藤江〜三郷の開放が始まりません");
                foreach (var st in stations)
                    if (!await d.PanelControlledAsync(st)) throw new InvalidOperationException($"開放の申請の間に、{st} の自動の進路が止まっていません");
                d.Log("申請した: 藤江〜三郷の区間の自動の進路を止めた");
                if (!await Driver.WaitUntilAsync(async () => await State() == "auto", 200))
                    throw new InvalidOperationException("実際の時間で200秒待っても、藤江〜三郷が開放されません（自動で取った進路が解けない）");
                var rel = await d.GraduateReleaseAsync("TH64-TH57");
                if (rel.GetProperty("notice").ValueKind != JsonValueKind.Object) throw new InvalidOperationException("開放したのに、画面の口に許可の運転通告書が出ません");
                var lines = rel.GetProperty("notice").GetProperty("lines").EnumerateArray().Select(l => l.GetString() ?? "").ToList();
                if (!lines.Any(l => l.Contains("駅扱いを開放する"))) throw new InvalidOperationException($"許可の運転通告書の文が違います: {string.Join(" / ", lines)}");
                // 許可したあと、盤の側の切替中（自動の進路が残っていないかの確かめ）を抜けるまで少し待つ
                if (!await Driver.WaitUntilAsync(async () => (await d.RelayStateAsync("TH57")).GetProperty("graduate").GetProperty("active").GetBoolean(), 30))
                {
                    var g57 = (await d.RelayStateAsync("TH57")).GetProperty("graduate");
                    throw new InvalidOperationException($"開放したのに、三郷の人間卒業モードが動きません（切替中: {g57.GetProperty("switching").GetBoolean()}、残り: {string.Join("・", g57.GetProperty("left").EnumerateArray().Select(x => x.GetString()))}）");
                }
                var fax = await d.RelayFaxAsync("TH64");
                if (fax != null && !fax.Values.Any(f => f.Lines.Any(l => l.Text.Contains("駅扱いを開放する")))) throw new InvalidOperationException("藤江の FAX に、開放の運転通告書がありません");
                d.Log($"藤江〜三郷を自動で許可した: {rel.GetProperty("notice").GetProperty("title").GetString()}（{string.Join(" ", lines)}）");
            }),
            new(6.0, "申請を取り下げると、許可を取り消し、自動の進路に戻す", async d =>
            {
                foreach (var st in new[] { "TH64", "TH63", "TH62", "TH61", "TH59", "TH58", "TH57" })
                    await d.RelayOpAsync(st, new { op = "graduate", id = "off" }, adminKey: false);
                if (!await Driver.WaitUntilAsync(async () => !await d.PanelControlledAsync("TH57") && !await d.PanelControlledAsync("TH64"), 10))
                    throw new InvalidOperationException("申請を取り下げたのに、藤江〜三郷が自動の進路に戻りません");
                await Task.Delay(2000);   // 開放の見回り（1秒ごと）が許可を取り消すまで
                if (await d.PanelControlledAsync("TH57")) throw new InvalidOperationException("申請を取り下げたあと、三郷が自動の進路から切り離されました");
                var rel = await d.GraduateReleaseAsync("TH64-TH57");
                if (rel.GetProperty("state").ValueKind == JsonValueKind.String) throw new InvalidOperationException($"申請を取り下げたのに、開放が残っています（{rel.GetProperty("state").GetString()}）");
                d.Log("申請を取り下げた: 許可を取り消し、自動の進路に戻った");
            })
        ]),

        // 試験の仕組みの口の守り（#233・#235 で直した）:
        // ・信号制御盤の試験用の在線置き（op=occ）は、ログインしただけの人には断り、管理キーを付けたときだけ通す（試験のサーバーは Gokko:RelayPanelTestOcc を設定しない）
        // ・全員の出勤を外す（勤怠管理）は、乗務の出勤と行路だけを外し、司令員の出勤は残す（ユーザーが決めた。2026-12-03）
        new("信号制御盤の在線置きと出勤の外しの守り", "12:00", 4, "ログインしただけの人の信号制御盤の在線置きは断られ、管理キーつきなら通る。全員の出勤を外しても、司令員の出勤は残る",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(0.6, "信号制御盤の在線置きは、ログインだけでは断られ、管理キーつきなら通る", async d =>
            {
                var (station, circuit) = await d.RelayCircuitAsync();
                var plain = await d.RelayOpAsync(station, new { op = "occ", id = circuit }, adminKey: false);
                d.Log($"{station} {circuit} ログインだけ: {(plain.Ok ? "通った" : "断られた")}（{plain.Message}）");
                if (plain.Ok) throw new InvalidOperationException("ログインしただけの人の、試験用の在線置きが通りました");
                var keyed = await d.RelayOpAsync(station, new { op = "occ", id = circuit }, adminKey: true);
                d.Log($"{station} {circuit} 管理キーつき: {(keyed.Ok ? "通った" : "断られた")}（{keyed.Message}）");
                if (!keyed.Ok) throw new InvalidOperationException($"管理キーをつけた試験用の在線置きが断られました: {keyed.Message}");
                var back = await d.RelayOpAsync(station, new { op = "occ", id = circuit }, adminKey: true); // 置いた在線を消す
                if (!back.Ok) throw new InvalidOperationException($"置いた在線を消せませんでした: {back.Message}");
            }),
            new(1, "全員の出勤を外しても、司令員の出勤は残る", async d =>
            {
                await d.PostAsync("crew/attend/clear", new { });
                if (!await d.DispatcherOnDutyAsync()) throw new InvalidOperationException("全員の出勤を外したら、司令員の出勤まで外れました");
                d.Log("全員の出勤を外した。司令員の出勤は残っている");
            }),
            new(1.5, "司令員が退勤する", async d => { await d.DispatcherOffAsync(); d.Log("司令員が退勤した"); })
        ]),

        // 盤で扱う駅の取り遅れの記録（RouteEngine.PanelLate.cs）: 盤で扱う駅では自動の進路が止まる。自動なら進路を取っていた時に
        // 人が取れていなければ、進路の記録に「取り遅れ」を1回だけ書き、取れたら（ここでは盤の扱いをやめて自動が取る）「N秒遅れて取れた」を書く
        new("盤で扱う駅の取り遅れの記録", "12:00", 14, "駒野を盤で扱い、進路を取らずに列車を近づけると、進路の記録に「取り遅れ」が出る（同じ列車・場内か出発で1回）。盤の扱いをやめて自動が取ると「秒遅れて取れた」が出る",
        [
            new(0.5, "駒野を盤で扱う（駅扱い・解放の鍵を R）", async d =>
            {
                await d.DispatcherOnAsync();
                await d.PanelControlAsync("TH75", on: true);
                d.Log("駒野を盤で扱い始めた（進路は取らない）");
            }),
            new(5, "進路の記録に、駒野の取り遅れが出ている（列車・場内か出発ごとに1回）", async d =>
            {
                var all = await d.RouteLogAsync();
                // 盤では誰も進路を取っていない。盤の扱いになる前に自動が取っていた進路を「遅れなく取れた」と書かない
                if (all.FirstOrDefault(l => l.Contains(" 駒野 ") && l.Contains("遅れなく取れた")) is { } early)
                    throw new InvalidOperationException($"盤では誰も進路を取っていないのに、取れたと書かれました: {early}");
                var late = all.Where(l => l.Contains(" 駒野 ") && l.Contains("取り遅れ（自動なら今")).ToList();
                foreach (var l in late) d.Log(l);
                if (late.Count == 0) throw new InvalidOperationException("駒野を盤で扱い、進路を取らずにいたのに、進路の記録に取り遅れが出ていません");
                var dup = late.GroupBy(l => string.Join(" ", l.Split(' ').Skip(1).Take(3))).FirstOrDefault(g => g.Count() > 1);
                if (dup != null) throw new InvalidOperationException($"同じ列車・駅・場内か出発の取り遅れが2回以上書かれました: {dup.Key}");
                foreach (var l in late) d.Remember("late", string.Join(" ", l.Split(' ').Skip(1).Take(3)), "TH75");
            }),
            new(5.2, "駒野の盤の扱いをやめる（鍵を N・列車扱い）", async d =>
            {
                await d.PanelControlAsync("TH75", on: false);
                d.Log("駒野の盤の扱いをやめた（自動が進路を取る）");
            }),
            new(9, "取り遅れた進路に「秒遅れて取れた」が出ている", async d =>
            {
                var lines = await d.RouteLogAsync();
                foreach (var (key, _) in d.Recall("late"))
                {
                    var got = lines.FirstOrDefault(l => l.Contains(" " + key + " ") && l.Contains("秒遅れて取れた"));
                    d.Log(got ?? $"{key}: 取れた記録なし");
                    if (got == null) throw new InvalidOperationException($"{key} の取り遅れのあと、自動が進路を取っても「秒遅れて取れた」が出ていません");
                }
            }),
            new(9.5, "司令員が退勤する", async d => { await d.DispatcherOffAsync(); d.Log("司令員が退勤した"); })
        ])
    ];

    /// <summary>
    /// 自動運転列車 train が、駅 station（在線位置の駅名）に止まっているか、まだ着いていない。決まり「早発」が、その駅を出たのを見ていたら（発車時刻の前）失敗。
    /// 着く前（遅れている）は、記録に出すだけ。
    /// </summary>
    private static async Task StaysAtAsync(Driver d, string train, string station)
    {
        var (where, status) = await d.AiPlaceAsync(train) ?? throw new InvalidOperationException($"{train} が走っていません");
        if (d.DeparturesOf(train).FirstOrDefault(x => x.Station == station) is { Station: not null } left)
            throw new InvalidOperationException($"{train} が、発車時刻より前の {left.At} に{station}を出ました（いま: {where}）");
        if (d.Recall("stays").All(x => x.Station != status))
        {
            d.Remember("stays", train, status);
            d.Log($"{train}: {where}（{status}）");
        }
    }

    /// <summary>決まり「早発」が、自動運転列車 train が駅 station を出たのを見ていて、出たのを見た時刻（上の端）が発車時刻 dep（"hh:mm:ss"）より前でない。</summary>
    private static Task DepartedAfterAsync(Driver d, string train, string station, string dep)
    {
        var left = d.DeparturesOf(train).Where(x => x.Station == station).ToList();
        if (left.Count == 0) throw new InvalidOperationException($"{train} が{station}に止まって出たのを見ていません（見た駅: {string.Join("、", d.DeparturesOf(train).Select(x => x.Station))}）");
        Rules.TryParseTime(dep, out var depSec);
        d.Log($"{train} は{station}を {left[0].At} までに出た（発車時刻 {dep}）");
        // 時刻は、出たのを見た時刻の上の端（決まり「早発」と同じ。ロープレ時刻の文の秒の切り捨て分の2秒をゆとりに置く）
        if (left[0].Sec < depSec - 2) throw new InvalidOperationException($"{train} が{station}を、発車時刻 {dep} より前の {left[0].At} までに出ました");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 単線区間 a〜b の、いまの走行順（在線位置の画面の並び）で、first を second より先にした並び（ほかの列車の前後はそのまま。司令用管理画面で並べ替えて送るのと同じ）。
    /// どちらかがいなければ例外。
    /// </summary>
    private static async Task<List<string>> SwapInSectionAsync(Driver d, string a, string b, string first, string second)
    {
        var order = await d.SectionOrderAsync(a, b);
        int i = order.IndexOf(first), j = order.IndexOf(second);
        if (i < 0 || j < 0) throw new InvalidOperationException($"{a}〜{b} の走行順に {first}・{second} がいません: {string.Join(" ", order)}");
        if (i > j) (order[i], order[j]) = (order[j], order[i]);
        d.Log($"{a}〜{b} の走行順（いま）: {string.Join(" → ", await d.SectionOrderAsync(a, b))} → 入れる並び: {string.Join(" → ", order)}");
        return order;
    }

    /// <summary>
    /// 水越〜高見沢の走行順で、手の並びの 1918A が、出現前の列車より後ろに回っていない（1918A がもう区間にいなければ見ない）。
    /// 出現前の列車は、ダイヤの時刻が 1918A より遅い（1918A より早い列車は、もう出ている）ので、後ろに回るのは置き方の誤り
    /// </summary>
    private static async Task NotBehindPendingAsync(Driver d)
    {
        var list = await d.SectionTrainsAsync("TH63", "TH62");
        var i = list.FindIndex(x => x.Train == "1918A");
        if (i < 0) return;
        var ahead = list.Take(i).Where(x => x.Status.StartsWith("出現前", StringComparison.Ordinal)).Select(x => x.Train).ToList();
        if (ahead.Count > 0)
            throw new InvalidOperationException($"1918A が出現前の列車（{string.Join("・", ahead)}）の後ろに回っています: {string.Join(" → ", list.Select(x => x.Train))}");
    }

    /// <summary>進路を取る順番の表に、1873・1970 の「詰まり」が出ていれば覚えておく（場面の終わりで失敗にする）。</summary>
    private static async Task NoteJamAsync(Driver d)
    {
        var jams = (await d.QueueJamsAsync()).Where(j => j.Train is "1873" or "1970").ToList();
        if (jams.Count == 0 || d.Recall("jam").Count > 0) return;
        var text = string.Join("、", jams.Select(j => $"{j.Train}（{j.Jam}）"));
        d.Remember("jam", jams[0].Train, text);
        d.Log($"詰まりが出た: {text}");
    }

    /// <summary>抑止をかける・外す（kind: null は場内と出発の両方、"arrive" は場内だけ）。</summary>
    private static async Task HoldAsync(Driver d, string train, string station, bool hold, string? kind = null)
    {
        await d.PostAsync("route/hold", new { train, station, hold, kind });
        d.Log($"{train} を {station} で{(kind == "arrive" ? "場内" : "")}抑止{(hold ? "した" : "を外した")}（{await d.AiStatusAsync(train) ?? "走っていない"}）");
    }

    /// <summary>自動運転の列車の一覧の遅れ（記録用の文）。</summary>
    private static async Task<string> LateAsync(Driver d, string train) =>
        await d.AiTrainAsync(train) is { } t && t.GetProperty("lateMinutes") is { ValueKind: JsonValueKind.Number } m ? $"{m.GetInt32()}分" : "不明";

    /// <summary>進路の記録の「止まったユーザーの列車: 列番 は …待ちません」の行（なければ null）。</summary>
    private static string? StalledLine(Driver d, string train) =>
        d.RecordLines("routes").FirstOrDefault(l => l.Contains($"止まったユーザーの列車: {train} は") && l.Contains("待ちません"));

    /// <summary>
    /// 1382C の館浜の出発進路（進路の記録の「1382C 館浜 出発 進路→…」）を、手動進路の取消で取り消す（司令用管理画面の手動進路構成と同じ口）。
    /// 取り消すと、サーバーが館浜に出発抑止（出所「自動（手動進路の取消）」）を入れる。
    /// </summary>
    private static async Task CancelDepartureAsync(Driver d)
    {
        var line = d.RecordLines("routes").LastOrDefault(l => l.Contains(" 1382C 館浜 出発 "))
                   ?? throw new InvalidOperationException($"1382C の館浜の出発進路がまだ出ていません（{await d.StatusAtAsync("1382C", "TH76") ?? "館浜にいない"}）");
        var routes = line[(line.IndexOf(" 1382C 館浜 出発 ", StringComparison.Ordinal) + " 1382C 館浜 出発 ".Length)..].Split('→', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var interlock = await d.InterlockOfAsync("TH76") ?? throw new InvalidOperationException("館浜の連動装置が分かりません");
        foreach (var route in routes)
        {
            var (_, _, msg) = await d.TryPostAsync("route/manual-route", new { train = "1382C", interlock, route, set = false });
            d.Log($"手動進路の取消 {interlock} {route}: {msg}");
            if (msg.Contains("取り消します")) return;
        }
        throw new InvalidOperationException($"1382C の館浜の出発進路を取り消せませんでした（{line}）");
    }

    /// <summary>大道寺の出発順序を 1299C → 1103A にする（入換前の 1299C を、4番線の 1103A より先に）。</summary>
    private static async Task JamDaidojiOrderAsync(Driver d)
    {
        d.Log($"大道寺: 1103A {await TrackAtAsync(d, "1103A", "TH65")}・1299C {await TrackAtAsync(d, "1299C", "TH65")}");
        await d.PostAsync("route/order", new { station = "TH65", trains = new[] { "1299C", "1103A" } });
        d.Log($"大道寺の出発順序: {await d.FixedOrderAsync("TH65") ?? "（なし）"}");
    }

    /// <summary>列車がその駅をもう通った（列車別設定にその駅がない・列車がもういない）。まだならエラー。</summary>
    private static async Task PassedAsync(Driver d, string train, string station)
    {
        var where = await TrackAtAsync(d, train, station);
        if (where.EndsWith("番線") || where == "（番線なし）")
            throw new InvalidOperationException($"{train} がまだ {station} を出ていません（{where}・{await d.StatusAtAsync(train, station)}）");
        d.Log($"{train}: {station} {where}");
    }

    /// <summary>
    /// 人間卒業モード: 駅 station で、列車のいない進路をボタン1つ（op=take）で取り、進路ができる（盤の set に載る）ことを確かめてから、
    /// 取消（op=cancel）で発点てこが定位へ戻ることを確かめる。列車がいて取れない進路は取り消して次を試す。
    /// 1つでもできたら true。must のときは、どれもできなければ失敗にする
    /// </summary>
    private static async Task<bool> GraduateTakeAsync(Driver d, string station, string[] tries, bool must = true)
    {
        var data = await d.RelayStationAsync(station);
        var circuits = data.GetProperty("routes").EnumerateArray().ToDictionary(r => r.GetProperty("name").GetString() ?? "",
            r => r.GetProperty("circuits").EnumerateArray().Select(c => c.GetString() ?? "").ToList());
        foreach (var name in tries)
        {
            var st = await d.RelayStateAsync(station);
            var occ = st.GetProperty("occ").EnumerateArray().Select(c => c.GetString()).ToHashSet();
            if (circuits[name].Any(occ.Contains)) { d.Log($"{name}: 列車がいるので試さない"); continue; }
            var take = await d.RelayOpAsync(station, new { op = "take", id = name }, adminKey: false);
            if (!take.Ok) throw new InvalidOperationException($"人間卒業モードの中なのに、{station} の {name} のボタンが断られました: {take.Message}");
            var set = false;
            for (var i = 0; i < 30 && !set; i++)   // 転てつ器の転換（4秒ずつ）を待つ
            {
                await Task.Delay(500);
                set = (await d.RelayStateAsync(station)).GetProperty("set").EnumerateArray().Any(x => x.GetString() == name);
            }
            var cancel = await d.RelayOpAsync(station, new { op = "cancel", id = name }, adminKey: false);
            if (!cancel.Ok) throw new InvalidOperationException($"{name} の取消が断られました: {cancel.Message}");
            if (!set) { d.Log($"{name}: 15秒で進路ができなかった（列車・ほかの進路と競合）。次を試す"); continue; }
            var after = await d.RelayStateAsync(station);
            var pos = after.GetProperty("sig").EnumerateObject().Where(p => p.Value.GetString() != "N").Select(p => p.Name).ToList();
            if (pos.Count > 0) throw new InvalidOperationException($"{name} を取り消したのに、てこ {string.Join("・", pos)} が倒れたままです");
            d.Log($"{station} {name}: ボタン1つで進路ができ、取消でてこが定位へ戻った");
            return true;
        }
        if (must) throw new InvalidOperationException($"{station} で、ボタン1つで進路ができませんでした（試した進路: {string.Join("・", tries)}）");
        return false;
    }

    /// <summary>
    /// 人間卒業モードの切替中: 申請と許可がそろっても、自動進路構成が取った進路が残っている間は切替中で、ボタン（op=take）を断る。
    /// 切替中なら断ることを確かめ、自動の進路がなくなって動作中になるまで待つ（実際の時間で1分まで。8倍速ならロープレ時刻で8分）
    /// </summary>
    private static async Task GraduateSwitchAsync(Driver d, string station, string tryRoute)
    {
        var g = (await d.RelayStateAsync(station)).GetProperty("graduate");
        if (g.GetProperty("switching").GetBoolean())
        {
            var left = string.Join("・", g.GetProperty("left").EnumerateArray().Select(x => x.GetString()));
            var take = await d.RelayOpAsync(station, new { op = "take", id = tryRoute }, adminKey: false);
            if (take.Ok) throw new InvalidOperationException($"{station} は切替中（自動の進路 {left} が残っている）なのに、ボタンで進路が取れました");
            d.Log($"{station}: 切替中（自動の進路 {left} が残っている）。ボタンは断る（{take.Message}）");
        }
        else d.Log($"{station}: 自動の進路が残っていなかったので、すぐ動作中になった");
        for (var i = 0; i < 120; i++)
        {
            g = (await d.RelayStateAsync(station)).GetProperty("graduate");
            if (g.GetProperty("active").GetBoolean()) { if (i > 0) d.Log($"{station}: 自動の進路がなくなり、動作中になった（{i * 0.5:0.#}秒）"); return; }
            await Task.Delay(500);
        }
        throw new InvalidOperationException($"{station} が1分（実際の時間）たっても切替中のままです（残っている自動の進路: {string.Join("・", g.GetProperty("left").EnumerateArray().Select(x => x.GetString()))}）");
    }

    /// <summary>「来ない列車の自動の進路を解く」: 回1750（ユーザーの代わり）に送っている江ノ原信号場の進路が出るまで待つ（実際の時間で1分まで）。</summary>
    private static async Task<List<string>> StuckRoutesAsync(Driver d)
    {
        var il = await d.InterlockOfAsync("TH66S") ?? throw new InvalidOperationException("江ノ原信号場の連動装置がわかりません");
        for (var i = 0; i < 120; i++)
        {
            var routes = d.PlayerRoutes().Where(r => r.Interlocking == il).Select(r => r.RouteName).ToList();
            if (routes.Count > 0) return routes;
            await Task.Delay(500);
        }
        throw new InvalidOperationException($"回1750 に江ノ原信号場の進路が出ません（{await d.StatusAtAsync("回1750", "TH66S") ?? "江ノ原信号場を扱っていない"}）");
    }

    /// <summary>「来ない列車の自動の進路を解く」: 回1750 に送っている江ノ原信号場の進路がなくなり、記録に「自動の進路を解く」が出るまで待つ（実際の時間で30秒まで）。</summary>
    private static async Task WaitStuckReleasedAsync(Driver d, string what)
    {
        var il = await d.InterlockOfAsync("TH66S");
        for (var i = 0; i < 60; i++)
        {
            if (!d.PlayerRoutes().Any(r => r.Interlocking == il)) break;
            if (i == 59) throw new InvalidOperationException($"{what}: 回1750 は来ないのに、江ノ原信号場の進路（{string.Join("・", d.PlayerRoutes().Where(r => r.Interlocking == il).Select(r => r.RouteName))}）が解けません");
            await Task.Delay(500);
        }
        if (!d.RecordLines("incidents").Any(l => l.Contains("自動の進路を解く: 回1750 江ノ原信号場")))
            throw new InvalidOperationException($"{what}: 回1750 の江ノ原信号場の進路は消えたが、記録に「自動の進路を解く」が出ていません");
        d.Log($"{what}: 来ない 回1750 の江ノ原信号場の進路を解いた（{await d.StatusAtAsync("回1750", "TH66S") ?? "-"}）");
    }

    /// <summary>大道寺〜藤江の走行順を、今の並び（自動の順）から 1250 と 1206A を入れ替えたものにする（司令用管理画面で並べ替えて送るのと同じ）。</summary>
    private static async Task SwapDaidojiAsync(Driver d)
    {
        var order = await d.SectionOrderAsync("TH65", "TH64");
        int i = order.IndexOf("1250"), j = order.IndexOf("1206A");
        if (i < 0 || j < 0) throw new InvalidOperationException($"大道寺〜藤江の走行順に 1250・1206A がいません: {string.Join(" ", order)}");
        (order[i], order[j]) = (order[j], order[i]);
        await d.PostAsync("route/section-order", new { a = "TH65", b = "TH64", trains = order });
        d.Log($"大道寺〜藤江の走行順: {string.Join(" → ", order)}");
        await LogDaidojiAsync(d);
    }

    private static async Task LogDaidojiAsync(Driver d) =>
        d.Log($"大道寺: 1250 {await TrackAtAsync(d, "1250", "TH65")}・1206A {await TrackAtAsync(d, "1206A", "TH65")}");

    /// <summary>列車別設定のその駅の番線（記録用の文）。</summary>
    private static async Task<string> TrackAtAsync(Driver d, string train, string station) =>
        await d.StationsOfAsync(train) is not { } st ? "（走っていない）"
        : st.FirstOrDefault(s => s.Id == station) is not { } s ? "（もう通った）"
        : s.Track is { } t ? $"{t}番線" : "（番線なし）";

    /// <summary>これから着く駅（まだ進路を取っていない・番線を2つ以上選べる）の番線を、ほかの番線に変える。</summary>
    // 単線の駅で、対向列車（同じ2駅を逆の順に通る列車）が使う番線に変える
    private static async Task ChangeToOpposingTrackAsync(Driver d)
    {
        var all = await d.UpcomingAsync(minStations: 2);
        foreach (var (train, st) in all)
        {
            if (d.Recall("tracked").Any(x => x.Train == train)) continue;
            for (var i = 1; i < st.Count; i++)
            {
                var s = st[i];
                if (d.DoubleTrack.Contains(s.Id) || s.Locked || s.Track == null) continue;
                foreach (var (other, ost) in all)
                {
                    var oi = ost.FindIndex(x => x.Id == s.Id);
                    var prev = ost.FindIndex(x => x.Id == st[i - 1].Id);
                    // 対向列車: この駅のあとに、こちらの1つ手前の駅を通る。この駅までに着く駅が少ない（先に着きそうな）列車
                    if (other == train || oi < 0 || prev <= oi || oi > i) continue;
                    if (ost[oi].Track is not { } to || to == s.Track || !s.Options.Contains(to)) continue;
                    await d.PostAsync("route/track", new { train, station = s.Id, track = to });
                    d.Remember("tracked", train, s.Id);
                    d.Log($"{train} の {s.Name} を {s.Track}番線 → {to}番線（対向の {other} と同じ番線）");
                    return;
                }
            }
        }
        NoTarget(0, "対向列車と同じ番線に変えられる列車");
    }

    /// <summary>
    /// 場面の操作が相手の列車を1本も見つけられなかったら、場面の確かめの失敗にする（何も入れずに合格にしない）。
    /// 投げた例外は、結果・operations.txt・violations.txt に残る。
    /// </summary>
    /// <summary>
    /// 通告の発行待ち（/api/admin/dia-notice-waiting）が ok になるまで、実際の時間で max まで待つ（0.5秒ごと）。
    /// 待っても ok にならなければ、そのまま戻る（あとの確かめで、何が違うかを出して落ちる）。
    /// </summary>
    /// <summary>
    /// 自動運転列車あての運転通告券が、サーバーの自動の受領になっている（受領の一覧の auto・「自動運転列車（自動）」）。
    /// 見回りは2秒ごとなので、実際の時間で10秒まで待つ。人の受領は混ざらない（試験の列車はどれも自動運転列車）。
    /// </summary>
    private static async Task AutoReceiptAsync(Driver d, string number, string train)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            var list = await d.NoticeReceiptsAsync();
            var t = list.GetProperty("tickets").EnumerateArray().FirstOrDefault(x => x.GetProperty("number").GetString() == number);
            if (t.ValueKind == JsonValueKind.Object)
            {
                var rs = t.GetProperty("receipts").EnumerateArray().ToList();
                if (rs.Count > 0)
                {
                    if (rs.Count != 1 || !rs[0].GetProperty("auto").GetBoolean() || rs[0].GetProperty("name").GetString() != "自動運転列車（自動）")
                        throw new InvalidOperationException($"第{number}号（{train}）の受領が自動運転列車の自動の受領ではありません（{string.Join(" / ", rs.Select(r => r.GetProperty("name").GetString()))}）");
                    d.Log($"第{number}号（{train}）: 受領 {rs[0].GetProperty("gameTime").GetString()} 自動運転列車（自動）");
                    return;
                }
            }
            if (DateTime.UtcNow >= until) throw new InvalidOperationException($"自動運転列車 {train} あての第{number}号が、未受領のままです");
            await Task.Delay(500);
        }
    }

    private static async Task WaitNoticeAsync(Driver d, Func<(bool OnDuty, List<Driver.NoticeWaiting> Waiting), bool> ok, TimeSpan max)
    {
        var until = DateTime.UtcNow + max;
        var started = DateTime.UtcNow;
        while (true)
        {
            if (ok(await d.NoticeWaitingAsync()))
            {
                var waited = (DateTime.UtcNow - started).TotalSeconds;
                if (waited >= 1) d.Log($"通告の発行待ちがそろうまで、実際の時間で {waited:0.0}秒待った");
                return;
            }
            if (DateTime.UtcNow >= until) return;
            await Task.Delay(500);
        }
    }

    private static void NoTarget(int done, string what)
    {
        if (done == 0) throw new InvalidOperationException($"{what}が見つからず、操作を1つも入れられませんでした（場面が確かめたいことを確かめていません）");
    }

    private static async Task ChangeTracksAsync(Driver d, int count)
    {
        var n = 0;
        foreach (var (train, st) in await d.UpcomingAsync(minStations: 3))
        {
            if (d.Recall("tracked").Any(x => x.Train == train)) continue;
            // 通過の駅は選ばない（通過列車の番線を変えると待避線に入れることになり、追い越すはずの列車の後ろにつく。司令員が意図して入れるもの）。
            // 終着の駅（最後の駅）も選ばない（折り返した列車がその番線に残り、ダイヤでその番線に着く列車が入れなくなる。館浜の 1121A → 回1220A と 回1213A）
            var s = st.Skip(1).Take(st.Count - 2).FirstOrDefault(x => d.DoubleTrack.Contains(x.Id) && !x.Locked && x.StopType != "通過" && x.Track is { } t && x.Options.Any(o => o != t));
            if (s == null) continue;
            var to = s.Options.First(o => o != s.Track);
            await d.PostAsync("route/track", new { train, station = s.Id, track = to });
            d.Remember("tracked", train, s.Id);
            d.Log($"{train} の {s.Name} を {s.Track}番線 → {to}番線");
            if (++n >= count) break;
        }
        NoTarget(n, "番線を変えられる列車");
    }

    /// <summary>from 分から to 分まで、every 分ごとに同じ操作を入れる（待ちの様子を見続けるとき）。</summary>
    private static IEnumerable<Step> Every(double from, double to, double every, string text, Func<Driver, Task> f)
    {
        for (var at = from; at <= to + 1e-9; at += every) yield return new(Math.Round(at, 2), text, f);
    }

    /// <summary>ダイヤのない列車（ユーザーの代わり）が在線に出て、列車別設定にその駅がある。</summary>
    private static async Task NoDiaAppearedAsync(Driver d, string train, string station)
    {
        if (await d.AppearReasonAsync(train) is { } reason) throw new InvalidOperationException($"{train} が出現待ちのままです: {reason}");
        var st = await d.StatusAtAsync(train, station) ?? throw new InvalidOperationException($"{train} の列車別設定に {station} がありません");
        d.Log($"{train} は在線に出た（{station}: {st}）");
    }

    /// <summary>藤江〜大道寺の走行順で、first が second より先に入っている。</summary>
    private static async Task BeforeInFujieAsync(Driver d, string first, string second)
    {
        var order = await d.SectionOrderAsync("TH64", "TH65");
        d.Log($"藤江〜大道寺の走行順: {string.Join("・", order)}");
        var (a, b) = (order.IndexOf(first), order.IndexOf(second));
        if (a < 0 || b < 0 || b < a) throw new InvalidOperationException($"{first} が {second} より先に走行順に入っていません: {string.Join("・", order)}");
    }

    /// <summary>
    /// 「ユーザーの列車の折り返しを単線区間で待つ」: 2095C の藤江の状態（"wait"）と、ユーザーの代わりの大道寺の状態を覚える。
    /// 5272B に出発の進路が出るまで、2095C の藤江の出発が開いていたら失敗。renamed のあとは、5272B の大道寺の出発の進路が出たら（ゲームに送ったら）
    /// 覚えて（"departed"）運転画面を出て、次に見たときに残る継続乗務の在線を消す（"cleared"）
    /// </summary>
    private static async Task TurnbackWatchAsync(Driver d, bool renamed)
    {
        if (d.Recall("departed").Count > 0)
        {
            if (d.Recall("cleared").Count > 0) return;
            foreach (var id in await d.GhostIdsAsync("5272B"))
            {
                await d.PostAsync("continue/delete", new { id });
                d.Remember("cleared", "5272B", id);
                d.Log("5272B の継続乗務の在線を消した");
            }
            return;
        }
        foreach (var (train, station) in new[] { ("2095C", "TH64"), (renamed ? "5272B" : "5273", "TH65") })
            if (await d.StatusAtAsync(train, station) is { } st && d.Recall("wait").All(x => x.Train != train || x.Station != st))
            {
                d.Remember("wait", train, st);
                d.Log($"{train} の{(station == "TH64" ? "藤江" : "大道寺")}: {st}");
            }
        if (await d.StatusAtAsync("2095C", "TH64") is { } fujie && fujie.Contains("出発開通"))
            throw new InvalidOperationException($"5272B が大道寺を出る前に、2095C の藤江の出発が開いています（{fujie}）");
        // 出発の進路をゲームに送ったら（「出発要求中」。ユーザーの代わりのゲームは開通を返さないので「出発開通」にならないこともある）
        if (renamed && await d.StatusAtAsync("5272B", "TH65") is { } daidoji && (daidoji.Contains("出発開通") || daidoji.Contains("出発要求中")))
        {
            d.Remember("departed", "5272B", "TH65");
            d.LeavePlayer();
            d.Log($"5272B に大道寺の出発の進路が出た（{daidoji}）。運転画面を出た");
        }
    }

    /// <summary>ユーザーの代わりが出発要求ボタンを押す（クライアントと同じ口）。</summary>
    private static async Task NoDiaRequestAsync(Driver d)
    {
        var msg = await d.PlayerRequestDepartureAsync();
        d.Log($"出発要求: {msg}");
        if (!msg.Contains("出発進路を要求しました")) throw new InvalidOperationException($"出発要求が通りません: {msg}");
    }

    /// <summary>
    /// ダイヤのない列車 train（ユーザーの代わり）の駅 station の待ちを覚え（"wait"。同じ文は1回）、そこの出発の進路（departRoutes のどれか）が
    /// ゲームに来たら覚えて（"departed"）運転画面を出る。ダイヤ運転中は運転画面を出ても継続乗務の在線が残り（出発の進路もかかったまま）、
    /// ダイヤのない列番は自動運転の列車に引き継がれないので、次に見たときにその在線を消す（"cleared"。司令用管理画面の［消す］と同じ口）。
    /// 出発の進路が出るまでは、ダイヤの列車 diaTrains のその駅の状態・自動運転の今の状態に train が出ていれば覚える
    /// （"diaWaited"。ダイヤの列車がダイヤのない列車を待った）。ただし、train がいる番線に入れない待ち（「在線（train）」）は、物の上の待ちとして
    /// 別に覚える（"diaTrack"。止まったままの列車がいる番線には入れない。遅れにならないかは、終わりに駅を出た時刻で見る）。
    /// この先の駅の見込みの待ち（1線の駅で、追い越す前の「先行列車が先」など）は見ない。
    /// 出発の進路が出たあと、ダイヤの列車が物の上でその列車のうしろに待つのは、正しい動き（在線を消せば流れることを、終わりに確かめる）
    /// </summary>
    private static async Task WatchNoDiaAsync(Driver d, string train, string station, string stationName, string[] departRoutes, string[] diaTrains)
    {
        if (d.Recall("departed").Count > 0)
        {
            if (d.Recall("cleared").Count > 0) return;
            foreach (var id in await d.GhostIdsAsync(train))
            {
                await d.PostAsync("continue/delete", new { id });
                d.Remember("cleared", train, id);
                d.Log($"{train} の継続乗務の在線を消した");
            }
            return;
        }

        if (await d.StatusAtAsync(train, station) is { } st && d.Recall("wait").All(x => x.Station != st))
        {
            d.Remember("wait", train, st);
            d.Log($"{train} の{stationName}: {st}");
        }
        var routes = d.PlayerRoutes().Where(r => r.Interlocking.StartsWith(stationName, StringComparison.Ordinal) && departRoutes.Contains(r.RouteName)).ToList();
        if (routes.Count > 0)
        {
            d.Remember("departed", train, string.Join(" ", routes.Select(r => r.RouteName)));
            d.Log($"{train} に{stationName}の出発の進路 {string.Join(" ", routes.Select(r => r.RouteName))} が出た。運転画面を出る");
            d.LeavePlayer();
            return;
        }
        foreach (var dia in diaTrains)
        {
            var why = $"{station}: {await d.StatusAtAsync(dia, station)}／{await d.AiStatusAsync(dia)}";
            if (!why.Contains(train)) continue;
            var key = why.Replace($"在線（{train}）", "").Contains(train) ? "diaWaited" : "diaTrack";
            if (d.Recall(key).Any(x => x.Train == dia)) continue;
            d.Remember(key, dia, why);
            d.Log($"{dia} が {train} を待っている{(key == "diaTrack" ? "（番線にいるので入れない）" : "")}: {why}");
        }
    }

    /// <summary>
    /// ダイヤのない列車がいても、ダイヤの列車が駅を出る時刻の余裕（秒）。駅を出た時刻は、駅の出口の回路に先頭が入った時刻（在線の記録）で見て、
    /// ダイヤのその駅の時刻と比べる。ダイヤのない列車を出さない同じ時間帯（ダイヤどおり）でも、出口の回路に入るのはダイヤの時刻の
    /// 25〜42秒あと（駅を抜ける間と、自動運転の走りのずれ。2026-12-01 に測った: 津崎 1320A +42・1360 +34・1384C +25、藤江 1050 +28・1065 +25）。
    /// 90秒なら、もともとのずれに50秒ほどの余裕があり、ダイヤのない列車のせいで1分近く遅れたら落ちる。
    /// （自動運転の列車の一覧の遅れの分は、分に丸めた値で、もともと1分と出る列車があるので使わない）
    /// </summary>
    private const int NoDiaExitMarginSeconds = 90;

    /// <summary>
    /// ダイヤのない列車に出発の進路が出て、ダイヤの列車はどれもその列車を順序・単線の判断で待たずに、その駅を通った。
    /// exits: ダイヤの列車ごとの、駅の出口の回路と、ダイヤのその駅の時刻（発・通過）。出口の回路に入った時刻が、ダイヤの時刻＋<see cref="NoDiaExitMarginSeconds"/> 以内
    /// </summary>
    private static async Task NoDiaDoneAsync(Driver d, string train, string station, (string Train, string Exit, string Dia)[] exits)
    {
        if (d.Recall("departed").Count == 0)
            throw new InvalidOperationException($"{train} に {station} の出発の進路が出ません（いまの待ち: {await d.StatusAtAsync(train, station) ?? "なし"}・見た待ち: {string.Join("／", d.Recall("wait").Select(x => x.Station))}）");
        if (d.Recall("diaWaited") is { Count: > 0 } waited)
            throw new InvalidOperationException($"ダイヤの列車が {train} を待ちました: {string.Join("／", waited.Select(x => $"{x.Train}: {x.Station}"))}");
        var occupancy = d.RecordLines("occupancy");
        foreach (var (t, exit, dia) in exits)
        {
            await PassedAsync(d, t, station);
            // 在線の記録の行: 「日付 時刻 ロープレ時刻 列番（にぎやかし） 回路 回路 …」
            var line = occupancy.Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(p => p.Length > 4 && (p[3] == t || p[3].StartsWith(t + "（", StringComparison.Ordinal)) && p.Skip(4).Contains(exit))
                ?? throw new InvalidOperationException($"{t} が {exit} に入った記録がありません");
            var late = (int)(TimeSpan.Parse(line[2]) - TimeSpan.Parse(dia)).TotalSeconds;
            d.Log($"{t}: {exit} に {line[2]} に入った（ダイヤ {dia} の {late:+0;-0}秒）");
            if (late > NoDiaExitMarginSeconds)
                throw new InvalidOperationException($"{t} が {station} を出るのが、ダイヤより {late}秒遅れました（{NoDiaExitMarginSeconds}秒まで）");
        }
    }
}

/// <summary>場面の途中で入れる操作。At は、始めてからのロープレ時刻の分。</summary>
public sealed record Step(double At, string Text, Func<Driver, Task> Do);

/// <summary>列車別設定の1駅ぶん（/routes の stations）。</summary>
public sealed record StationInfo(string Id, string Name, string StopType, int? Track, List<int> Options, bool Locked);

/// <summary>場面の操作から使う道具（司令用管理画面と同じ API を呼ぶ）。</summary>
/// <param name="onPost">試験が入れた操作（API の道と中身）を知らせる先。決まり「司令員の出勤中」が、試験の操作を数えないために使う</param>
/// <param name="readLog">サーバーの記録のファイルを読む（"routes"＝進路の記録、"incidents"＝出来事の記録。走っている途中のもの）</param>
/// <param name="departures">決まり「早発」が見た、自動運転列車が駅を出たもの（列番・駅名・ロープレ時刻の文・通しの秒）</param>
public sealed class Driver(HttpClient http, string url, Action<string> log, IReadOnlySet<string> doubleTrack, Action<string, JsonElement>? onPost = null,
    Func<string, string>? readLog = null, Func<IReadOnlyList<(string Train, string Station, string At, double Sec)>>? departures = null) : IAsyncDisposable
{
    /// <summary>試験のサーバーのアドレス。</summary>
    public string Url => url;

    private FakePlayer? _player;
    private string? _dispatcherToken;
    private string? _dispatcherId;

    /// <summary>決まり「早発」が見た、その列車が駅を出たもの（駅名・ロープレ時刻の文・通しの秒）。</summary>
    public List<(string Station, string At, double Sec)> DeparturesOf(string train) =>
        (departures?.Invoke() ?? []).Where(x => x.Train == train).Select(x => (x.Station, x.At, x.Sec)).ToList();

    /// <summary>
    /// 自動運転の列車の一覧の場所と状態（場所は「新野崎」「新野崎・新野崎〜浜園」など）。走っていなければ null。
    /// 終着でダイヤの次の列番を続けて走る列車（一覧では「895C → 回1095」）も、続けて走っている列番で探す。
    /// </summary>
    public async Task<(string Where, string Status)?> AiPlaceAsync(string train)
    {
        var ai = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/ai-trains");
        foreach (var t in ai.GetProperty("trains").EnumerateArray())
            if (Rules.ShownTrain(t.GetProperty("train").GetString() ?? "") == train)
                return (t.GetProperty("where").GetString() ?? "", t.GetProperty("status").GetString() ?? "");
        return null;
    }

    /// <summary>自動運転の列車の一覧の場所。走っていなければ null（<see cref="AiPlaceAsync"/>）。</summary>
    public async Task<string?> AiWhereAsync(string train) => (await AiPlaceAsync(train))?.Where;

    /// <summary>
    /// 信号制御盤の操作（/api/relay/駅/op）を、司令員のログインの合い札で送る（先に <see cref="DispatcherOnAsync"/> で作っておく）。
    /// adminKey が false なら管理キーを付けない（試験の HttpClient はふだん管理キーを付けているので、別の HttpClient で送る）。返ってきた ok と文。
    /// </summary>
    public async Task<(bool Ok, string Message)> RelayOpAsync(string station, object body, bool adminKey)
    {
        using var plain = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/relay/{station}/op") { Content = JsonContent.Create(body) };
        req.Headers.Add("X-Crew-Token", _dispatcherToken ?? "");
        var res = await (adminKey ? http : plain).SendAsync(req);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        return (json.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True, json.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "");
    }

    /// <summary>
    /// 試験の中で作った人（DispatcherOnAsync）を、信号扱いでその駅に出勤・退勤させる（出勤の画面と同じ口。先に GiveRelayKeyRoleAsync で役職を振る）。
    /// 司令員がいなければ、これが駅扱いの開放の申請になる（StationRelease）。
    /// </summary>
    public async Task RelayAttendAsync(string station, bool on)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/tid/crew/role-attend") { Content = JsonContent.Create(new { role = "信号扱い", on, station }) };
        req.Headers.Add("X-Crew-Token", _dispatcherToken ?? "");
        var res = await http.SendAsync(req);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"信号扱いの{(on ? "出勤" : "退勤")}が {(int)res.StatusCode} を返しました: {MessageOf(await res.Content.ReadAsStringAsync())}");
    }

    /// <summary>司令用管理画面の駅の扱いの欄（/api/admin/diagram の stationModes）の、その駅の1行。</summary>
    public async Task<JsonElement> StationModeRowAsync(string station) =>
        (await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/diagram")).GetProperty("stationModes").EnumerateArray()
            .First(s => s.GetProperty("id").GetString() == station);

    /// <summary>駅扱いの開放の様子（"pending"・"auto"・null）。</summary>
    public async Task<string?> ReleaseStateAsync(string station) =>
        (await StationModeRowAsync(station)).GetProperty("release") is { ValueKind: JsonValueKind.String } r ? r.GetString() : null;

    /// <summary>人間卒業モードの画面が読む、区間の開放の様子（/api/relay/graduate/区間/release）。</summary>
    public Task<JsonElement> GraduateReleaseAsync(string section) => http.GetFromJsonAsync<JsonElement>($"{url}/api/relay/graduate/{section}/release");

    /// <summary>cond が成り立つまで、実際の時間で最大 seconds 秒待つ（1秒ごとに見る）。成り立てば true。</summary>
    public static async Task<bool> WaitUntilAsync(Func<Task<bool>> cond, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            if (await cond()) return true;
            await Task.Delay(1000);
        }
        return await cond();
    }

    /// <summary>運転整理の記録の明細1つ（/api/admin/dia-changes。Op は記録の1件の番号、Operation は操作の名前 "route/hold" など）。</summary>
    public sealed record DiaChange(long Op, string? Operation, string Kind, string Action, string? Train, string? Station, string? Scheduled,
        string? Before, string? After, string SourceKind, string SourceLabel, long? BeforeOp, string Text);

    /// <summary>通告の下書き（Key は "train 列番" など）と、その明細。</summary>
    public sealed record NoticeDraft(long Id, string Key, List<(string Kind, string? Station, string? Before, string? After, string Text)> Items);

    /// <summary>通告の下書き（/api/admin/dia-notice-drafts）。まとめているものと、出せるもの。</summary>
    public async Task<(List<NoticeDraft> Pending, List<NoticeDraft> Ready)> NoticeDraftsAsync()
    {
        var json = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/dia-notice-drafts");
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        List<NoticeDraft> Read(string name) => json.GetProperty(name).EnumerateArray().Select(r => new NoticeDraft(
            r.TryGetProperty("id", out var id) ? id.GetInt64() : 0, S(r, "key") ?? "",
            r.GetProperty("items").EnumerateArray().Select(i => (S(i, "kind") ?? "", S(i, "station"), S(i, "before"), S(i, "after"), S(i, "text") ?? "")).ToList())).ToList();
        return (Read("pending"), Read("ready"));
    }

    /// <summary>通告の発行待ち（/api/admin/dia-notice-waiting。D6）。OnDuty は司令員が出勤中か、Lines は運転通告券の行の見本。</summary>
    public sealed record NoticeWaiting(long Id, string Key, string? Train, List<string> Lines);

    public async Task<(bool OnDuty, List<NoticeWaiting> Waiting)> NoticeWaitingAsync()
    {
        var json = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/dia-notice-waiting");
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return (json.GetProperty("onDuty").GetBoolean(), json.GetProperty("waiting").EnumerateArray().Select(w => new NoticeWaiting(
            w.GetProperty("id").GetInt64(), S(w, "key") ?? "", S(w, "train"),
            w.GetProperty("lines").EnumerateArray().Select(l => S(l, "text") ?? "").ToList())).ToList());
    }

    /// <summary>発行した通告の1つ（/api/admin/dia-notices）。Ticket は運転通告券の行、Letters は運転通告書（駅ID → 欄と行）。</summary>
    public sealed record Notice(string Number, string Kind, string? Train, bool Cancelled, string? CancelledBy, List<string> Cancels, List<string> Ticket,
        Dictionary<string, List<(string Field, string Text)>> Letters);

    /// <summary>運転通告券の受領の一覧（/api/admin/dia-notice-receipts。今の運転日）。</summary>
    public Task<JsonElement> NoticeReceiptsAsync() => http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/dia-notice-receipts");

    /// <summary>発行した通告（通告のある運転日を全部。通し番の順）。</summary>
    public async Task<List<Notice>> NoticesAsync()
    {
        var first = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/dia-notices");
        var list = new List<Notice>();
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        foreach (var day in first.GetProperty("days").EnumerateArray().Select(x => x.GetString() ?? "").OrderBy(x => x, StringComparer.Ordinal))
        {
            var json = day == S(first, "day") ? first : await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/dia-notices?day={day}");
            foreach (var n in json.GetProperty("notices").EnumerateArray())
            {
                var ticket = n.GetProperty("ticket") is { ValueKind: JsonValueKind.Object } t
                    ? t.GetProperty("lines").EnumerateArray().Select(l => S(l, "text") ?? "").ToList() : new List<string>();
                var letters = n.GetProperty("letters").EnumerateArray().ToDictionary(l => S(l, "station") ?? "",
                    l => l.GetProperty("lines").EnumerateArray().Select(x => (S(x, "field") ?? "", S(x, "text") ?? "")).ToList());
                list.Add(new Notice(S(n, "number") ?? "", S(n, "kind") ?? "", S(n, "train"), n.GetProperty("cancelled").GetBoolean(), S(n, "cancelledBy"),
                    n.GetProperty("cancels").EnumerateArray().Select(x => x.GetString() ?? "").ToList(), ticket, letters));
            }
        }
        return list;
    }

    /// <summary>運転整理の記録の明細（記録のある運転日を全部。古い順）。</summary>
    public async Task<List<DiaChange>> DiaChangesAsync()
    {
        var first = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/dia-changes");
        var list = new List<DiaChange>();
        static string? S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        foreach (var day in first.GetProperty("days").EnumerateArray().Select(x => x.GetString() ?? "").OrderBy(x => x, StringComparer.Ordinal))
        {
            var json = day == S(first, "day") ? first : await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/dia-changes?day={day}");
            foreach (var op in json.GetProperty("ops").EnumerateArray())
                foreach (var i in op.GetProperty("items").EnumerateArray())
                {
                    var src = i.GetProperty("source");
                    list.Add(new DiaChange(op.GetProperty("id").GetInt64(), S(op, "operation"), S(i, "kind")!, S(i, "action")!, S(i, "train"), S(i, "station"),
                        S(i, "scheduled"), S(i, "before"), S(i, "after"), S(src, "kind")!, S(src, "label")!,
                        i.TryGetProperty("beforeOp", out var b) && b.ValueKind == JsonValueKind.Number ? b.GetInt64() : null, S(i, "text") ?? ""));
                }
        }
        return list.OrderBy(c => c.Op).ToList();
    }

    /// <summary>
    /// 駅を盤で扱う（駅扱いにして、信号制御盤の解放の鍵を R）・やめる（鍵を N に戻して抜き、列車扱いに戻す。N へは画面と同じく turn L）。
    /// 先に <see cref="DispatcherOnAsync"/> で司令員を作っておく。鍵を扱えるよう、その人に役職「信号扱い」を振る。
    /// </summary>
    public async Task PanelControlAsync(string station, bool on)
    {
        if (_dispatcherId == null) throw new InvalidOperationException("先に司令員を出勤させてください");
        await PostAsync("crew/roles", new { id = _dispatcherId, role = "信号扱い", on = true });
        if (on) await PostAsync("route/station-mode", new { station, mode = "local" });
        foreach (var (id, dir) in on ? new[] { ("insert", "R"), ("turn", "R") } : new[] { ("turn", "L"), ("remove", "R") })
        {
            var (ok, message) = await RelayOpAsync(station, new { op = "key", id, dir }, adminKey: true);
            if (!ok) throw new InvalidOperationException($"{station} の解放の鍵（{id} {dir}）が断られました: {message}");
        }
        if (!on) await PostAsync("route/station-mode", new { station, mode = "train" });
    }

    /// <summary>進路の記録（司令用管理画面の「在線の記録」と同じ口。新しい順）。</summary>
    public async Task<List<string>> RouteLogAsync() =>
        (await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/route/log")).GetProperty("lines").EnumerateArray().Select(l => l.GetString() ?? "").ToList();

    /// <summary>
    /// 後運用（時刻表の計画の線 /api/admin/diagram/plan の turn。後運用の差し替え・途中折返しを入れたもの）。列番 → 後運用の列番（なければ null）。
    /// </summary>
    public async Task<Dictionary<string, string?>> TurnsAsync()
    {
        var plan = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/diagram/plan");
        return plan.GetProperty("trains").EnumerateArray().GroupBy(t => t.GetProperty("train").GetString() ?? "")
            .ToDictionary(g => g.Key, g => g.First().TryGetProperty("turn", out var tu) && tu.ValueKind == JsonValueKind.Object ? tu.GetProperty("number").GetString() : null);
    }

    /// <summary>
    /// 特発臨を立てる（司令用管理画面の「特発臨」の欄と同じ口）。先にスジの案（rinji/draft）を引き、その駅・時刻のまま立てる（rinji）。
    /// request は TokuhatsuRinji.Request と同じ形（train・station・number・type・dest・dep・linkTurn・depot）。立てた特発臨の駅の並び（記録用の文）を返す。
    /// </summary>
    /// lastTrack は終点の番線（司令員が表で入れるのと同じ。省くと案のまま）。
    public async Task<string> TokuhatsuAsync(Dictionary<string, object?> request, int? lastTrack = null)
    {
        var res = await http.PostAsJsonAsync($"{url}/api/admin/rinji/draft", request);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"特発臨のスジの案を引けません: {MessageOf(text)}");
        using var plan = JsonDocument.Parse(text);
        var stops = plan.RootElement.GetProperty("stops").EnumerateArray().Select(s => new
        {
            st = s.GetProperty("st").GetString(), stop = s.GetProperty("stop").GetString(),
            arr = s.GetProperty("arr").ValueKind == JsonValueKind.String ? s.GetProperty("arr").GetString() : null,
            dep = s.GetProperty("dep").ValueKind == JsonValueKind.String ? s.GetProperty("dep").GetString() : null,
            track = s.GetProperty("track").ValueKind == JsonValueKind.Number ? s.GetProperty("track").GetInt32() : (int?)null
        }).ToList();
        if (lastTrack != null) stops[^1] = stops[^1] with { track = lastTrack };
        var create = new Dictionary<string, object?>(request) { ["stops"] = stops };
        await PostAsync("rinji", create);
        return string.Join(" → ", stops.Where(s => s.stop != "通").Select(s => $"{s.st} {s.dep ?? s.arr}"));
    }

    /// <summary>試験の中で作った人（DispatcherOnAsync）に、役職「信号扱い」を振る（信号制御盤の解放の鍵を扱える）。</summary>
    public Task GiveRelayKeyRoleAsync() => PostAsync("crew/roles", new { id = _dispatcherId ?? throw new InvalidOperationException("先に DispatcherOnAsync で人を作ってください"), role = "信号扱い", on = true });

    /// <summary>駅の扱い（司令用管理画面の駅の扱いの欄。train・central・local）。</summary>
    public async Task<string> StationModeAsync(string station) =>
        (await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/routes")).GetProperty("stations").EnumerateArray()
            .First(s => s.GetProperty("id").GetString() == station).GetProperty("mode").GetString() ?? "train";

    /// <summary>
    /// 信号制御盤の FAX に届く運転通告書（/api/relay/駅/fax）。番号 → (取消か, 欄と行)。信号制御盤のない駅（盤の画面が relaypanel.html でない駅）は null。
    /// </summary>
    public async Task<Dictionary<string, (bool Cancelled, List<(string Field, string Text)> Lines)>?> RelayFaxAsync(string station)
    {
        var res = await http.GetAsync($"{url}/api/relay/{station}/fax");
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("faxes").EnumerateArray().ToDictionary(f => f.GetProperty("number").GetString() ?? "",
            f => (f.GetProperty("cancelled").GetBoolean(), f.GetProperty("fields").EnumerateArray()
                .SelectMany(x => x.GetProperty("lines").EnumerateArray().Select(l => (x.GetProperty("field").GetString() ?? "", l.GetString() ?? ""))).ToList()));
    }

    /// <summary>信号制御盤の状態（/api/relay/駅/state の state。画面に配るのと同じ形）。</summary>
    public async Task<JsonElement> RelayStateAsync(string station) =>
        (await http.GetFromJsonAsync<JsonElement>($"{url}/api/relay/{station}/state")).GetProperty("state");

    /// <summary>信号制御盤の駅のデータ（進路・てこ）。</summary>
    public Task<JsonElement> RelayStationAsync(string station) => http.GetFromJsonAsync<JsonElement>($"{url}/api/relay/{station}/station");

    /// <summary>駅が自動の進路から切り離されているか（盤で扱っている・人間卒業モード。/api/admin/routes の panel）。</summary>
    public async Task<bool> PanelControlledAsync(string station) =>
        (await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/routes")).GetProperty("stations").EnumerateArray()
            .Any(s => s.GetProperty("id").GetString() == station && s.GetProperty("panel").GetBoolean());

    /// <summary>信号制御盤のある駅のうち、盤のデータがある最初の駅と、その駅の最初の進路の回路（試験用の在線置きの相手）。</summary>
    public async Task<(string Station, string Circuit)> RelayCircuitAsync()
    {
        var stations = await http.GetFromJsonAsync<JsonElement>($"{url}/api/relay/stations");
        foreach (var s in stations.EnumerateArray().Where(s => s.GetProperty("ready").GetBoolean()))
        {
            var id = s.GetProperty("id").GetString() ?? "";
            var data = await http.GetFromJsonAsync<JsonElement>($"{url}/api/relay/{id}/station");
            if (!data.TryGetProperty("routes", out var routes)) continue;
            foreach (var r in routes.EnumerateArray())
                if (r.TryGetProperty("circuits", out var c) && c.GetArrayLength() > 0) return (id, c[0].GetString() ?? "");
        }
        throw new InvalidOperationException("信号制御盤の盤のデータのある駅が見つかりません");
    }

    /// <summary>
    /// 司令員を1人出勤させる（タブレット・乗務メニューの「出勤」と同じ口）。試験の中で乗務員を作り、役職「司令員」を振って、ログインして出勤する。
    /// 自動退勤は、出勤・最後の操作から実際の時間で30分（8倍速ならロープレ時刻で4時間）なので、場面の中では起きない。
    /// </summary>
    public async Task DispatcherOnAsync()
    {
        if (_dispatcherToken == null)
        {
            var created = await (await http.PostAsJsonAsync($"{url}/api/admin/crew/users", new { name = "試験の司令員", joinYear = 2020, depot = "道列" }))
                .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            var id = created.GetProperty("id").GetString();
            _dispatcherId = id;
            await PostAsync("crew/roles", new { id, role = "司令員", on = true });
            _dispatcherId = id;
            // 試験のサーバーは合言葉なし（appsettings の Password が空）なので、画面からのログインと同じ本物の合い札になる
            var login = await (await http.PostAsJsonAsync($"{url}/api/tid/login", new { id, password = created.GetProperty("password").GetString() }))
                .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            _dispatcherToken = login.GetProperty("token").GetString();
        }
        await RoleAttendAsync(true);
    }

    /// <summary>
    /// 乗務員を1人作って役職を振り、ログインの合い札を返す（出勤はしない）。運転課の画面・司令用管理画面の口を、その人の合い札で呼ぶのに使う。
    /// </summary>
    public async Task<string> CrewTokenAsync(string name, params string[] roles)
    {
        var created = await (await http.PostAsJsonAsync($"{url}/api/admin/crew/users", new { name, joinYear = 2020, depot = "道列" }))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString();
        foreach (var role in roles) await PostAsync("crew/roles", new { id, role, on = true });
        var login = await (await http.PostAsJsonAsync($"{url}/api/tid/login", new { id, password = created.GetProperty("password").GetString() }))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        return login.GetProperty("token").GetString()!;
    }

    /// <summary>試験の通信にいつも付く管理キーを付けずに、ログインの合い札だけで口を呼ぶ（管理キーでも通る /api/crewadmin を、役職だけで確かめるため）。</summary>
    private static readonly HttpClient bareHttp = new();
    public async Task<JsonElement> CrewOnlyCallAsync(string token, HttpMethod method, string path, object? body)
    {
        using var req = new HttpRequestMessage(method, $"{url}{path}");
        if (body != null) req.Content = JsonContent.Create(body);
        req.Headers.Add("X-Crew-Token", token);
        var res = await bareHttp.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"{path} が {(int)res.StatusCode} を返しました: {MessageOf(text)}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>ログインの合い札を付けて口を呼ぶ（path は /api から）。うまくいかなければ例外（返ってきた文つき）。</summary>
    public async Task<JsonElement> CrewCallAsync(string token, HttpMethod method, string path, object? body)
    {
        using var req = new HttpRequestMessage(method, $"{url}{path}");
        if (body != null) req.Content = JsonContent.Create(body);
        req.Headers.Add("X-Crew-Token", token);
        var res = await http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"{path} が {(int)res.StatusCode} を返しました: {MessageOf(text)}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>司令員が出勤しているか（出勤者の欄と同じ口。サーバーが自動退勤させていれば false）。</summary>
    public async Task<bool> DispatcherOnDutyAsync() =>
        Rules.DispatcherCount(await http.GetFromJsonAsync<JsonElement>($"{url}/api/tid/crew/role-attendance")) > 0;

    /// <summary>出勤させた司令員を退勤させる（出勤者の欄の［退勤］と同じ口）。</summary>
    public Task DispatcherOffAsync() => RoleAttendAsync(false);

    private async Task RoleAttendAsync(bool on)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/tid/crew/role-attend") { Content = JsonContent.Create(new { role = "司令員", on }) };
        req.Headers.Add("X-Crew-Token", _dispatcherToken ?? "");
        var res = await http.SendAsync(req);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"司令員の{(on ? "出勤" : "退勤")}が {(int)res.StatusCode} を返しました: {await res.Content.ReadAsStringAsync()}");
    }

    /// <summary>ゲームをつないだ列車の代わりを1本出す（乗務員を作ってログインし、クライアントと同じハブに、その回路に止まっていると報告し続ける）。</summary>
    public async Task JoinPlayerAsync(string train, List<string> circuits, bool inGame = true)
    {
        var created = await (await http.PostAsJsonAsync($"{url}/api/admin/crew/users", new { name = "試験の運転士", joinYear = 2020, depot = "道列" }))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var login = await (await http.PostAsJsonAsync($"{url}/api/tid/login",
                new { id = created.GetProperty("id").GetString(), password = created.GetProperty("password").GetString(), client = true }))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        _player = await FakePlayer.StartAsync(url, login.GetProperty("token").GetString() ?? "", train, circuits, inGame);
    }

    /// <summary>ユーザーの代わりのゲームに、サーバーが今送っている進路。</summary>
    public List<RouteCommand> PlayerRoutes() => _player?.Routes ?? new();

    /// <summary>ユーザーの代わりのクライアントに出ている列車番号確認の本文（なければ null）。</summary>
    public string? PlayerNumberCheck() => _player?.NumberCheck;

    /// <summary>列番を確定しただけのユーザーの代わりが、その回路で運転画面に入る。</summary>
    public void EnterPlayer(List<string> circuits) => _player?.Enter(circuits);

    /// <summary>その列番の自動運転の列車の状態（走っていなければ null）。</summary>
    public async Task<string?> AiStatusAsync(string train)
    {
        var ai = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/ai-trains");
        return ai.GetProperty("trains").EnumerateArray().Where(t => t.GetProperty("train").GetString() == train)
            .Select(t => t.GetProperty("status").GetString()).FirstOrDefault();
    }

    /// <summary>ゲームをつないだ列車の代わりが、運転画面を出る（つながったまま）。</summary>
    public void LeavePlayer() => _player?.Leave();

    /// <summary>ユーザーの代わりが出発要求ボタンを押す。サーバーが返した文。</summary>
    public Task<string> PlayerRequestDepartureAsync() =>
        _player?.RequestDepartureAsync() ?? throw new InvalidOperationException("ユーザーの代わりがいません");

    /// <summary>その列番で残している継続乗務の在線の ID（ダイヤグラムの continues）。</summary>
    public async Task<List<string>> GhostIdsAsync(string train)
    {
        var dia = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/diagram");
        return dia.GetProperty("continues").EnumerateArray().Where(c => c.GetProperty("train").GetString() == train)
            .Select(c => c.GetProperty("id").GetString() ?? "").ToList();
    }

    /// <summary>ユーザーの代わりの列番を変えて、その回路に出る。</summary>
    public void RenamePlayer(string train, List<string> circuits) => _player?.Rename(train, circuits);

    /// <summary>ユーザーの代わりが、列番はそのままで、その回路をその速さ（km/h）で走っていると報告する（0 で止まる）。</summary>
    public void DrivePlayer(List<string> circuits, float speed) => _player?.Drive(circuits, speed);

    /// <summary>その列番の出現待ちの理由（出現待ちでなければ null）。</summary>
    public async Task<string?> AppearReasonAsync(string train)
    {
        var dia = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/diagram");
        return dia.GetProperty("appear").EnumerateArray().Where(a => a.GetProperty("train").GetString() == train)
            .Select(a => a.GetProperty("reason").GetString()).FirstOrDefault();
    }

    /// <summary>その列車のまだ扱いを終えていない駅（列車別設定と同じもの）。その列車がいなければ null。</summary>
    public async Task<List<StationInfo>?> StationsOfAsync(string train) =>
        (await UpcomingAsync(minStations: 0)).Where(t => t.Train == train).Select(t => t.Stations).FirstOrDefault();

    /// <summary>列車別設定のその駅の状態（「出発開通／場内開通」など）。その列車がいない・その駅をもう扱い終えたなら null。</summary>
    public async Task<string?> StatusAtAsync(string train, string stationId)
    {
        var routes = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/routes");
        foreach (var t in routes.GetProperty("trains").EnumerateArray().Where(t => t.GetProperty("train").GetString() == train))
        foreach (var s in t.GetProperty("stations").EnumerateArray().Where(s => s.GetProperty("stationId").GetString() == stationId))
            return s.GetProperty("status").GetString();
        return null;
    }

    /// <summary>在線位置の画面の、単線区間 a〜b の走行順（列番の並び）。</summary>
    public async Task<List<string>> SectionOrderAsync(string a, string b)
    {
        var state = await http.GetFromJsonAsync<JsonElement>($"{url}/api/tid/state");
        var sec = state.GetProperty("sections").EnumerateArray()
            .FirstOrDefault(s => s.GetProperty("a").GetString() == a && s.GetProperty("b").GetString() == b
                                 || s.GetProperty("a").GetString() == b && s.GetProperty("b").GetString() == a);
        return sec.ValueKind == JsonValueKind.Undefined ? new()
            : sec.GetProperty("trains").EnumerateArray().Select(t => t.GetProperty("train").GetString() ?? "").ToList();
    }

    /// <summary>在線位置の画面の、単線区間 a〜b の走行順（列番と状態。出現前の列車は状態が「出現前」で始まる）。</summary>
    public async Task<List<(string Train, string Status)>> SectionTrainsAsync(string a, string b)
    {
        var state = await http.GetFromJsonAsync<JsonElement>($"{url}/api/tid/state");
        var sec = state.GetProperty("sections").EnumerateArray()
            .FirstOrDefault(s => s.GetProperty("a").GetString() == a && s.GetProperty("b").GetString() == b
                                 || s.GetProperty("a").GetString() == b && s.GetProperty("b").GetString() == a);
        return sec.ValueKind == JsonValueKind.Undefined ? new()
            : sec.GetProperty("trains").EnumerateArray()
                .Select(t => (t.GetProperty("train").GetString() ?? "", t.GetProperty("status").GetString() ?? "")).ToList();
    }

    /// <summary>在線位置の画面で、その駅に手で決めた出発順序が出ていれば、その並び（「下り: …」の形）。出ていなければ null。</summary>
    public async Task<string?> FixedOrderAsync(string stationId)
    {
        var state = await http.GetFromJsonAsync<JsonElement>($"{url}/api/tid/state");
        var st = state.GetProperty("orders").EnumerateArray().FirstOrDefault(o => o.GetProperty("station").GetString() == stationId);
        if (st.ValueKind == JsonValueKind.Undefined || !st.GetProperty("fixedOrder").GetBoolean()) return null;
        return string.Join("、", st.GetProperty("trains").EnumerateArray().Where(t => t.GetProperty("index").GetInt32() >= 0)
            .GroupBy(t => t.GetProperty("direction").GetString())
            .Select(g => $"{g.Key}: {string.Join(" ", g.OrderBy(t => t.GetProperty("index").GetInt32()).Select(t => t.GetProperty("train").GetString()))}"));
    }

    /// <summary>進路を取る順番の表で「詰まり」（互いに待つ輪）が出ている列車と、その輪（列車ごとに1つ）。</summary>
    public async Task<List<(string Train, string Jam)>> QueueJamsAsync() =>
        (await QueueJamWaitsAsync()).Select(x => (x.Train, x.Jam)).Distinct().ToList();

    /// <summary>進路を取る順番の表で「詰まり」が出ている待ち（列車・輪・待ちの理由）。</summary>
    public async Task<List<(string Train, string Jam, string Wait)>> QueueJamWaitsAsync()
    {
        var dia = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/diagram");
        return dia.GetProperty("queue").EnumerateArray()
            .Where(x => x.TryGetProperty("jam", out var j) && j.ValueKind == JsonValueKind.String)
            .Select(x => (x.GetProperty("train").GetString() ?? "", x.GetProperty("jam").GetString() ?? "", x.GetProperty("wait").GetString() ?? "")).ToList();
    }

    /// <summary>走っている自動運転の列車の列番（一覧に出る形）と状態。</summary>
    public async Task<Dictionary<string, string>> AiStatusesAsync()
    {
        var ai = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/ai-trains");
        var map = new Dictionary<string, string>();
        foreach (var t in ai.GetProperty("trains").EnumerateArray())
            map[Rules.ShownTrain(t.GetProperty("train").GetString() ?? "")] = t.GetProperty("status").GetString() ?? "";
        return map;
    }

    /// <summary>自動運転列車からの踏切の報告（新しい順。列番・文）と、自動運転列車が出している防護無線の列番（/api/admin/crossing-reports）。</summary>
    public async Task<(List<(string Train, string Text)> Reports, List<string> Protections)> CrossingReportsAsync()
    {
        var json = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/crossing-reports");
        var reports = json.GetProperty("reports").EnumerateArray().Select(r => (r.GetProperty("train").GetString() ?? "", r.GetProperty("text").GetString() ?? "")).ToList();
        var prot = json.GetProperty("protections").EnumerateArray().Select(p => p.GetProperty("train").GetString() ?? "").ToList();
        return (reports, prot);
    }

    /// <summary>走っている自動運転の列車の列番。</summary>
    public async Task<HashSet<string>> AiTrainsAsync()
    {
        var ai = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/ai-trains");
        return ai.GetProperty("trains").EnumerateArray().Select(t => t.GetProperty("train").GetString() ?? "").ToHashSet();
    }

    /// <summary>残している継続乗務の在線の列番（ダイヤグラムの continues）。</summary>
    public async Task<HashSet<string>> GhostsAsync()
    {
        var dia = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/diagram");
        return dia.GetProperty("continues").EnumerateArray().Select(c => c.GetProperty("train").GetString() ?? "").ToHashSet();
    }

    public async ValueTask DisposeAsync()
    {
        if (_player != null) await _player.DisposeAsync();
    }

    /// <summary>複線の駅（Stations.json の track が「複線」）。</summary>
    public IReadOnlySet<string> DoubleTrack => doubleTrack;

    private readonly Dictionary<string, List<(string Train, string Station)>> _memo = new();

    public void Log(string text) => log(text);

    public void Remember(string key, string train, string station) =>
        (_memo.TryGetValue(key, out var l) ? l : _memo[key] = new()).Add((train, station));

    public List<(string Train, string Station)> Recall(string key) => _memo.GetValueOrDefault(key) ?? new();

    public async Task PostAsync(string path, object body)
    {
        var res = await http.PostAsJsonAsync($"{url}/api/admin/{path}", body);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"{path} が {(int)res.StatusCode} を返しました: {MessageOf(await res.Content.ReadAsStringAsync())}");
        onPost?.Invoke(path, JsonSerializer.SerializeToElement(body));
    }

    /// <summary>司令用管理画面の口から読む（/api/admin/path）。</summary>
    public Task<JsonElement> GetAdminAsync(string path) => http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/{path}");

    /// <summary>断られるかもしれない操作（司令用管理画面と同じ口）。断られても例外にせず、通ったか・状態コード・返ってきた文（message）を返す。</summary>
    public async Task<(bool Ok, int Status, string Message)> TryPostAsync(string path, object body)
    {
        var res = await http.PostAsJsonAsync($"{url}/api/admin/{path}", body);
        var msg = MessageOf(await res.Content.ReadAsStringAsync());
        if (res.IsSuccessStatusCode) onPost?.Invoke(path, JsonSerializer.SerializeToElement(body)); // 断られた操作は、何も変えていないので知らせない
        return (res.IsSuccessStatusCode, (int)res.StatusCode, msg);
    }

    private static string MessageOf(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) return m.GetString() ?? text;
        }
        catch (JsonException) { }
        return text;
    }

    /// <summary>サーバーの記録のファイルの、いままでの行（kind: "routes"＝進路の記録、"incidents"＝出来事の記録）。</summary>
    public List<string> RecordLines(string kind) =>
        (readLog?.Invoke(kind) ?? "").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();

    /// <summary>接続待ちの一覧（ダイヤグラムの connections の rows）のうち、その列車が待つ組。なければ null。</summary>
    public async Task<JsonElement?> ConnectionRowAsync(string waiter)
    {
        var dia = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/diagram");
        foreach (var r in dia.GetProperty("connections").GetProperty("rows").EnumerateArray())
            if (r.GetProperty("waiter").GetString() == waiter) return r.Clone();
        return null;
    }

    /// <summary>自動運転の列車の一覧の1行（/api/admin/ai-trains の trains）。走っていなければ null。</summary>
    public async Task<JsonElement?> AiTrainAsync(string train)
    {
        var ai = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/ai-trains");
        foreach (var t in ai.GetProperty("trains").EnumerateArray())
            if (t.GetProperty("train").GetString() == train) return t.Clone();
        return null;
    }

    /// <summary>駅の連動装置の名前（手動進路の口に渡す。/api/admin/route/catalog）。</summary>
    public async Task<string?> InterlockOfAsync(string stationId)
    {
        var cat = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/route/catalog");
        return cat.EnumerateArray().Where(s => s.GetProperty("id").GetString() == stationId).Select(s => s.GetProperty("interlock").GetString()).FirstOrDefault();
    }

    /// <summary>走っている列車と、この先の駅（列車別設定と同じもの）。この先の駅が minStations 以上ある列車だけ。列番の順。</summary>
    public async Task<List<(string Train, List<StationInfo> Stations)>> UpcomingAsync(int minStations)
    {
        var routes = await http.GetFromJsonAsync<JsonElement>($"{url}/api/admin/routes");
        var list = new List<(string, List<StationInfo>)>();
        foreach (var t in routes.GetProperty("trains").EnumerateArray())
        {
            var stations = t.GetProperty("stations").EnumerateArray().Select(s => new StationInfo(
                s.GetProperty("stationId").GetString() ?? "", s.GetProperty("name").GetString() ?? "", s.GetProperty("stopType").GetString() ?? "",
                s.GetProperty("track").ValueKind == JsonValueKind.Number ? s.GetProperty("track").GetInt32() : null,
                s.GetProperty("options").EnumerateArray().Select(o => o.GetInt32()).ToList(),
                s.GetProperty("locked").GetBoolean())).ToList();
            if (stations.Count >= minStations) list.Add((t.GetProperty("train").GetString() ?? "", stations));
        }
        return list;
    }
}

/// <summary>
/// ゲームをつないだ列車の代わり。クライアントと同じハブ（/hub）に参加して、0.5秒ごとに「この列番で、この回路に止まっている」と報告する。
/// 走りはしない（止まったまま）。Leave で運転画面を出たことにする。
/// </summary>
public sealed class FakePlayer : IAsyncDisposable
{
    private readonly HubConnection _hub;
    private readonly CancellationTokenSource _stop = new();
    private readonly ClientReport _report;
    private Task? _loop;

    private FakePlayer(HubConnection hub, ClientReport report) => (_hub, _report) = (hub, report);

    public static async Task<FakePlayer> StartAsync(string url, string crewToken, string train, List<string> circuits, bool inGame = true)
    {
        var hub = new HubConnectionBuilder().WithUrl(url + Protocol.HubPath).Build();
        FakePlayer? self = null;
        hub.On<ClientState>(Protocol.ReceiveState, st => { if (self != null) (self.Routes, self.NumberCheck) = (st.Routes, st.NumberCheck); });
        await hub.StartAsync();
        var join = await hub.InvokeAsync<JoinResult>(Protocol.Join, new JoinRequest
        {
            ProtocolVersion = Protocol.Version, Mode = ShareMode.Shared, Role = CrewRole.Driver, CrewToken = crewToken
        });
        if (!join.Ok) throw new InvalidOperationException($"参加できませんでした: {join.Message}");
        var p = new FakePlayer(hub, new ClientReport
        {
            TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = inGame, TrackCircuits = circuits, Speed = 0
        });
        self = p;
        p._loop = p.LoopAsync();
        return p;
    }

    /// <summary>サーバーがこのゲームに送っている進路（状態の配信の Routes）。</summary>
    public List<RouteCommand> Routes { get; private set; } = new();

    /// <summary>サーバーが出している列車番号確認（列番の打ち替え忘れのポップの本文）。なければ null。</summary>
    public string? NumberCheck { get; private set; }

    public void Enter(List<string> circuits)
    {
        lock (_report) (_report.InGame, _report.TrackCircuits) = (true, circuits);
    }

    /// <summary>出発要求ボタン（クライアントと同じハブの口）。サーバーが返した文。</summary>
    public Task<string> RequestDepartureAsync() => _hub.InvokeAsync<string>(Protocol.RequestDeparture);

    public void Leave()
    {
        lock (_report) (_report.InGame, _report.TrackCircuits, _report.Speed) = (false, new List<string>(), 0);
    }

    /// <summary>列番を変えて、その回路に出る（ゲームで次の列番のシナリオに切り替えたのと同じ）。</summary>
    public void Rename(string train, List<string> circuits)
    {
        lock (_report) (_report.TrainNumber, _report.InGame, _report.TrackCircuits, _report.Speed) = (train, true, circuits, 0);
    }

    /// <summary>列番はそのままで、その回路をその速さ（km/h）で走っている（0 で止まる）。</summary>
    public void Drive(List<string> circuits, float speed)
    {
        lock (_report) (_report.InGame, _report.TrackCircuits, _report.Speed) = (true, circuits, speed);
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                ClientReport r;
                lock (_report) r = new ClientReport
                {
                    TrainNumber = _report.TrainNumber, TrainNumberTyped = true, TrainCrewConnected = true, InGame = _report.InGame,
                    TrackCircuits = _report.TrackCircuits.ToList(), Speed = _report.Speed
                };
                await _hub.InvokeAsync<bool>(Protocol.Report, r, _stop.Token);
                await Task.Delay(500, _stop.Token);
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(500); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop != null) try { await _loop; } catch { }
        try { await _hub.DisposeAsync(); } catch { }
    }
}

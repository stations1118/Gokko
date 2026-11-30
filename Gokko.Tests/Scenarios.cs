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
public sealed record Scenario(string Name, string Slice, int Minutes, string About, List<Step> Steps, string? KnownIssue = null)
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
        return list;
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
            }),
            new(9, "抑止を外す", async d =>
            {
                foreach (var (train, station) in d.Recall("held"))
                {
                    await d.PostAsync("route/hold", new { train, station, hold = false });
                    d.Log($"{train} の抑止を外す");
                }
            })
        ]),

        // 単線の交換駅では変えない: 対向列車のいる番線に変えると、指示どおりに両方が動けなくなる（司令員が見て決める所なので、試験では触らない）
        new("番線を変える", "12:00", 40, "複線の駅で、これから着く駅の番線を、選べるほかの番線に変える（3回、2本ずつ）",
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
                    await d.PostAsync("route/stop", new { train, station = pass.Id, kind = "停車" });
                    d.Log($"{train} を {pass.Name} に臨時停車");
                    if (++n >= 3) break;
                }
                // 打ち切り: 終着の2つ手前より前の、止まる駅
                foreach (var (train, st) in trains.AsEnumerable().Reverse())
                {
                    var cut = st.Skip(1).Take(st.Count - 3).FirstOrDefault(s => s.StopType != "通過" && !s.Locked);
                    if (cut == null) continue;
                    await d.PostAsync("route/stop", new { train, station = cut.Id, kind = "打ち切り" });
                    d.Log($"{train} を {cut.Name} で打ち切り");
                    break;
                }
            })
        ]),

        new("時刻を飛ばす", "17:30", 40, "走らせている途中で、ロープレ時刻を1時間半先に飛ばす（列車を途中の駅から出し直す）",
        [
            new(5, "ロープレ時刻を 19:00 にする", async d =>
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

        // 11/29 本番: 司令員が「この順で決定」を押すと、表に出ている出現前の列車まで手の並びに固定で入り、出るのが遅れると、
        // 並びのあとの列車がみな出現前の列車を待つ線になった（08:05 に 806A が、08:43 に出る 848 を待って約39分）。
        // 出現前の列車は手の並びに入れず、出てからも自動の順（ダイヤの時刻）の位置で走る。
        // 赤山町〜西赤山（TH59〜TH58）で、出現前の 1103A を、ダイヤとは逆に 1206A より先にして入れる
        new("走行順に出現前の列車を入れる", "12:15", 25, "赤山町〜西赤山の走行順に、出現前の 1103A を 1206A より先にして入れる。1103A は手の並びに入らず、ダイヤどおり 1206A のあと・1242 の前に走る",
        [
            new(1, "出現前の 1103A を先頭にして、赤山町〜西赤山の走行順を入れる", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                if (!(order.IndexOf("1206A") is var a and >= 0 && order.IndexOf("1103A") is var b and >= 0 && order.IndexOf("1242") is var c and >= 0 && a < b && b < c))
                    throw new InvalidOperationException($"赤山町〜西赤山の走行順が思っていた並びと違います: {string.Join(" ", order)}");
                var mine = new List<string> { "1103A" };
                mine.AddRange(order.Where(t => t != "1103A"));
                await d.PostAsync("route/section-order", new { a = "TH59", b = "TH58", trains = mine });
                d.Log($"走行順を入れた: {string.Join(" ", mine)}");
            }),
            new(2, "1103A は手の並びに入らず、1206A のあと・1242 の前のまま", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                int At(string t) => order.IndexOf(t);
                if (At("1103A") < 0 || !(At("1206A") < At("1103A") && At("1103A") < At("1242")))
                    throw new InvalidOperationException($"出現前の 1103A が手の並びで先に入りました: {string.Join(" ", order)}");
                d.Log($"赤山町〜西赤山の走行順: {string.Join(" ", order)}");
            }),
            new(17, "1103A が 1242 より先に赤山町〜西赤山を通った", async d =>
            {
                var order = await d.SectionOrderAsync("TH59", "TH58");
                if (order.Contains("1103A")) throw new InvalidOperationException($"1103A がまだ赤山町〜西赤山を通っていません: {string.Join(" ", order)}");
                d.Log($"12:32 の赤山町〜西赤山の走行順: {string.Join(" ", order)}");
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
        // 新野崎1番線に止まり続けて後ろが詰まった。消す印を毎周期付け直していて、消す条件（印から60秒）に届かなかった。
        // 1260: 新野崎1番線 12:31:25 着 → 入換で引き上げて 1261（12:52）。1261 をユーザーが入れたまま来ない
        new("新野崎1番でユーザーの列番に引き継ぐ", "12:20", 20, "1261 の列番を確定したまま来ない。新野崎1番線に着いた自動運転の 1260 は、引き上げずに消える（番線をふさぎ続けない）",
        [
            new(0.5, "1261 の列番を確定する（運転画面にはまだ入らない）", async d =>
            {
                await d.JoinPlayerAsync("1261", [], inGame: false);
                d.Log($"1261 を確定した（運転画面の外）。自動運転の 1260: {await d.AiStatusAsync("1260") ?? "いない"}");
            }),
            new(14, "自動運転の 1260 が新野崎1番線で消えている", async d =>
            {
                var ai = await d.AiTrainsAsync();
                if (ai.Contains("1260")) throw new InvalidOperationException($"自動運転の 1260 が消えていません: {await d.AiStatusAsync("1260")}");
                if (ai.Contains("1261")) throw new InvalidOperationException($"ユーザーの列車 1261 を自動運転で出しています: {await d.AiStatusAsync("1261")}");
                d.Log("1260 は新野崎1番線で消えた");
            })
        ]),

        // 11/29 本番の報告: ユーザーが運転画面を出たあとの継続乗務の在線が、引き継がれないまま残り、番線をふさいで詰まりのきっかけになった。
        // 運転画面の外で同じ列番を入れたまま接続している（在線を残して出た本人）と、番線の在線の引き継ぎが「プレイヤーが運転しています」で
        // いつまでも失敗していた。2283C は館浜2番線 22:33:25 着 → 折り返し 2382B（23:00 発）。館浜2番線は次に 24:00 まで使わない。
        // 引き継ぎは在線を残してから実際の時刻で3分（8倍速ならロープレ時刻で24分）
        new("館浜で継続乗務の在線を引き継ぐ", "22:20", 52, "2382B を確定しておき、館浜2番線で運転画面に入って出る（接続したまま）。自動運転の 2283C は着いたら消え、残した 2382B の在線は3分で自動運転の列車が引き継ぐ",
        [
            new(0.5, "2382B の列番を確定する（運転画面にはまだ入らない）", async d =>
            {
                await d.JoinPlayerAsync("2382B", [], inGame: false);
                d.Log($"2382B を確定した（運転画面の外）。自動運転の 2283C: {await d.AiStatusAsync("2283C") ?? "いない"}");
            }),
            new(15, "自動運転の 2283C が館浜2番線で消えている。2382B が館浜2番線で運転画面に入る", async d =>
            {
                if ((await d.AiTrainsAsync()).Contains("2283C")) throw new InvalidOperationException($"自動運転の 2283C が消えていません: {await d.AiStatusAsync("2283C")}");
                d.EnterPlayer(["TH76_5LBT"]);
                d.Log("2283C は消えた。2382B（ユーザーの代わり）が館浜2番線で運転画面に入った");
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
        // 司令員がいなければ、サーバーが順序の 1103A を 1299C の前へ直して出す（自動（詰まりの順序の直し）。決まり「詰まりの輪」「詰まり」で見る）
        new("手で決めた順序の輪を不在でほどく", "12:15", 35, "大道寺の出発順序を、入換前の 1299C → 4番線の 1103A にする。司令員がいないので、サーバーが順序を直し、1103A・1299C とも出る",
        [
            new(18, "大道寺の出発順序を 1299C → 1103A にする", JamDaidojiOrderAsync),
            // 輪が30秒（実時間。8倍速ではロープレ時刻の4分）続いてから直す。1299C の入換待ちは 12:39:30 ごろから
            new(31, "1103A が大道寺を出た", async d => await PassedAsync(d, "1103A", "TH65")),
            new(34, "1299C が大道寺を出た", async d => await PassedAsync(d, "1299C", "TH65"))
        ]),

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

        // 11/30 本番の大渋滞（19:26）: 司令員が 18:34〜18:44 に、単線区間ごとに食い違う走行順を何度も入れ直した
        // （大道寺〜藤江では 1873 → 1886C、日野森〜高見沢では 1886C → 1873 など）。入れた司令員は自動退勤し、ほかの司令員が出勤中だったので、
        // 1886C・1873・1151・1815A が輪になって互いに待ち、大道寺・江ノ原信号場・新野崎まで止まった。
        // 司令員の出勤中はサーバーが手の並びを直さない（ユーザーが決めた。2026-11-30）。代わりに、進路を取る順番の表と管理画面の上に「詰まり」を出す。
        // この場面では、本番の最後の走行順を 18:44 に入れ、「詰まり」が出たら司令員が走行順を自動に戻す。出たか・戻したあと流れたかを記録に残す
        // （輪にならなければ、それも記録する。決まり「司令員の出勤中」で、サーバーが手の並びを変えないことも見る）
        new("食い違う走行順の輪を司令員に知らせる", "18:30", 50, "18:44 に本番（11/30 19:26 の大渋滞）と同じ食い違う走行順を6区間に入れる。司令員は出勤したまま。「詰まり」が出たら司令員が走行順を自動に戻し、流れることを見る",
        [
            new(0.3, "司令員が出勤する", async d => { await d.DispatcherOnAsync(); d.Log("司令員（試験の中で作った人）が出勤した"); }),
            new(14, "本番と同じ走行順を6区間に入れる", async d =>
            {
                foreach (var (a, b, trains) in JamSections)
                {
                    await d.PostAsync("route/section-order", new { a, b, trains });
                    d.Log($"{a}〜{b} の走行順: {string.Join(" → ", await d.SectionOrderAsync(a, b))}");
                }
            }),
            .. Enumerable.Range(0, 15).Select(i => new Step(18 + i * 2, "「詰まり」が出ていれば、司令員がほどく（走行順を自動に戻す・番線を変える）", ClearJamIfShownAsync)),
            new(49, "結果", async d =>
            {
                var at = d.Recall("jam").FirstOrDefault();
                d.Log(at.Train == null ? "「詰まり」は出なかった（輪にならなかった）" : $"「詰まり」が出た: {at.Station}");
                d.Log($"1886C: 大道寺 {await TrackAtAsync(d, "1886C", "TH65")}・1873: 高見沢 {await TrackAtAsync(d, "1873", "TH62")}・1151: 高見沢 {await TrackAtAsync(d, "1151", "TH62")}");
                if (!await d.DispatcherOnDutyAsync()) throw new InvalidOperationException("司令員が退勤しています（場面の途中で自動退勤した）");
            })
        ])
    ];

    /// <summary>11/30 本番の大渋滞のときの、手で決めた走行順（区間ごとに最後に入れたもの）。</summary>
    private static readonly (string A, string B, string[] Trains)[] JamSections =
    [
        ("TH65", "TH64", ["1712A", "1710A", "1651", "1822A", "4772B", "1876", "1709A", "4677D", "1815A", "1970", "1873", "1886C", "1797D", "1817A", "1820A"]),
        ("TH64", "TH63", ["1710A", "1822A", "4772B", "1876", "4677D", "1709A", "1815A", "1873", "1886C", "1970", "1797D", "1817A", "1820A", "1151"]),
        ("TH63", "TH62", ["1712A", "1710A", "4677D", "1822A", "4772B", "1876", "1709A", "1815A", "1873", "1970", "1886C", "1797D", "1817A", "1151", "1820A"]),
        ("TH62", "TH61", ["1710A", "1709A", "1822A", "4772B", "1876", "1151", "1815A", "1886C", "1873", "1970", "1797D", "1817A", "1820A", "1104A", "1894B"]),
        ("TH59", "TH58", ["1712A", "1710A", "1822A", "1815A", "4772B", "1876", "1873", "1970", "1797D", "1817A", "1820A", "1104A", "1894B"]),
        ("TH58", "TH57", ["1606A", "1712A", "1710A", "1822A", "1815A", "1873", "4772B", "1876", "1970", "1797D", "1817A", "1820A", "1104A", "1894B"])
    ];

    /// <summary>
    /// 進路を取る順番の表に「詰まり」が出ていれば、司令員としてほどく。1回目は6区間の走行順を自動に戻す。
    /// それでも残る輪のうち、単線区間の両端で互いに相手の番線を待つ形（「○○n番線に対向列車（相手）」。サーバーが決めたダイヤの番線どうし）は、
    /// 待っている列車の、その駅の番線をほかの番線に変える（司令員の出勤中は、サーバーは番線を変えず「詰まり」と出すだけ。ユーザーが決めた。2026-11-30）
    /// </summary>
    private static async Task ClearJamIfShownAsync(Driver d)
    {
        var jams = await d.QueueJamWaitsAsync();
        if (jams.Count == 0) return;
        var text = string.Join("、", jams.Select(j => j.Train).Distinct().Select(t => $"{t}（{jams.First(j => j.Train == t).Jam}）"));
        if (d.Recall("jam").Count == 0)
        {
            d.Remember("jam", jams[0].Train, text);
            d.Log($"詰まりが出た: {text}");
            foreach (var (a, b, _) in JamSections) await d.PostAsync("route/section-order", new { a, b, trains = (string[]?)null });
            d.Log("司令員が6区間の走行順を自動に戻した");
            return;
        }
        d.Log($"詰まりが残っている: {text}");
        foreach (var (train, _, wait) in jams)
        {
            var m = System.Text.RegularExpressions.Regex.Match(wait, @"(\S+?)(\d+)番線に対向列車（");
            if (!m.Success || d.Recall("jamTrack").Any(x => x.Train == train)) continue;
            if (await d.StationsOfAsync(train) is not { } st || st.FirstOrDefault(s => wait.Contains(s.Name + m.Groups[2].Value + "番線")) is not { } s) continue;
            if (s.Options.FirstOrDefault(o => o != s.Track) is not (> 0 and var to)) continue;
            await d.PostAsync("route/track", new { train, station = s.Id, track = to });
            d.Remember("jamTrack", train, s.Id);
            d.Log($"司令員が {train} の {s.Name} を {s.Track}番線 → {to}番線に変えた");
            return; // 1本ずつ
        }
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
        d.Log("対向列車と同じ番線に変えられる列車がありません");
    }

    private static async Task ChangeTracksAsync(Driver d, int count)
    {
        var n = 0;
        foreach (var (train, st) in await d.UpcomingAsync(minStations: 3))
        {
            if (d.Recall("tracked").Any(x => x.Train == train)) continue;
            var s = st.Skip(1).FirstOrDefault(x => d.DoubleTrack.Contains(x.Id) && !x.Locked && x.Track is { } t && x.Options.Any(o => o != t));
            if (s == null) continue;
            var to = s.Options.First(o => o != s.Track);
            await d.PostAsync("route/track", new { train, station = s.Id, track = to });
            d.Remember("tracked", train, s.Id);
            d.Log($"{train} の {s.Name} を {s.Track}番線 → {to}番線");
            if (++n >= count) break;
        }
    }
}

/// <summary>場面の途中で入れる操作。At は、始めてからのロープレ時刻の分。</summary>
public sealed record Step(double At, string Text, Func<Driver, Task> Do);

/// <summary>列車別設定の1駅ぶん（/routes の stations）。</summary>
public sealed record StationInfo(string Id, string Name, string StopType, int? Track, List<int> Options, bool Locked);

/// <summary>場面の操作から使う道具（司令用管理画面と同じ API を呼ぶ）。</summary>
/// <param name="onPost">試験が入れた操作（API の道と中身）を知らせる先。決まり「司令員の出勤中」が、試験の操作を数えないために使う</param>
public sealed class Driver(HttpClient http, string url, Action<string> log, IReadOnlySet<string> doubleTrack, Action<string, JsonElement>? onPost = null) : IAsyncDisposable
{
    private FakePlayer? _player;
    private string? _dispatcherToken;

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
            await PostAsync("crew/roles", new { id, role = "司令員", on = true });
            // 試験のサーバーは合言葉なし（appsettings の Password が空）なので、画面からのログインと同じ本物の合い札になる
            var login = await (await http.PostAsJsonAsync($"{url}/api/tid/login", new { id, password = created.GetProperty("password").GetString() }))
                .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            _dispatcherToken = login.GetProperty("token").GetString();
        }
        await RoleAttendAsync(true);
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

    /// <summary>ユーザーの代わりの列番を変えて、その回路に出る。</summary>
    public void RenamePlayer(string train, List<string> circuits) => _player?.Rename(train, circuits);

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
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"{path} が {(int)res.StatusCode} を返しました");
        onPost?.Invoke(path, JsonSerializer.SerializeToElement(body));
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

    public void Leave()
    {
        lock (_report) (_report.InGame, _report.TrackCircuits) = (false, new List<string>());
    }

    /// <summary>列番を変えて、その回路に出る（ゲームで次の列番のシナリオに切り替えたのと同じ）。</summary>
    public void Rename(string train, List<string> circuits)
    {
        lock (_report) (_report.TrainNumber, _report.InGame, _report.TrackCircuits) = (train, true, circuits);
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
                    TrackCircuits = _report.TrackCircuits.ToList(), Speed = 0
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

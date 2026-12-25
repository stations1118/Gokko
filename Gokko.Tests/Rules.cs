using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gokko.Tests;

/// <summary>
/// 走らせている間に見張る「決まり」。1秒ごと（早回しなので、ロープレ時刻では数秒ごと）に、画面と同じ API の答えを受け取って確かめる。
/// 決まりを足すときは、ここに確かめる処理を足す。破ったら <see cref="Violations"/> に1件入れる（同じ列車・同じ決まりは1回だけ）。
/// </summary>
public sealed class Rules
{
    /// <summary>進路待ち・信号の手前で、これだけ（ロープレ時刻の分）動かなければ「詰まり」。</summary>
    private const double StuckMinutes = 12;
    /// <summary>出現待ちが、これだけ（ロープレ時刻の分）続いたら破ったことにする。</summary>
    private const double AppearMinutes = 5;
    /// <summary>同じ軌道回路に2本いるのが、これだけ（ロープレ時刻の秒）続いたら破ったことにする（列番が変わる一瞬の重なりは見ない）。</summary>
    private const double OverlapSeconds = 40;
    /// <summary>列車がいなくなったのに、その列車の進路が、これだけ（ロープレ時刻の秒）残っていたら破ったことにする。</summary>
    private const double LeftoverSeconds = 120;

    public List<Violation> Violations { get; } = new();
    public int TrainsSeen => _seen.Count;

    private readonly HashSet<string> _seen = new();
    private readonly HashSet<(string Rule, string Train)> _reported = new();
    private readonly Dictionary<string, (double Since, string Where, string Status)> _waiting = new(); // 列番 → 待ち始めた時刻・場所・状態
    private readonly Dictionary<string, double> _appearing = new();                                   // 出現待ちの列番 → 始まった時刻
    private readonly Dictionary<(string A, string B, string Circuit), double> _overlap = new();       // 同じ回路の2本 → 始まった時刻
    private readonly Dictionary<(string Train, string Station, string Route), double> _leftover = new(); // 列車のいない進路 → 始まった時刻
    private double _now;      // ロープレ時刻（走り始めからの通しの秒。日またぎで戻らない）
    private readonly List<double> _clockJumps = new(); // ロープレ時刻を飛ばした分（分。戻したときは負）
    private double _lastDay = -1, _dayOffset;
    private string _nowText = "";

    /// <summary>決まり「時刻が読めない」: ロープレ時刻が、これだけの回（1秒に1回読む）続けて読めない。</summary>
    private const int BadTimeLimit = 10;
    private const string BadTimeRule = "時刻が読めない";
    private int _badTimes;    // 続けて読めなかった回数
    private bool _timeRead;   // 一度でも読めた

    /// <param name="aiLagSeconds">
    /// 在線位置（tid。ロープレ時刻を読む）を読み始めてから、自動運転列車の一覧（ai）の答えが返るまでの実際の秒。
    /// ai の答えは、読んだロープレ時刻より後のものなので、決まり「早発」は、この分（×速さ）を足した時刻を、出たのを見た時刻の上の端にする
    /// </param>
    public void Observe(JsonElement tid, JsonElement ai, JsonElement dia, double aiLagSeconds = 0)
    {
        var text = tid.TryGetProperty("gameTime", out var gt) && gt.ValueKind == JsonValueKind.String ? gt.GetString() ?? "" : "";
        if (!TryParseTime(text, out var daySec))
        {
            // 時刻が読めない回は決まりを見られない。続いたら、見ていないのに合格にしないよう破りにする
            if (++_badTimes >= BadTimeLimit)
                Report(BadTimeRule, "-", $"ロープレ時刻（gameTime）が {_badTimes}回続けて読めません（「{text}」）。この間の決まりは見ていません", once: "時刻");
            return;
        }
        _badTimes = 0;
        _timeRead = true;
        _nowText = text;
        if (_lastDay >= 0 && daySec < _lastDay - 12 * 3600) _dayOffset += 86400; // 0時をまたいだ
        // ロープレ時刻を飛ばした（設定し直した）: 待ち始めの時刻が合わなくなるので、数え直す
        var jumped = _lastDay >= 0 && Math.Abs(daySec + _dayOffset - _now) > 600;
        if (jumped) _clockJumps.Add((daySec + _dayOffset - _now) / 60);
        if (jumped)
        {
            _waiting.Clear();
            _appearing.Clear();
            _overlap.Clear();
            _leftover.Clear();
            _lastInstructions = null;
            _forecast.Clear();
            _atStation.Clear();
        }
        _lastDay = daySec;
        _now = daySec + _dayOffset;
        if (jumped) _lastOpAt = _now; // 列車を出し直した直後の見込みの変わりようは、決まり「見込みの線が飛ぶ」で見ない

        var trains = tid.GetProperty("tid").GetProperty("trains").EnumerateArray()
            .Select(t => (Train: t.GetProperty("train").GetString() ?? "", Circuits: t.GetProperty("circuits").EnumerateArray().Select(c => c.GetString() ?? "").ToList()))
            .ToList();
        foreach (var t in trains) _seen.Add(t.Train);

        CheckNames(trains.Select(t => t.Train).ToList());
        CheckOverlap(trains);
        CheckLeftoverRoutes(tid, trains.Select(t => t.Train).ToHashSet());
        CheckStuck(ai);
        CheckAppear(dia);
        CheckSectionCrossing(tid);
        CheckForecastJump(dia);
        CheckEarlyDeparture(ai, _now + Math.Max(0, aiLagSeconds) * Speed);
    }

    // ---- 決まり「見込みの線が飛ぶ」 ----

    /// <summary>早回しの速さ（ダイヤ図の◆の時刻は実際の時刻なので、ロープレ時刻に直すのに使う）。呼ぶ側が入れる。</summary>
    public double Speed { get; set; } = 8;
    /// <summary>1回読むあいだに、駅の見込みの時刻がこれだけ（ロープレ時刻の分）遅れたら破り。</summary>
    private const double JumpMinutes = 15;
    /// <summary>これだけ（分）遅れたら、破りにはせず数える。</summary>
    private const double JumpNoteMinutes = 5;
    /// <summary>試験が操作を入れてから、これだけ（ロープレ時刻の分）は見ない（操作で見込みが変わるのは正しい動き）。</summary>
    private const double JumpQuietMinutes = 3;
    private const string JumpRule = "見込みの線が飛ぶ";
    private readonly Dictionary<(string Train, string Station, bool Pending), double> _forecast = new(); // 列車・駅 → 見込みの着（通過）の時刻（通しの秒）
    private double _lastOpAt = double.NegativeInfinity; // 試験が最後に操作を入れた時刻（通しの秒）
    private readonly List<string> _smallJumps = new();

    /// <summary>
    /// 決まり「見込みの線が飛ぶ」: ダイヤ図（/api/admin/diagram）の◆の、着・通過の見込み（arriveAt）が、操作していないのに、
    /// 1回読むあいだ（ロープレ時刻で数秒）に <see cref="JumpMinutes"/> 分より遅れない。
    /// 待っている列車の見込みは、待った分だけ少しずつ遅れる（1回に数秒）。一度に大きく遅れるのは、見込みの計算の誤り
    /// （11/29 本番の、出現前の 848 を待って 806A の見込みの線が約39分のびた件）。
    /// 早まるほう（詰まりをほどいた・遅れた列車を消した）は見ない。今いる駅の◆（在線）、出現前の列車が出た境（出現前の線と走る線は作り方が違う）、
    /// 試験が操作を入れた・ロープレ時刻を設定した直後（<see cref="JumpQuietMinutes"/> 分）も見ない。<see cref="JumpNoteMinutes"/> 分より大きいものは数えて結果に出す。
    /// </summary>
    private void CheckForecastJump(JsonElement dia)
    {
        if (!dia.TryGetProperty("now", out var nowEl) || !nowEl.TryGetDateTimeOffset(out var diaNow) || !dia.TryGetProperty("trains", out var trains)) return;
        var quiet = _now - _lastOpAt >= JumpQuietMinutes * 60;
        var live = new HashSet<(string, string, bool)>();
        foreach (var t in trains.EnumerateArray())
        {
            if (!t.TryGetProperty("markers", out var markers) || markers.ValueKind != JsonValueKind.Array) continue;
            var train = t.GetProperty("train").GetString() ?? "";
            var list = markers.EnumerateArray().ToList();
            var pending = list.Any(m => m.TryGetProperty("source", out var s) && s.GetString()?.StartsWith("出現前", StringComparison.Ordinal) == true);
            foreach (var m in list)
            {
                var source = m.TryGetProperty("source", out var so) ? so.GetString() ?? "" : "";
                if (source == "在線" || !m.TryGetProperty("arriveAt", out var at) || at.ValueKind != JsonValueKind.String || !at.TryGetDateTimeOffset(out var atUtc)) continue;
                var station = m.TryGetProperty("stationId", out var sid) ? sid.GetString() ?? "" : "";
                var key = (train, station, pending);
                live.Add(key);
                var game = _now + (atUtc - diaNow).TotalSeconds * Speed;
                if (_forecast.TryGetValue(key, out var prev) && quiet)
                {
                    var jump = game - prev;
                    var name = m.TryGetProperty("name", out var nm) ? nm.GetString() ?? station : station;
                    if (jump >= JumpMinutes * 60)
                        Report(JumpRule, train, $"{name}の見込みの時刻が、操作していないのに一度に {jump / 60:0}分遅れました（{Clock(prev)} → {Clock(game)}。{source}）", once: $"飛び|{train}");
                    else if (jump >= JumpNoteMinutes * 60 && _smallJumps.Count < 30)
                        _smallJumps.Add($"{_nowText} {train} {name} {jump / 60:0}分（{Clock(prev)} → {Clock(game)}）");
                }
                _forecast[key] = game;
            }
        }
        foreach (var k in _forecast.Keys.Where(k => !live.Contains(k)).ToList()) _forecast.Remove(k);
    }

    /// <summary>通しの秒を「hh:mm:ss」にする（24時を過ぎたら 0時から）。</summary>
    private static string Clock(double sec) => TimeSpan.FromSeconds(Math.Floor((sec % 86400 + 86400) % 86400)).ToString(@"hh\:mm\:ss");

    // ---- 決まり「早発」 ----

    /// <summary>ダイヤの止まる駅の発車時刻（列番 → 駅名（在線位置の駅名）→ その日の秒。24時台は 86400 より大きい）。呼ぶ側が入れる。</summary>
    public Dictionary<string, Dictionary<string, double>> DepTimes { get; set; } = new();
    /// <summary>
    /// 発車時刻より、これだけ（ロープレ時刻の秒）前に出たら破り。出たのを見た時刻は、自動運転列車の一覧の答えが返った時刻（上の端。
    /// 在線位置で読んだロープレ時刻＋2つの読みのあいだの実際の時間×速さ）で数える。答えは走り出したあとのものなので、
    /// 上の端が発車時刻より前なら本当に早い。ロープレ時刻の文の秒の切り捨ての分だけゆとりを置く
    /// （直す前の 0時またぎでは、最低の停車時間だけ止まって、発車時刻の 4〜24秒前に走り出していた）。
    /// 2026-12-04: 読みのあいだを足さずに在線位置のロープレ時刻で比べていて、混んでいるとき（あいだが実際の 0.75秒＝ロープレ 6秒）に、
    /// 時刻どおり出た 1760 を「早く出た」としていた
    /// </summary>
    private const double EarlySeconds = 2;
    private const string EarlyRule = "早発";
    private readonly Dictionary<string, string> _atStation = new(); // 列番 → 止まっていた駅（ダイヤで止まる駅だけ）

    /// <summary>自動運転列車が駅を出たのを見たもの（列番・駅名・ロープレ時刻の文・通しの秒）。時刻は、出たのを見た時刻の上の端（<see cref="EarlySeconds"/>）。場面の確かめが読む。</summary>
    public List<(string Train, string Station, string At, double Sec)> Departures { get; } = new();

    /// <summary>
    /// 決まり「早発」: 自動運転列車が、ダイヤで止まる駅（停・運停）を、発車時刻より前に出ない。
    /// 自動運転列車の一覧（/api/admin/ai-trains）で、その駅に停車中（場所がその駅の中だけ）だった列車が、走り出した（状態が「走行中」）か
    /// 駅の外にかかったときを「出た」とする。
    /// 0時を過ぎた24時台の時刻も、そのまま比べる（ロープレ時刻は通しの秒なので、0時を過ぎると 86400 より大きい）。
    /// 2026-12-03: 24時台の時刻を読めず発車時刻を待たなかった件・運転停車で止まらなかった件（#238）
    /// </summary>
    /// <param name="seenBy">自動運転列車の一覧の答えが返った時刻（通しの秒。出たのを見た時刻の上の端）</param>
    private void CheckEarlyDeparture(JsonElement ai, double seenBy)
    {
        var live = new HashSet<string>();
        foreach (var t in ai.GetProperty("trains").EnumerateArray())
        {
            // 終着でダイヤの次の列番を続けて走る列車は「895C → 回1095」と出る（AiTrains.ChainNext）。続けて走っている列番で見る
            var train = ShownTrain(t.GetProperty("train").GetString() ?? "");
            if (!DepTimes.TryGetValue(train, out var deps)) continue;
            live.Add(train);
            var where = t.GetProperty("where").GetString() ?? "";
            var status = t.GetProperty("status").GetString() ?? "";
            if (_atStation.TryGetValue(train, out var was) && (was != where || status.StartsWith("走行中", StringComparison.Ordinal)))
            {
                _atStation.Remove(train);
                Departures.Add((train, was, Clock(seenBy), seenBy));
                var dep = deps[was];
                if (seenBy < dep - EarlySeconds)
                    Report(EarlyRule, train, $"{was}を、発車時刻 {Clock(dep)} より {(dep - seenBy) / 60:0.0}分早く出ました（{Clock(seenBy)} までに出た）", once: $"早発|{train}|{was}");
            }
            // 駅に止まって発車を待っている（状態が「駅 に停車中（…発）」）ときから数える。引上線で折り返して番線へ入換で入る動きも
            // 場所は同じ駅のまま駅の外にかかるので、止まる前は数えない
            else if (deps.ContainsKey(where) && status.StartsWith(where + " に停車中", StringComparison.Ordinal)) _atStation[train] = where;
        }
        foreach (var k in _atStation.Keys.Where(k => !live.Contains(k)).ToList()) _atStation.Remove(k);
    }

    /// <summary>自動運転列車の一覧の列番が「895C → 回1095」の形なら、矢印の後ろ（いま走っている列番）。</summary>
    public static string ShownTrain(string shown) =>
        shown.LastIndexOf(" → ", StringComparison.Ordinal) is var i and >= 0 ? shown[(i + 3)..] : shown;

    /// <summary>走行順の食い違いが、これだけ（ロープレ時刻の分）続いたら破ったことにする（計画を作り直す間の一瞬の食い違いは見ない）。</summary>
    private const double CrossingMinutes = 2;
    private readonly Dictionary<(string Up, string Down), double> _crossing = new(); // 食い違う上下の2本 → 始まった時刻

    /// <summary>
    /// 決まり「走行順の食い違い」: 上りの列車 U と下りの列車 D が2つの単線区間の走行順に入っていて、館浜から遠い区間では U が先、
    /// 館浜に近い区間では D が先、の形が続かない。上りは館浜に近い区間から、下りは遠い区間から通るので、この形では、U は近い区間で D を、
    /// D は遠い区間で U を待ち、互いに動けない（どこかの駅で行き違えば、近い区間では U が先・遠い区間では D が先になる）。
    /// 見るのは走っている列車だけ（出現前の列車は除く）。どちらの区間でも2本とも司令員が手で並べていれば、司令員の並び（入れる時に輪を断る）なので数えない。
    /// 2026-12-01: 区間を通り終えた列車が手の並びに残ると、並べ直しで手の並びの列車が末尾に回り、水越〜高見沢では 1797D が先、
    /// 赤山町〜西赤山では 1918A が先になって互いに待った（場面「走行順を入れたあと、あとから出た列車に順を抜かれない」）
    /// </summary>
    private void CheckSectionCrossing(JsonElement tid)
    {
        var live = new HashSet<(string, string)>();
        if (tid.TryGetProperty("sections", out var sections))
        {
            // 区間ごとの、走っている列車の並び（列番 → 何番目・向き・手で並べたか）。区間の位置は駅ID の番号（館浜に近いほど大きい）
            var list = new List<(int Pos, string Name, Dictionary<string, (int I, bool Up, bool Manual)> Trains)>();
            foreach (var s in sections.EnumerateArray())
            {
                var trains = new Dictionary<string, (int, bool, bool)>();
                var i = 0;
                foreach (var t in s.GetProperty("trains").EnumerateArray())
                {
                    var status = t.GetProperty("status").GetString() ?? "";
                    var name = t.GetProperty("train").GetString() ?? "";
                    // 運転の並び（autoIndex）に入っていない列車（ダイヤのない列車など。表では末尾に、見込みの順で出るだけ）も除く
                    if (status.StartsWith("出現前", StringComparison.Ordinal) || t.GetProperty("autoIndex").GetInt32() < 0 || trains.ContainsKey(name)) { i++; continue; }
                    trains[name] = (i++, t.GetProperty("direction").GetString() == "上り", t.GetProperty("index").GetInt32() >= 0);
                }
                list.Add((StationNumber(s.GetProperty("a").GetString()) + StationNumber(s.GetProperty("b").GetString()), s.GetProperty("name").GetString() ?? "", trains));
            }
            foreach (var near in list)
            foreach (var far in list.Where(f => f.Pos < near.Pos))
            foreach (var (u, ut) in far.Trains.Where(x => x.Value.Up))
            {
                if (!near.Trains.TryGetValue(u, out var un) || !un.Up) continue;
                foreach (var (dn, dFar) in far.Trains.Where(x => !x.Value.Up && x.Value.I > ut.I))
                {
                    // 遠い区間では U が先（dFar.I > ut.I）。近い区間で D が先なら食い違い
                    if (!near.Trains.TryGetValue(dn, out var dNear) || dNear.I > un.I) continue;
                    if (ut.Manual && dFar.Manual || un.Manual && dNear.Manual) continue;
                    live.Add((u, dn));
                    if (!_crossing.TryGetValue((u, dn), out var since)) _crossing[(u, dn)] = _now;
                    else if (_now - since >= CrossingMinutes * 60)
                        Report("走行順の食い違い", u, $"{(int)((_now - since) / 60)}分、{far.Name}では {u} が {dn} より先、{near.Name}では {dn} が {u} より先の走行順のままです（互いに待つ）",
                            once: $"食い違い|{u}|{dn}");
                }
            }
        }
        foreach (var k in _crossing.Keys.Where(k => !live.Contains(k)).ToList()) _crossing.Remove(k);
    }

    /// <summary>駅ID の番号（TH63 → 63、TH66S → 66）。館浜に近いほど大きい。読めなければ 0。</summary>
    private static int StationNumber(string? id)
    {
        var m = Regex.Match(id ?? "", @"\d+");
        return m.Success ? int.Parse(m.Value) : 0;
    }

    /// <summary>決まり「同じ列番」: 同じ列番が2本いない。サーバーが呼び分けのために X・Y・Z や #2 を付けた列車がいない。</summary>
    private void CheckNames(List<string> names)
    {
        foreach (var g in names.GroupBy(n => n).Where(g => g.Count() > 1))
            Report("同じ列番", g.Key, $"同じ列番の列車が {g.Count()}本います");
        foreach (var n in names.Where(n => Regex.IsMatch(n, @"#\d+$")))
            Report("同じ列番", n, "同じ列番が重なって、サーバーが番号を付けて呼び分けています");
        // 接尾辞 X・Y・Z は、ダイヤにもある（1683CX など）ので、元の列番も同時に走っているときだけ
        foreach (var n in names.Where(n => Regex.IsMatch(n, "[XYZ]$") && names.Contains(n[..^1])))
            Report("同じ列番", n, $"{n[..^1]} と同時に走っています（同じ列番が重なって、接尾辞を付けて呼び分けたおそれ）");
    }

    /// <summary>
    /// 決まり「同じ回路」: 同じ軌道回路に2本の列車がいない。
    /// 連結する増結車（連777 と 777）・切り離した車両（解874 と 874）は、同じ番線にいてよい。
    /// </summary>
    private void CheckOverlap(List<(string Train, List<string> Circuits)> trains)
    {
        var live = new HashSet<(string, string, string)>();
        for (var i = 0; i < trains.Count; i++)
        for (var j = i + 1; j < trains.Count; j++)
        {
            var (a, b) = (trains[i], trains[j]);
            if (Paired(a.Train, b.Train)) continue;
            foreach (var c in a.Circuits.Intersect(b.Circuits))
            {
                var key = string.CompareOrdinal(a.Train, b.Train) < 0 ? (a.Train, b.Train, c) : (b.Train, a.Train, c);
                live.Add(key);
                if (!_overlap.TryGetValue(key, out var since)) _overlap[key] = _now;
                else if (_now - since >= OverlapSeconds)
                    Report("同じ回路", key.Item1, $"{key.Item2} と同じ軌道回路 {c} にいます（{(int)(_now - since)}秒）");
            }
        }
        foreach (var k in _overlap.Keys.Where(k => !live.Contains(k)).ToList()) _overlap.Remove(k);
    }

    /// <summary>決まり「残った進路」: 列車がいなくなった（消えた・列番が変わった）のに、その列車の進路が在線位置に残り続けない。</summary>
    private void CheckLeftoverRoutes(JsonElement tid, HashSet<string> trains)
    {
        var live = new HashSet<(string, string, string)>();
        foreach (var r in tid.GetProperty("tid").GetProperty("routes").EnumerateArray())
        {
            var train = r.TryGetProperty("train", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            if (train.Length == 0 || trains.Contains(train)) continue; // 列車のない進路（信号制御盤で取ったもの）は見ない
            var key = (train, r.GetProperty("station").GetString() ?? "", r.GetProperty("route").GetString() ?? "");
            live.Add(key);
            if (!_leftover.TryGetValue(key, out var since)) _leftover[key] = _now;
            else if (_now - since >= LeftoverSeconds)
                Report("残った進路", train, $"列車はもういないのに、{key.Item2} の進路 {key.Item3} が {(int)(_now - since)}秒 残っています");
        }
        foreach (var k in _leftover.Keys.Where(k => !live.Contains(k)).ToList()) _leftover.Remove(k);
    }

    private static bool Paired(string a, string b)
    {
        static string Core(string n) => Regex.Replace(n, "^(連|解|回|臨回|臨)", "");
        return (a.StartsWith('連') || a.StartsWith('解') || b.StartsWith('連') || b.StartsWith('解')) && Core(a) == Core(b);
    }

    private const int JamMinutes = 3;
    private readonly Dictionary<string, (double Since, string Jam)> _jams = new();

    /// <summary>
    /// 決まり「詰まりの輪」: 進路を取る順番の表（/api/admin/diagram の queue）に「詰まり」（列車どうしが互いに待つ輪。RouteEngine.Jams）が出たまま、
    /// 司令員がいないのに3分ほどけない。司令員がいるときは、手で決めた順序・走行順・接続の輪は司令員が直すので数えない。
    /// 在線・進路の重なりだけの輪（3本以上が物の上で互いに待つ形）も、ほどけないので、ここで破りになる。
    /// </summary>
    public void ObserveJams(JsonElement dia, bool onDuty)
    {
        var live = new HashSet<string>();
        if (dia.TryGetProperty("queue", out var q))
            foreach (var x in q.EnumerateArray())
            {
                if (!x.TryGetProperty("jam", out var j) || j.ValueKind != JsonValueKind.String) continue;
                var train = x.GetProperty("train").GetString() ?? "";
                if (!live.Add(train)) continue;
                if (onDuty) { _jams.Remove(train); continue; }
                var jam = j.GetString() ?? "";
                if (!_jams.TryGetValue(train, out var w)) _jams[train] = (_now, jam);
                else if (_now - w.Since >= JamMinutes * 60)
                    Report("詰まりの輪", train, $"{(int)((_now - w.Since) / 60)}分、互いに待つ輪がほどけません: {jam}（{x.GetProperty("station").GetString()} {x.GetProperty("kind").GetString()}: {x.GetProperty("wait").GetString()}）",
                        once: $"輪|{train}");
            }
        foreach (var k in _jams.Keys.Where(k => !live.Contains(k)).ToList()) _jams.Remove(k);
    }

    /// <summary>
    /// 決まり「詰まり」: 自動運転の列車が、進路待ち・信号の手前で止まったまま、長く動かない。
    /// 発車時刻を待っている・駅に止まっているだけの列車は数えない（状態の文に「進路待ち」「手前で停止」「連結待ち」があるものだけ）。
    /// </summary>
    private void CheckStuck(JsonElement ai)
    {
        var live = new HashSet<string>();
        foreach (var t in ai.GetProperty("trains").EnumerateArray())
        {
            var train = t.GetProperty("train").GetString() ?? "";
            var status = t.GetProperty("status").GetString() ?? "";
            var where = t.GetProperty("where").GetString() ?? "";
            if (!Regex.IsMatch(status, "進路待ち|手前で停止|連結待ち|入換待ち")) continue;
            live.Add(train);
            if (!_waiting.TryGetValue(train, out var w) || w.Where != where) _waiting[train] = (_now, where, status);
            else
            {
                _waiting[train] = (w.Since, where, status);
                if (_now - w.Since >= StuckMinutes * 60)
                    Report("詰まり", train, $"{where} で {(int)((_now - w.Since) / 60)}分動いていません: {status}");
            }
        }
        foreach (var k in _waiting.Keys.Where(k => !live.Contains(k)).ToList()) _waiting.Remove(k);
    }

    /// <summary>決まり「出現待ち」: 現れた列車が、ほかの列車の在線・進路でふさがれて、長く始まらない。</summary>
    private void CheckAppear(JsonElement dia)
    {
        var live = new HashSet<string>();
        foreach (var a in dia.GetProperty("appear").EnumerateArray())
        {
            var train = a.GetProperty("train").GetString() ?? "";
            // 赤山町で、三郷から来る自動運転の列車を待っている列車は、着くまで長く待つのが決まり（PlayerRegistry.StandInPrefix）
            if (a.GetProperty("reason").GetString()?.StartsWith("三郷から来る自動運転の", StringComparison.Ordinal) == true) continue;
            // ほかの駅で、これから着く自動運転の列車を待っている列車も同じ（PlayerRegistry.AiArrivalPrefix）
            if (a.GetProperty("reason").GetString()?.StartsWith("自動運転の ", StringComparison.Ordinal) == true) continue;
            live.Add(train);
            if (!_appearing.TryGetValue(train, out var since)) _appearing[train] = _now;
            else if (_now - since >= AppearMinutes * 60)
                Report("出現待ち", train, $"{(int)((_now - since) / 60)}分、出現待ちのままです: {a.GetProperty("reason").GetString()}");
        }
        foreach (var k in _appearing.Keys.Where(k => !live.Contains(k)).ToList()) _appearing.Remove(k);
    }

    /// <summary>
    /// 決まり「運転整理の案」: 案を出すなら、整理が1つ以上あり、遅れの点数が縮み、縮む分が下限（weights.minGainSeconds）以上。
    /// 案は何も動かさないので、列車の動きは見ない（裏で計算する間隔は実時間で2分）
    /// </summary>
    public void ObserveAutoDispatch(JsonElement ad)
    {
        if (!ad.TryGetProperty("suggested", out var s) || s.ValueKind != JsonValueKind.True) return;
        var gain = ad.GetProperty("gainSeconds").GetDouble();
        var min = ad.GetProperty("weights").GetProperty("minGainSeconds").GetDouble();
        var changes = ad.GetProperty("changes").GetArrayLength();
        if (changes == 0 || gain < min || ad.GetProperty("scoreAfter").GetDouble() >= ad.GetProperty("scoreBefore").GetDouble())
            Report("運転整理の案", "-", $"案の中身がおかしい（整理 {changes}・縮む遅れ {gain}秒・下限 {min}秒）", once: ad.GetProperty("computedAt").ToString());
    }

    // ---- 決まり「司令員の出勤中」「退勤のあと」 ----
    // 司令員が出勤しているあいだは、番線・出発順序・走行順・抑止・接続の切りを変えるのは司令員だけ（試験では、Driver で入れた操作だけ）。
    // サーバーが自分で書いた指示を、別の処理が「司令員が入れた」と思って動く（11/29 の、走行順 → 出発順序 → 待避の番線）のを捕まえる網。
    // 列車が駅・区間を抜けて画面から消えた分は、変化に数えない。臨時停車・打ち切り・後運用の差し替え（route/stop・route/turn）は見ていない

    private const string OnDutyRule = "司令員の出勤中";
    private const string AfterLeaveRule = "退勤のあと";

    private Instructions? _lastInstructions; // 前に見た指示
    private bool _dispatcherSeen;            // この場面で一度でも司令員が出勤した
    private readonly Dictionary<(string Train, string Station), int?> _opTracks = new();       // 試験が入れた番線（null は指定を外した）
    private readonly HashSet<(string Train, string Station)> _opHolds = new();                // 試験が抑止をかけた・外した
    private readonly Dictionary<string, List<string>> _opOrders = new();                      // 駅 → 試験が入れた出発順序
    private readonly Dictionary<(string A, string B), List<string>> _opSections = new();      // 区間 → 試験が入れた走行順
    private readonly HashSet<string> _opCuts = new();                                         // 試験が切った・戻した接続の組
    private readonly HashSet<(string Train, string Station)> _opStops = new();                // 試験が停車・通過・打ち切りを入れた

    /// <summary>待避線（RouteRules.json の passingStations）。駅 → 下り・上りの待避線の番線。呼ぶ側が入れる。</summary>
    public Dictionary<string, (int Down, int Up)> LoopTracks { get; set; } = new();

    private const string PassLoopRule = "通過列車を待避線へ";

    /// <summary>
    /// 決まり「通過列車を待避線へ」: その駅を通過する列車の番線が、司令員の指示なしに待避線にならない
    /// （サーバーの判断・運転整理の案では、通過列車を待避線に入れない。入れるのは司令員が意図して入れるときだけ）。
    /// routes は列車別設定（/api/admin/routes）。試験が入れた番線・停車の変更（route/track・route/stop）は数えない。
    /// </summary>
    public void ObservePassLoop(JsonElement routes)
    {
        static string S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        foreach (var t in routes.GetProperty("trains").EnumerateArray())
        {
            var train = S(t, "train");
            var down = S(t, "direction") == "下り";
            foreach (var s in t.GetProperty("stations").EnumerateArray())
            {
                var station = S(s, "stationId");
                if (S(s, "stopType") != "通過" || !LoopTracks.TryGetValue(station, out var loop)) continue;
                if (!s.TryGetProperty("track", out var tr) || tr.ValueKind != JsonValueKind.Number || tr.GetInt32() != (down ? loop.Down : loop.Up)) continue;
                if (_opTracks.ContainsKey((train, station)) || _opStops.Contains((train, station))) continue;
                Report(PassLoopRule, train, $"{S(s, "name")} を通過する {train} の番線が、司令員の指示なしに待避線（{tr.GetInt32()}番線）になった（番線の決め方: {S(s, "source")}）", once: $"{train}|{station}");
            }
        }
    }

    /// <summary>司令員の出勤・退勤を見張るか（一度でも出勤したら、そのあとずっと）。見張る間だけ、呼ぶ側が列車別設定を読んで渡す。</summary>
    public bool WatchesDispatch => _dispatcherSeen;

    /// <summary>出勤者の一覧（/api/tid/crew/role-attendance）の、司令員の人数。</summary>
    public static int DispatcherCount(JsonElement roleAttendance) =>
        roleAttendance.GetProperty("roles").EnumerateArray()
            .Where(r => r.GetProperty("role").GetString() == "司令員")
            .Select(r => r.GetProperty("people").GetArrayLength()).FirstOrDefault();

    /// <summary>試験が入れた操作（Driver.PostAsync）。この操作で変わったものは、決まり「司令員の出勤中」で数えない。</summary>
    public void NoteOperation(string path, JsonElement body)
    {
        string S(string name) => body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        List<string> Trains() => body.TryGetProperty("trains", out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : new();
        _lastOpAt = _now; // 決まり「見込みの線が飛ぶ」は、操作の直後を見ない
        switch (path)
        {
            case "route/track":
                _opTracks[(S("train"), S("station"))] = body.TryGetProperty("track", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : null;
                break;
            case "route/hold": _opHolds.Add((S("train"), S("station"))); break;
            case "route/stop": _opStops.Add((S("train"), S("station"))); break;
            case "route/order": _opOrders[S("station")] = Trains(); break;
            case "route/section-order": _opSections[SectionKey(S("a"), S("b"))] = Trains(); break;
            case "route/connection": _opCuts.Add(S("key")); break;
            // ロープレ時刻の設定は、手で入れた指示をまとめて消す（数え直す）
            case "clock" when body.TryGetProperty("time", out _): _lastInstructions = null; break;
        }
    }

    /// <summary>
    /// 決まり「司令員の出勤中」: 出勤中に、試験が入れていない番線・出発順序・走行順・抑止・接続の切りの変化がない。
    /// 決まり「退勤のあと」: 出勤していた司令員が退勤したあとも、同じ変化を記録に出す（退勤したときの決まりを決めるための記録）。
    /// routes は列車別設定（/api/admin/routes）、dia はダイヤグラム（/api/admin/diagram。出発順序・走行順・接続待ち）。
    /// </summary>
    public void ObserveDispatch(bool onDuty, JsonElement routes, JsonElement dia)
    {
        if (onDuty) _dispatcherSeen = true;
        if (!_dispatcherSeen) return;
        var now = Instructions.Read(routes, dia);
        if (_lastInstructions is { } prev) CompareInstructions(prev, now, onDuty ? OnDutyRule : AfterLeaveRule);
        _lastInstructions = now;
    }

    private void CompareInstructions(Instructions prev, Instructions now, string rule)
    {
        // 番線・抑止（列車ごとの、まだ扱いを終えていない駅。抜けた駅は列車別設定から消えるので、両方にある駅だけ比べる）
        foreach (var (key, cur) in now.Stations)
        {
            var (train, station) = key;
            var mine = _opTracks.TryGetValue(key, out var want);
            // 待避の番線（出発順序で後ろの列車を待避の番線へ移す処理・自動の待避）。番線を決めた最初から待避の番線になるので、前の値と比べずに見る
            if (cur.Source == "待避" && !mine && (!prev.Stations.TryGetValue(key, out var pp) || pp.Source != "待避"))
                Report(rule, train, $"{cur.Name}の番線が、待避の番線（{cur.Track}番線）にされました", once: $"待避|{train}|{station}");
            if (!prev.Stations.TryGetValue(key, out var p)) continue;
            if (p.Track is { } a && cur.Track is { } b && a != b && !(mine && want == b))
                Report(rule, train, $"{cur.Name}の番線が {a}番線 → {b}番線（{cur.Source}）", once: $"番線|{train}|{station}|{b}");
            if (p.Source == "集中" && cur.Source != "集中" && !(mine && want == null))
                Report(rule, train, $"{cur.Name}の番線の指示が消えました（{cur.Track?.ToString() ?? "-"}番線・{cur.Source}）", once: $"指示消え|{train}|{station}");
            if (cur.Source == "集中" && p.Source != "集中" && !mine)
                Report(rule, train, $"{cur.Name}に番線の指示（{cur.Track}番線）が入りました", once: $"指示入り|{train}|{station}");
            if (p.Held != cur.Held && !_opHolds.Contains(key))
                Report(rule, train, $"{cur.Name}の抑止が{(cur.Held ? "かかりました" : "外れました")}", once: $"抑止|{train}|{station}|{cur.Held}");
        }

        // 出発順序（駅・向きごと）
        foreach (var key in prev.Orders.Keys.Union(now.Orders.Keys))
        {
            var seen = now.OrderSeen.GetValueOrDefault(key.Station) ?? new();
            var before = (prev.Orders.GetValueOrDefault(key) ?? new()).Where(seen.Contains).ToList();
            var after = now.Orders.GetValueOrDefault(key) ?? new();
            if (after.SequenceEqual(before)) continue;
            if (_opOrders.TryGetValue(key.Station, out var exp) && SameOrder(after, exp)) continue;
            // 試験が入れた走行順と同じ並びなら、走行順からサーバーがそろえたもの（RouteEngine.SyncOrders）
            var synced = after.Count > 0 && _opSections.Values.Any(s => SameOrder(after, s)) ? "（試験が入れた走行順と同じ並び。走行順からそろえたもの）" : "";
            var name = now.StationNames.GetValueOrDefault(key.Station) ?? prev.StationNames.GetValueOrDefault(key.Station) ?? key.Station;
            Report(rule, after.FirstOrDefault() ?? before.FirstOrDefault() ?? "-", $"{name} {key.Dir}の出発順序が {Show(before)} → {Show(after)}{synced}",
                once: $"順序|{key.Station}|{key.Dir}|{Show(after)}");
        }

        // 走行順（単線区間ごと）
        foreach (var key in prev.Sections.Keys.Union(now.Sections.Keys))
        {
            var seen = now.SectionSeen.GetValueOrDefault(key) ?? new();
            var before = (prev.Sections.GetValueOrDefault(key) ?? new()).Where(seen.Contains).ToList();
            var after = now.Sections.GetValueOrDefault(key) ?? new();
            if (after.SequenceEqual(before)) continue;
            if (_opSections.TryGetValue(key, out var exp) && SameOrder(after, exp)) continue;
            var name = now.SectionNames.GetValueOrDefault(key) ?? prev.SectionNames.GetValueOrDefault(key) ?? $"{key.A}〜{key.B}";
            Report(rule, after.FirstOrDefault() ?? before.FirstOrDefault() ?? "-", $"{name}の走行順が {Show(before)} → {Show(after)}",
                once: $"走行順|{key.A}|{key.B}|{Show(after)}");
        }

        // 接続の切り（接続待ちの一覧に両方とも出ている組だけ）
        foreach (var (key, label) in now.Connections)
        {
            if (!prev.Connections.ContainsKey(key) || prev.Cuts.Contains(key) == now.Cuts.Contains(key) || _opCuts.Contains(key)) continue;
            Report(rule, "-", $"接続（{label}）を{(now.Cuts.Contains(key) ? "切りました" : "戻しました")}", once: $"接続|{key}|{now.Cuts.Contains(key)}");
        }

        static string Show(List<string> l) => l.Count == 0 ? "（なし）" : string.Join(" → ", l);
    }

    /// <summary>list の列車が、みな order にいて、order と同じ順に並んでいるか。</summary>
    private static bool SameOrder(List<string> list, List<string> order)
    {
        var idx = list.Select(t => order.IndexOf(t)).ToList();
        return idx.All(i => i >= 0) && idx.Zip(idx.Skip(1)).All(p => p.First < p.Second);
    }

    private static (string, string) SectionKey(string a, string b) => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

    /// <summary>ある時点の指示（司令員が入れられるもの）。</summary>
    private sealed class Instructions
    {
        public readonly Dictionary<(string Train, string Station), (int? Track, string Source, bool Held, string Name)> Stations = new();
        public readonly Dictionary<(string Station, string Dir), List<string>> Orders = new();
        public readonly Dictionary<string, HashSet<string>> OrderSeen = new();   // 駅 → 出発順序の画面に出ている列車（順序に入っていなくても）
        public readonly Dictionary<string, string> StationNames = new();
        public readonly Dictionary<(string A, string B), List<string>> Sections = new();
        public readonly Dictionary<(string A, string B), HashSet<string>> SectionSeen = new();
        public readonly Dictionary<(string A, string B), string> SectionNames = new();
        public readonly Dictionary<string, string> Connections = new();          // 接続の組 → 表示
        public readonly HashSet<string> Cuts = new();

        public static Instructions Read(JsonElement routes, JsonElement dia)
        {
            static string S(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var x = new Instructions();
            foreach (var t in routes.GetProperty("trains").EnumerateArray())
            foreach (var s in t.GetProperty("stations").EnumerateArray())
                x.Stations[(S(t, "train"), S(s, "stationId"))] = (s.GetProperty("track").ValueKind == JsonValueKind.Number ? s.GetProperty("track").GetInt32() : null,
                    S(s, "source"), s.TryGetProperty("held", out var h) && h.ValueKind == JsonValueKind.True, S(s, "name"));

            foreach (var o in dia.GetProperty("orders").EnumerateArray())
            {
                var station = S(o, "station");
                x.StationNames[station] = S(o, "name");
                var trains = o.GetProperty("trains").EnumerateArray().ToList();
                x.OrderSeen[station] = trains.Select(t => S(t, "train")).ToHashSet();
                foreach (var g in trains.Where(t => t.GetProperty("index").GetInt32() >= 0).GroupBy(t => S(t, "direction")))
                    x.Orders[(station, g.Key)] = g.OrderBy(t => t.GetProperty("index").GetInt32()).Select(t => S(t, "train")).ToList();
            }

            foreach (var sec in dia.GetProperty("sections").EnumerateArray())
            {
                var key = SectionKey(S(sec, "a"), S(sec, "b"));
                x.SectionNames[key] = S(sec, "name");
                var trains = sec.GetProperty("trains").EnumerateArray().ToList();
                x.SectionSeen[key] = trains.Select(t => S(t, "train")).ToHashSet();
                var fixedOrder = trains.Where(t => t.GetProperty("index").GetInt32() >= 0).OrderBy(t => t.GetProperty("index").GetInt32()).Select(t => S(t, "train")).ToList();
                if (fixedOrder.Count > 0) x.Sections[key] = fixedOrder;
            }

            foreach (var c in dia.GetProperty("connections").GetProperty("rows").EnumerateArray())
            {
                var key = S(c, "key");
                x.Connections[key] = $"{S(c, "station")} {S(c, "waiter")} の {S(c, "feeder")} 待ち";
                if (c.GetProperty("cut").GetBoolean()) x.Cuts.Add(key);
            }
            return x;
        }
    }

    private readonly HashSet<string> _absentNotes = new(); // 出来事の記録のうち「司令員不在」の行

    /// <summary>出来事の記録（/api/admin/state の log。新しい100件）から、「司令員不在」で自動にしたことの行を集める。</summary>
    public void ObserveEvents(JsonElement state)
    {
        foreach (var l in state.GetProperty("log").EnumerateArray())
            if (l.GetProperty("message").GetString() is { } m && m.Contains("司令員不在")) _absentNotes.Add(m);
    }

    /// <summary>退勤のあとの変化のうち、詰まり（互いに待つ形）を司令員不在の自動でほどいたもの。破りにしない（結果には出す）。</summary>
    public List<Violation> Excused { get; } = new();

    /// <summary>
    /// 決まり「退勤のあと」の例外: 退勤したら残った指示はそのまま残すが、詰まり（互いに待つ形）を司令員不在の自動でほどくのは破りにしない
    /// （ユーザーが決めた。2026-11-30）。ほどいたときは、出来事の記録に「自動（手当ての名前）: 何をしたか（司令員不在。訳）」の形で、
    /// 列番・駅（接続なら組）が出る（手当てはみな RouteEngine.ResolveJams から。名前は InstructionSource・RouteEngine.JamRules）:
    /// ・詰まりの番線の取消（UndoStuckTrackChange）: 「番線変更: 列番 駅 …」
    /// ・詰まりの接続の切り（RouteEngine.Connections。詰まりの形のほか、相手の遅れ見込みが待つ上限（10分）を超えて切ったものも同じ文）:
    ///   「接続: 駅 待つ列車 の 受ける列車 待ちを自動で切りました」
    /// ・手動進路の取消（RouteEngine.ManualHold。互いに待つ形のほか、後ろの列車が30秒待ち続けて外したものも同じ文）: 「抑止: 列番 駅 の…抑止（手動進路の取消で入れたもの）を自動で外しました」
    /// 出来事の記録の画面の分（新しい100件）は、見張っている間に <see cref="ObserveEvents"/> で集め、ファイルの分は走り終えてから <see cref="CheckRecords"/> で足す。
    /// </summary>
    public void ExcuseUnstuck()
    {
        var lines = _absentNotes;
        foreach (var v in Violations.Where(v => v.Rule == AfterLeaveRule).ToList())
        {
            var label = Regex.Match(v.Text, "^接続（(.+?)）").Groups[1].Value;
            var station = Regex.Match(v.Text, "^(.+?)の(番線|抑止が外れました)").Groups[1].Value; // 抑止: 手動進路の取消の抑止を外した（RouteEngine.ManualHold）
            // 番線・抑止の記録は「番線変更: 列番 駅 …」「抑止: 列番 駅 の…」。列番そのもの（777 が 1777・回777 に当たらない）と、その直後の駅で見る
            var trainAt = new Regex($@"(?:^|[\s:])(?:{Regex.Escape(v.Train)})\s+{Regex.Escape(station)}(?=\s|$)");
            var hit = label.Length > 0 ? lines.Any(l => l.Contains(label.Replace(" 待ち", ""))) // 記録は「駅 待つ列車 の 受ける列車 待ちを自動で切りました」
                : station.Length > 0 && v.Train.Length > 0 && lines.Any(l => trainAt.IsMatch(l));
            if (!hit) continue;
            Violations.Remove(v);
            Excused.Add(v);
        }
    }

    /// <summary>走り終えたあとの確かめ。ロープレ時刻が一度も読めなかったら、決まりを1つも見ていないので破りにする。</summary>
    public void Finish()
    {
        if (!_timeRead) Report(BadTimeRule, "-", "ロープレ時刻（gameTime）が一度も読めませんでした。決まりを見ていません", once: "時刻");
        // 決まり「見込みの線が飛ぶ」の、破りにしない大きさのもの（数えるだけ。ふだんより増えていないかの目安）
        if (_smallJumps.Count > 0)
        {
            Counts.Add($"見込みの線が {JumpNoteMinutes:0}〜{JumpMinutes:0}分飛んだ（操作していない時）: {_smallJumps.Count}回{(_smallJumps.Count >= 30 ? "以上" : "")}");
            foreach (var j in _smallJumps.Take(10)) Counts.Add($"  {j}");
        }
    }

    /// <summary>
    /// 数えて結果に出すだけのもの（破りにしない）。決まり「遅れで消した」「ダイヤどおりで順を外した」の数と中身。
    /// 結果（標準出力と violations.txt）に「（数）」として出す。
    /// </summary>
    public List<string> Counts { get; } = new();

    /// <summary>
    /// 決まり「エラー」: サーバーの記録に、エラー・例外が出ていない。
    /// 決まり「遅れで消した」（数えるだけ）・「詰まりで消した」（破り）も、サーバーの記録の警告から見る。
    /// </summary>
    public void CheckServerLog(string log)
    {
        var lines = log.Split('\n');
        var late = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            // 遅れた自動運転列車を消した（AiTrains.RemoveIfLate。司令員不在で、ダイヤからの遅れが10分を超えた）。警告の本文は
            // 「遅れた自動運転列車を消しました: にぎやかし: 列番 は n分遅れたので消しました（司令員不在。…。消したときの状態: 「状態」）」
            if (lines[i].Contains("遅れた自動運転列車を消しました"))
            {
                var removed = lines[i].Trim();
                var train = Regex.Match(removed, @"にぎやかし: (\S+) は").Groups[1].Value;
                var minutes = Regex.Match(removed, @" は (\d+)分遅れたので").Groups[1].Value;
                var status = Regex.Match(removed, @"消したときの状態: 「(.*)」）\s*$").Groups[1].Value;
                // 決まり「遅れで消した」: 遅れて消すのは決まりどおりの動きなので、数えて結果に出すだけ（司令員不在の場面で、消した本数がふだんより増えていないかの目安）
                late.Add($"{(train.Length > 0 ? train : "-")}（{minutes}分遅れ・{(status.Length > 0 ? status : "状態不明")}）");
                // 決まり「詰まりで消した」: 消したときに、進路待ち・信号の手前で止まっていた（止まったまま遅れて消えた＝詰まりのほどきでもほどけなかった形）。
                // 消すと決まり「詰まり」に出なくなるので、消して先へ進んでも破りにする
                // ロープレ時刻を飛ばしたために消えた列車は、詰まりではない（飛ばした瞬間に信号の手前にいただけ）。飛ばした分を引いた遅れが、消す決まりの
                // 10分以内なら、飛ばす前は遅れて消える列車ではなかった。飛ばしたあとに詰まって消えた列車は、遅れが10分台なので、ここには入らない（区別できるように、25分より大きく飛ばしたときだけ）
                var byJump = double.TryParse(minutes, out var m) && _clockJumps.Any(j => j > 25 && Math.Abs(m - j) <= 10);
                if (!byJump && Regex.IsMatch(status, "進路待ち|の手前で停止"))
                    Report("詰まりで消した", train.Length > 0 ? train : "-", removed.Length > 200 ? removed[..200] : removed, once: removed);
                continue;
            }
            // 運転整理の案の計算の失敗は、警告（warn）で出す（AutoDispatchService）
            if (!Regex.IsMatch(lines[i], @"^\s*(fail|crit):|Unhandled exception") && !lines[i].Contains("運転整理の案の計算に失敗")) continue;
            var text = (i + 1 < lines.Length ? lines[i + 1] : lines[i]).Trim();
            Report("エラー", "-", text.Length > 200 ? text[..200] : text, once: text);
        }
        if (late.Count > 0) Counts.Add($"遅れで消した {late.Count}本: {string.Join("、", late)}");
    }

    /// <summary>
    /// 走り終えたあと、サーバーの記録のファイル（進路の記録 logs/routes-*.log・出来事の記録 logs/incidents-*.log）を読む。
    /// ・出来事の記録の「司令員不在」の行を集める（<see cref="ExcuseUnstuck"/> が使う。画面の記録は新しい100件しか読めないので、ファイルからも）
    /// ・plain（何も操作しないダイヤどおりの場面）なら、決まり「ダイヤどおりで順を外した」を数える
    /// </summary>
    public void CheckRecords(string routeLog, string incidentLog, bool plain)
    {
        foreach (var (_, body) in RecordLines(incidentLog))
            if (body.Contains("司令員不在")) _absentNotes.Add(body);
        if (!plain) return;

        // 決まり「ダイヤどおりで順を外した」（数えるだけ。今は破りにしない）: 何も操作しないのに、サーバーが
        // ・詰まりの手当てを効かせた（RouteEngine.ResolveJams の記録「自動（手当ての名前）: 何をしたか（司令員不在。訳）」。
        //   待ちの外しは進路の記録、指示を変えるもの（番線の取消・接続の切り・抑止の外し）は出来事の記録に出る）
        // ・ダイヤで先の列車より先に出発させた（RouteEngine.NoteDepartAhead の進路の記録「順序の確認: 列番 駅（ダイヤ …）を、ダイヤで先の …より先に出発（自動）。…」）
        // ダイヤどおりなら詰まらないはず（ユーザーの考え）を確かめるための数。0 でなければ、どの列車・どの手当てかを並べる
        var fixes = new List<string>();
        var ahead = new List<string>();
        foreach (var (time, body) in RecordLines(routeLog).Concat(RecordLines(incidentLog)))
        {
            if (Regex.Match(body, @"^自動（([^）]+)）: (.+)$") is { Success: true } m)
                fixes.Add($"{time} {m.Groups[1].Value}: {Cut(m.Groups[2].Value)}");
            else if (body.StartsWith("順序の確認: ", StringComparison.Ordinal) && body.Contains("より先に出発（自動）"))
                ahead.Add($"{time} {Cut(body["順序の確認: ".Length..])}");
        }
        Counts.Add($"ダイヤどおりで順を外した: 詰まりの手当て {fixes.Count}回・順序の確認（自動） {ahead.Count}回");
        foreach (var f in fixes.Take(30)) Counts.Add($"  手当て {f}");
        if (fixes.Count > 30) Counts.Add($"  （手当て ほかに {fixes.Count - 30}件）");
        foreach (var a in ahead.Take(30)) Counts.Add($"  順序の確認 {a}");
        if (ahead.Count > 30) Counts.Add($"  （順序の確認 ほかに {ahead.Count - 30}件）");

        static string Cut(string s) => s.Length > 180 ? s[..180] + "…" : s;
    }

    /// <summary>
    /// 記録のファイルの行を（ロープレ時刻, 本文）にする。
    /// 進路の記録は「実際の日付 実際の時刻 ロープレ時刻 本文」、出来事の記録は「実際の日付 実際の時刻 [ロープレ時刻] 本文」。
    /// </summary>
    private static IEnumerable<(string Time, string Body)> RecordLines(string text)
    {
        foreach (var raw in text.Split('\n'))
            if (Regex.Match(raw.TrimEnd('\r'), @"^\S+ \S+ \[?([0-9:]+|--:--:--)\]? (.*)$") is { Success: true } m)
                yield return (m.Groups[1].Value, m.Groups[2].Value);
    }

    private void Report(string rule, string train, string text, string? once = null)
    {
        if (!_reported.Add((rule, once ?? train))) return;
        Violations.Add(new Violation(rule, _nowText, train, text));
    }

    /// <summary>「hh:mm」「hh:mm:ss」をその日の秒にする。読めなければ false。</summary>
    public static bool TryParseTime(string text, out double sec)
    {
        sec = 0;
        var p = text.Split(':');
        if (p.Length < 2 || !int.TryParse(p[0], out var h) || !int.TryParse(p[1], out var m)) return false;
        sec = h * 3600 + m * 60 + (p.Length > 2 && int.TryParse(p[2], out var s) ? s : 0);
        return true;
    }
}

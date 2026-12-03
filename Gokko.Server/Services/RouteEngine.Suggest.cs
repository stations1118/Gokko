using System.Diagnostics;
using Gokko.Common;

namespace Gokko.Server.Services;

// 運転整理の案（段階2。案を出すだけで、何も動かさない）。
// ・整理の候補（単線区間の行き違いの順番・駅の出発順序（待避を足す・やめる）・着発線）を作り、
//   それぞれを仮の指示（RouteEngine.WhatIf.cs）として見込みの線で先まで走らせ、遅れの点数が一番小さくなる案を探す
// ・一番よい1つを仮に入れて、もう一度候補を作って試す、を MaxRounds 回まで（欲張りのやり方）
// ・1回のロックで、いまの点数と、時間の許す数の候補を試す（何秒もロックを持つと進路が止まるので、1回は数十ミリ秒まで）
// ・点数の重みは AutoDispatchOptions（appsettings の Gokko:AutoDispatch）で変えられる
public sealed partial class RouteEngine
{
    /// <summary>整理の1つ。Kind は「走行順」「出発順序」「番線」。入れるときは司令員の操作と同じもの（SetSectionOrder・SetOrder・SetTrack）を呼ぶ。</summary>
    public sealed record DispatchChange(string Kind, string Station, string? Station2, Dir? Dir, string Train, string? Other,
        int? Track, IReadOnlyList<string>? Order, string Label)
    {
        public string Key => Kind switch
        {
            "走行順" => $"走行順:{WhatIf.SectionKey(Station, Station2!)}",
            "出発順序" => $"出発順序:{Station}:{Dir}",
            _ => $"番線:{Train}:{Station}"
        };

        public void ApplyTo(WhatIf w)
        {
            switch (Kind)
            {
                case "走行順": w.SectionOrders[WhatIf.SectionKey(Station, Station2!)] = Order!; break;
                case "出発順序": w.Orders[(Station, Dir!.Value)] = Order!; break;
                default: w.Tracks[(Train, Station)] = Track!.Value; break;
            }
        }
    }

    /// <summary>最後に計算した案（画面・API が読む。作ったあとは書き換えない）。</summary>
    private volatile object _suggestion = new { status = "まだ計算していません" };
    private string _suggestionNote = "";

    /// <summary>最後に計算した運転整理の案。</summary>
    public object SuggestionView() => _suggestion;

    /// <summary>
    /// 遅れの点数（重みつきの秒）と、列車ごとの遅れ（重みなしの秒）。
    /// 停車駅ごとの着の遅れの合計（Measure が「終着の着」なら、見込みの線の最後の駅の着だけ）。遅れ = 見込みの着 − ダイヤの着（早着は 0）。
    /// もう着いている駅・始発駅は数えない。ダイヤのない列車は数えない。ユーザーの列車は UserTrainWeight 倍。_lock の中で呼ぶ
    /// </summary>
    private (double Score, Dictionary<string, double> PerTrain) DelayScore(Dictionary<TrainRun, PlanResult> plans, DateTime now, AutoDispatchOptions o)
    {
        var nowSec = NowSec();
        var speed = ClockSpeed;
        var per = new Dictionary<string, double>();
        double total = 0;
        var terminalOnly = o.Measure == AutoDispatchOptions.MeasureTerminal;
        foreach (var (r, p) in plans)
        {
            if (r.Dia == null) continue;
            double sum = 0, last = 0;
            foreach (var s in r.Stations)
            {
                if (s.Done || s.IsStart || r.Front == s.Zone || IsCutOff(r, s)) continue;
                if (!terminalOnly && s.StopType == "通過" && !s.Terminal && !IsTurnbackTrack(r, s)) continue;
                if (!p.ArrAt.TryGetValue(s.Zone, out var at) || DiaDaySec(r, s.St.Id, depart: false) is not { } da) continue;
                var delay = Math.Max(0, nowSec + (at - now).TotalSeconds * speed - da);
                sum += delay;
                last = delay;
            }
            if (terminalOnly) sum = last;
            per[r.Train] = sum;
            var weight = IsAiRun(r) ? 1 : o.UserTrainWeight;
            total += sum * weight;

            // 折返（後運用）: 終点に遅れて着けば、折り返して走る列車も遅れて出る。その列車の遅れも数える（重みは折り返す前の列車と同じ）
            if (o.CountTurnback && TurnbackDelay(r, p, now, o) is { } tb)
            {
                per[tb.Train] = per.GetValueOrDefault(tb.Train) + tb.Seconds;
                total += tb.Seconds * weight;
            }
        }
        return (total, per);
    }

    /// <summary>
    /// 折返（後運用）の遅れ。終点に着く見込み ＋ 折り返しの最短の時間（TurnbackMinSeconds）が、後運用のダイヤの発より遅ければ、その分だけ後運用が遅れて出るとみる。
    /// 数えるのは、後運用の列車の、線区の中の停車駅の数だけ（Measure が「終着の着」なら1回）。遅れは途中で取り戻さないとみる。
    /// まだ走っていない後運用だけ（もう走っていれば、その列車の見込みの線で数える）。打ち切り・直接折返・途中折返しの列車は数えない
    /// </summary>
    private (string Train, double Seconds)? TurnbackDelay(TrainRun r, PlanResult p, DateTime now, AutoDispatchOptions o)
    {
        if (r.Dia == null || _data.Turns.TurnOf(r.Dia) is not { Kind: "折返", Number: { Length: > 0 } number }) return null;
        if (RunByTrain(number) != null || _data.Turns.DirectOf(r.Dia.Number) != null || _data.DiaOf(number) is not { } nd) return null;
        if (r.Dia.TerminalId is not { } turn || r.Stations.FirstOrDefault(s => s.St.Id == turn) is not { } ts || ts.Done || IsCutOff(r, ts)) return null;
        if (PlanEnd(r) is { } end && end != ts.Zone) return null;
        if (!p.ArrAt.TryGetValue(ts.Zone, out var at)) return null;
        var i = nd.Stops.FindIndex(s => s.StationId == turn);
        if (i < 0 || DiaTime.DaySec(nd.Stops[i].Dep) is not { } dep) return null;
        var arr = NowSec() + (at - now).TotalSeconds * ClockSpeed;
        var delay = arr + o.TurnbackMinSeconds - dep;
        if (delay <= 0) return null;
        var stops = o.Measure == AutoDispatchOptions.MeasureTerminal ? 1
            : nd.Stops.Skip(i + 1).Count(s => s.StationId is { } sid && _data.Line.ZoneOfStation(sid) >= 0 && s.Stop != "通");
        return stops > 0 ? (number, delay * stops) : null;
    }

    private static bool IsAiRun(TrainRun r) => r.ConnId.StartsWith(PlayerRegistry.AiPrefix);

    /// <summary>見込みの線で、この先の駅の着の遅れのうち一番大きいもの（秒）。候補を遅れている列車にしぼるのに使う。</summary>
    private double MaxDelayAhead(TrainRun r, PlanResult p, DateTime now)
    {
        if (r.Dia == null) return 0;
        var nowSec = NowSec();
        var speed = ClockSpeed;
        double max = 0;
        foreach (var s in r.Stations)
        {
            if (s.Done || s.IsStart || !p.ArrAt.TryGetValue(s.Zone, out var at) || DiaDaySec(r, s.St.Id, depart: false) is not { } da) continue;
            max = Math.Max(max, nowSec + (at - now).TotalSeconds * speed - da);
        }
        return max;
    }

    /// <summary>その駅での番線（試算の番線 ＞ 決まった番線 ＞ ダイヤの番線）。分からなければ null。</summary>
    private int? TrackAt(TrainRun r, StationRun s) =>
        WhatIfTrack(r, s.St.Id) ?? s.Track ?? r.Dia?.Stops.FirstOrDefault(x => x.StationId == s.St.Id)?.Track;

    /// <summary>
    /// 整理の候補。仮の指示を重ねた状態（WithWhatIf の中）で呼ぶ。plans はその状態の見込みの線。
    /// どれも、かかわる列車のどちらかが MinDelaySeconds 以上遅れていて、かかわる駅に HorizonMinutes 以内に着く（出る）ものだけ
    /// </summary>
    /// <summary>列車の両数（AiTrains が渡す。自動運転列車を出すときと同じ表）。渡されていなければ両数は見ない。</summary>
    public Func<string, int>? CarsOfTrain { get; set; }

    /// <summary>停止位置目標の表（AiTrains が渡す）。番線に入りきるかを、その番線の一番長い停目で見る。渡されていなければ両数は見ない。</summary>
    public StopMarkers? StopMarkerTable { get; set; }

    /// <summary>ダイヤ（Timetable.json）で、駅・向き・番線ごとに、その番線を使う列車の使い方。</summary>
    private sealed record TrackUse(bool Passenger, string Stop, bool Ends);

    private Dictionary<(string Station, Dir Dir, int Track), List<TrackUse>> DiaTrackUses()
    {
        var uses = new Dictionary<(string, Dir, int), List<TrackUse>>();
        foreach (var t in _data.Dia.Values)
        {
            if (TrainInfo(t.Number) is not { } info) continue;
            foreach (var (sid, (stop, track)) in t.Stations)
                if (track is { } k)
                    (uses.TryGetValue((sid, info.Dir, k), out var l) ? l : uses[(sid, info.Dir, k)] = new())
                        .Add(new TrackUse(t.Type != "回送" && !IsSignalYard(sid), stop, t.TerminalId == sid));
        }

        return uses;
    }

    private Dictionary<string, string>? _diaStationNames;

    /// <summary>信号場か（江ノ原信号場。客を乗せない。営業列車は本線を通過し、そこで始発・終着になる列車はそこでは回送）。</summary>
    private bool IsSignalYard(string stationId) => _data.Stations.TryGetValue(stationId, out var st) && st.Name.EndsWith("信号場");

    /// <summary>時刻表での駅名（停止位置目標の表はこの名前。江ノ原信号場 → 江原検）。</summary>
    private string DiaStationName(StationDef st) =>
        (_diaStationNames ??= _data.BaseDia.Values.SelectMany(d => d.Stops).Where(x => x.StationId != null)
            .GroupBy(x => x.StationId!).ToDictionary(g => g.Key, g => g.First().Name)).GetValueOrDefault(st.Id, st.Name);

    /// <summary>
    /// 番線を変える候補にしてよいか。ダイヤで、同じ向きで同じ使い方をする列車がその番線を使っているときだけ。
    /// ・信号場（江ノ原信号場）: 営業列車は本線を通過するだけなので、番線を変えない。信号場で始発・終着になる列車は、
    ///   列番が営業列車（江原検発の急行・1241 など）でも信号場では回送なので、回送として下の決まりで見る
    /// ・通過する列車: ダイヤで通過するか、止まって先へ出る列車が使う番線（営業列車は、ダイヤで営業列車が使う番線だけ）
    /// ・止まる列車: ダイヤで止まる列車が使う番線で、終着かどうかが同じ（先へ出る列車を折返用の番線に入れない。日野森1番の上りなど）。
    ///   客を乗せる列車（回送でなく、停車）は、ダイヤで客を乗せて止まる列車が使う番線だけ（ホームのない通過線を外す。赤山町2番など）。
    ///   両数は、停止位置目標の表で、その番線の一番長い停目以下（入りきらない番線を外す。赤山町2番の上りは4両まで）。表にない番線は見ない
    /// </summary>
    private bool TrackFitsDia(TrainRun r, StationRun s, int track, Dictionary<(string Station, Dir Dir, int Track), List<TrackUse>> uses)
    {
        if (!uses.TryGetValue((s.St.Id, r.Dir, track), out var list)) return false;
        var yard = IsSignalYard(s.St.Id);
        var deadhead = r.Type == "回送" || (yard && (s.Terminal || s.IsStart));
        if (yard && !deadhead) return false;
        if (s.StopType == "通過" && !s.IsStart)
        {
            // 通過列車は待避線に入れない（待避線に入ると、追い越すはずの列車の後ろにつく。入れるのは司令員が意図して入れるときだけ）。
            // ダイヤで通過列車が使う番線があれば、その番線だけ（止まる列車が使う番線へは回さない）
            if (_data.PassingStations.TryGetValue(s.St.Id, out var ps) && ps.TrackFor(r.Dir) == track) return false;
            var passed = uses.Where(kv => kv.Key.Station == s.St.Id && kv.Key.Dir == r.Dir && kv.Value.Any(u => u.Stop == "通過")).Select(kv => kv.Key.Track).ToHashSet();
            if (passed.Count > 0) return passed.Contains(track) && list.Any(u => u.Stop == "通過" && (deadhead || u.Passenger));
            return list.Any(u => (u.Stop == "通過" || !u.Ends) && (deadhead || u.Passenger));
        }
        var passenger = !deadhead && s.StopType == "停車";
        if (!list.Any(u => u.Stop != "通過" && u.Ends == s.Terminal && (!passenger || (u.Passenger && u.Stop == "停車")))) return false;
        return CarsOfTrain is not { } carsOf || StopMarkerTable?.Find(r.Dir, DiaStationName(s.St), track.ToString()) is not { Markers.Count: > 0 } e
            || e.Markers.Max(m => m.Cars) >= carsOf(r.Train);
    }

    private List<DispatchChange> SuggestCandidates(DateTime now, Dictionary<TrainRun, PlanResult> plans, AutoDispatchOptions o)
    {
        var list = new List<DispatchChange>();
        var horizon = now.AddSeconds(o.HorizonMinutes * 60 / ClockSpeed);
        var delayed = plans.Where(kv => MaxDelayAhead(kv.Key, kv.Value, now) >= o.MinDelaySeconds).Select(kv => kv.Key).ToHashSet();
        if (delayed.Count == 0) return list;
        bool Soon(TrainRun r, int zone, bool dep) =>
            plans.TryGetValue(r, out var p) && (dep ? p.DepAt : p.ArrAt).TryGetValue(zone, out var t) && t <= horizon;
        string Name(string id) => _data.Line.StationName(id);

        // ---- 単線区間の行き違いの順番（向きの違う、隣り合う2本を入れ替える） ----
        foreach (var (a, b) in _data.SingleTrackSections)
        {
            if (string.CompareOrdinal(a, b) > 0 && _data.SingleTrackSections.Contains((b, a))) continue; // 同じ区間を2回見ない
            if (EffectiveSectionOrder(a, b) is not { Count: >= 2 } order) continue;
            for (var i = 0; i < Math.Min(order.Count - 1, o.MaxPairsPerPlace); i++)
            {
                if (RunByTrain(order[i]) is not { } x || RunByTrain(order[i + 1]) is not { } y || x.Dir == y.Dir) continue;
                if (!delayed.Contains(x) && !delayed.Contains(y)) continue;
                // それぞれが区間に入る駅（まだ区間に入っていない・出発の進路を取っていない）
                var ex = SectionEntry(x, a, b);
                var ey = SectionEntry(y, a, b);
                if (ex == null || ey == null || ex.Depart == GroupState.Requested || ey.Depart == GroupState.Requested) continue;
                if (!Soon(x, ex.Zone, true)) continue;
                // 入れ替えると、x は区間に入る駅で y を待つ。そこに y が x と別の番線で入れなければ、お互いに動けなくなる
                if (y.Stations.FirstOrDefault(s => s.St.Id == ex.St.Id && !s.Done) is not { } yAt) continue;
                if (TrackAt(x, ex) is not { } xt || TrackAt(y, yAt) is not { } yt || xt == yt) continue;
                var swapped = order.ToList();
                (swapped[i], swapped[i + 1]) = (swapped[i + 1], swapped[i]);
                list.Add(new DispatchChange("走行順", a, b, null, y.Train, x.Train, null, swapped,
                    $"{Name(a)}〜{Name(b)} の走行順: {y.Train} を {x.Train} より先に（{x.Train} は{Name(ex.St.Id)}{xt}番線で待つ）"));
            }
        }

        // ---- 駅の出発順序（同じ向きの、隣り合う2本を入れ替える。待避を足す・やめる） ----
        foreach (var station in _data.ControlStations)
        foreach (var dir in new[] { Dir.Down, Dir.Up })
        {
            if (EffectiveOrder(station.Id, dir) is not { Count: >= 2 } order) continue;
            for (var i = 0; i < Math.Min(order.Count - 1, o.MaxPairsPerPlace); i++)
            {
                if (RunByTrain(order[i]) is not { } p || RunByTrain(order[i + 1]) is not { } q || p.Dir != dir || q.Dir != dir) continue;
                if (!delayed.Contains(p) && !delayed.Contains(q)) continue;
                var sp = p.Stations.FirstOrDefault(s => s.St.Id == station.Id && !s.Done);
                var sq = q.Stations.FirstOrDefault(s => s.St.Id == station.Id && !s.Done);
                if (sp == null || sq == null || sp.Depart == GroupState.Requested || sq.Depart == GroupState.Requested) continue;
                if (sp.Terminal || sq.Terminal || IsTurnbackTrack(p, sp) || IsTurnbackTrack(q, sq) || IsCutOff(p, sp) || IsCutOff(q, sq)) continue;
                if (!Soon(p, sp.Zone, true)) continue;
                // 追い越すには、2本が別の番線にいなければならない
                if (TrackAt(p, sp) is not { } pt || TrackAt(q, sq) is not { } qt || pt == qt) continue;
                var swapped = order.ToList();
                (swapped[i], swapped[i + 1]) = (swapped[i + 1], swapped[i]);
                list.Add(new DispatchChange("出発順序", station.Id, null, dir, q.Train, p.Train, null, swapped,
                    $"{station.Name} の出発順序（{dir.Label()}）: {q.Train} を {p.Train} より先に（{p.Train} は{pt}番線で待つ）"));
            }
        }

        // ---- 着発線（同じ番線の先の列車が出るのを待って遅れる列車を、ほかの選べる番線へ） ----
        // 番線は、ダイヤで同じ使い方をしている番線だけ（TrackFitsDia。ホームのない通過線・入りきらない番線・折返用の番線を外す）
        var uses = DiaTrackUses();
        if (_orderPlan is { } op)
            foreach (var r in delayed)
            foreach (var s in r.Stations)
            {
                if (s.Done || s.IsStart || s.Arrive == GroupState.Requested || s.Options.Count < 2 || IsCutOff(r, s)) continue;
                if (!op.Times.TryGetValue((r.Train, s.St.Id), out var ot) || ot.TrackLeader == null) continue;
                if (!Soon(r, s.Zone, false) || TrackAt(r, s) is not { } cur) continue;
                var routes = s.St.Routes[r.Dir];
                foreach (var alt in s.Options)
                {
                    if (alt == cur || (!s.Terminal && routes.Turnback.Contains(alt)) || !TrackFitsDia(r, s, alt, uses)) continue;
                    // 向きの違う列車が使う番線には入れない（お互いに動けなくなる。番線変更の取り消しと同じ形）
                    if (_runs.Values.Any(x => x != r && x.Dir != r.Dir && x.Stations.FirstOrDefault(y => y.St.Id == s.St.Id && !y.Done) is { } xs && TrackAt(x, xs) == alt))
                        continue;
                    list.Add(new DispatchChange("番線", s.St.Id, null, r.Dir, r.Train, ot.TrackLeader, alt, null,
                        $"{s.St.Name} の番線: {r.Train} を {cur}番線から {alt}番線へ（{ot.TrackLeader} が出るのを待たない）"));
                }
            }

        return list;
    }

    /// <summary>列車が単線区間 a〜b に入る駅（まだ抜けていない）。区間を通らない・もう区間に入ったなら null。</summary>
    private StationRun? SectionEntry(TrainRun r, string a, string b) =>
        r.Stations.FirstOrDefault(s => !s.Done && (s.St.Id == a || s.St.Id == b) && NextControlStation(r, s) is { } nx && (nx == a || nx == b) && nx != s.St.Id);

    /// <summary>
    /// 運転整理の案を計算し直す（AutoDispatchService が決めた間隔で呼ぶ）。ロックは細切れに取る（1回のロックで試算1つ。進路の処理を長く止めない）。
    /// 結果は SuggestionView で読む。何も動かさない
    /// </summary>
    public async Task SearchSuggestionAsync(AutoDispatchOptions o, CancellationToken ct)
    {
        var total = Stopwatch.StartNew();
        _searchStats = new SearchStats();
        _searchOptions = o;
        var applied = new WhatIf();
        var steps = new List<(DispatchChange C, double Gain)>();
        var firstRound = new List<(DispatchChange C, double Gain)>();
        var candidateCount = 0;

        for (var round = 0; round < o.MaxRounds; round++)
        {
            List<DispatchChange> cands;
            lock (_lock)
            {
                if (!DiaMode)
                {
                    Publish(new { status = "ダイヤ運転でないので計算していません", computedAt = DateTime.UtcNow }, "", DateTime.UtcNow);
                    return;
                }
                var now = DateTime.UtcNow;
                var runs = ForecastRuns();
                var lockStart = Stopwatch.StartNew();
                cands = WithWhatIf(applied, now, () => SuggestCandidates(now, ForecastPlans(now, runs), o));
                _searchStats.MaxLockMs = Math.Max(_searchStats.MaxLockMs, lockStart.Elapsed.TotalMilliseconds);
            }
            var done = steps.Select(s => s.C.Key).ToHashSet();
            cands = cands.Where(c => !done.Contains(c.Key)).Take(o.MaxCandidates).ToList();
            if (round == 0) candidateCount = cands.Count;
            if (cands.Count == 0) break;

            // 1回のロックで試算は1つだけ（ロックを長く持たない。試算1回は平均30ms、多いと80ms）。
            // 整理なしの点数は、候補の前と後で取り、候補を試した時刻で間を取る（列車が動いて点数が少しずつ変わる分をならす）
            if (Evaluate(applied) is not { } base0) return;
            await Task.Delay(30, ct);
            var tried = new List<(DispatchChange C, double Score, long At)>();
            foreach (var c in cands)
            {
                ct.ThrowIfCancellationRequested();
                var w = applied.Copy();
                c.ApplyTo(w);
                if (Evaluate(w) is not { } e) return;
                tried.Add((c, e.Score, e.At));
                await Task.Delay(30, ct);
            }
            if (Evaluate(applied) is not { } base1) return;
            await Task.Delay(30, ct);
            DispatchChange? best = null;
            var bestGain = double.MinValue;
            foreach (var (c, score, at) in tried)
            {
                var gain = Between(base0, base1, at) - score;
                if (round == 0) firstRound.Add((c, gain));
                if (gain > bestGain) (best, bestGain) = (c, gain);
            }
            if (best == null || bestGain < o.MinStepGainSeconds) break;
            best.ApplyTo(applied);
            steps.Add((best, bestGain));
        }

        // まとめ: 整理なしと、選んだ整理を全部入れたとき。ロックは1回に試算1つで、整理なしは前と後で取って間を取る
        if (Evaluate(null) is not { } before0) return;
        await Task.Delay(30, ct);
        var afterEval = before0;
        if (steps.Count > 0)
        {
            if (Evaluate(applied) is not { } ae) return;
            afterEval = ae;
            await Task.Delay(30, ct);
        }
        if (Evaluate(null) is not { } before1) return;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var at = afterEval.At;
            var before = Between(before0, before1, at);
            var perBefore = before0.Per.Keys.Union(before1.Per.Keys).ToDictionary(t => t,
                t => Lerp(before0.Per.GetValueOrDefault(t), before1.Per.GetValueOrDefault(t), before0.At, before1.At, at));
            var (after, perAfter) = steps.Count > 0 ? (afterEval.Score, afterEval.Per) : (before, perBefore);
            var gain = before - after;
            var worse = perAfter.Where(kv => kv.Value - perBefore.GetValueOrDefault(kv.Key) >= 30).Select(kv => kv.Key).ToHashSet();
            var maxAdded = perAfter.Select(kv => kv.Value - perBefore.GetValueOrDefault(kv.Key)).DefaultIfEmpty(0).Max();
            var capOk = o.MaxAddedDelaySeconds is not { } cap || maxAdded <= cap;
            var ok = steps.Count > 0 && gain >= o.MinGainSeconds && capOk;
            var status = ok ? "案あり"
                : steps.Count > 0 && !capOk ? $"案なし（1本の遅れが {Math.Round(maxAdded / 60, 1)}分増えるため）"
                : steps.Count > 0 ? $"案なし（縮む遅れが {Math.Round(gain / 60, 1)}分で、{Math.Round(o.MinGainSeconds / 60, 1)}分に届かない）"
                : candidateCount == 0 ? "案なし（遅れている列車にかかわる整理の候補がない）"
                : "案なし（遅れが縮む整理がない）";
            var result = new
            {
                status,
                computedAt = now,
                gameTime = _clock.TextAt(now),
                suggested = ok,
                // 点数（重みつきの遅れの合計。秒）と縮む分
                scoreBefore = Math.Round(before),
                scoreAfter = Math.Round(after),
                gainSeconds = Math.Round(gain),
                changes = steps.Select(s => new
                {
                    kind = s.C.Kind, station = s.C.Station, station2 = s.C.Station2, direction = s.C.Dir?.Label(), train = s.C.Train, other = s.C.Other,
                    track = s.C.Track, order = s.C.Order, label = s.C.Label, gainSeconds = Math.Round(s.Gain)
                }).ToList(),
                // 遅れ（重みなし。秒）が30秒以上変わる列車
                trains = perBefore.Keys.Union(perAfter.Keys)
                    .Select(t => (t, b: perBefore.GetValueOrDefault(t), a: perAfter.GetValueOrDefault(t)))
                    .Where(x => Math.Abs(x.a - x.b) >= 30).OrderBy(x => x.a - x.b)
                    .Select(x => new { train = x.t, before = Math.Round(x.b), after = Math.Round(x.a), user = RunByTrain(x.t) is { } rr && !IsAiRun(rr), worse = worse.Contains(x.t) })
                    .ToList(),
                // 1回目に試した候補（縮む順に上位）。案の妥当さを見るため
                candidates = firstRound.OrderByDescending(x => x.Gain).Take(10)
                    .Select(x => new { kind = x.C.Kind, label = x.C.Label, gainSeconds = Math.Round(x.Gain) }).ToList(),
                stats = new
                {
                    candidates = candidateCount,
                    evaluations = _searchStats.Evals,
                    evalMsAvg = _searchStats.Evals > 0 ? Math.Round(_searchStats.EvalMs / _searchStats.Evals, 1) : 0,
                    maxLockMs = Math.Round(_searchStats.MaxLockMs, 1),
                    totalMs = Math.Round(total.Elapsed.TotalMilliseconds)
                },
                weights = new { measure = o.Measure, userTrainWeight = o.UserTrainWeight, countTurnback = o.CountTurnback, turnbackMinSeconds = o.TurnbackMinSeconds, minGainSeconds = o.MinGainSeconds, maxAddedDelaySeconds = o.MaxAddedDelaySeconds }
            };
            var note = ok
                ? $"運転整理の案: 縮む遅れ 約{Math.Round(gain / 60, 1)}分（重みつき）: {string.Join("／", steps.Select(s => s.C.Label))}"
                : $"運転整理の案: {status}";
            Publish(result, note + $"（候補 {candidateCount}・試算 {_searchStats.Evals}回・1回 平均{(_searchStats.Evals > 0 ? Math.Round(_searchStats.EvalMs / _searchStats.Evals, 1) : 0)}ms・ロック最大 {Math.Round(_searchStats.MaxLockMs, 1)}ms・計 {Math.Round(total.Elapsed.TotalMilliseconds)}ms）", now,
                logKey: note);
        }
    }

    /// <summary>試算の結果: 点数・列車ごとの遅れ・試した時刻（Stopwatch のタイムスタンプ）。</summary>
    private sealed record Evaluation(double Score, Dictionary<string, double> Per, long At);

    /// <summary>仮の指示 w を重ねた見込みの点数を、1回のロックで出す。ダイヤ運転でなくなっていれば、案を消して null。</summary>
    private Evaluation? Evaluate(WhatIf? w)
    {
        lock (_lock)
        {
            if (!DiaMode)
            {
                Publish(new { status = "ダイヤ運転でないので計算していません", computedAt = DateTime.UtcNow }, "", DateTime.UtcNow);
                return null;
            }
            var t0 = Stopwatch.GetTimestamp();
            var now = DateTime.UtcNow;
            var (score, per) = DelayScore(ForecastWith(w, now, ForecastRuns()), now, _searchOptions!);
            var ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            _searchStats.Evals++;
            _searchStats.EvalMs += ms;
            _searchStats.MaxLockMs = Math.Max(_searchStats.MaxLockMs, ms);
            return new Evaluation(score, per, t0);
        }
    }

    /// <summary>2回の試算のあいだの時刻 at での点数（前と後の点数を、時刻で按分）。</summary>
    private static double Between(Evaluation a, Evaluation b, long at) => Lerp(a.Score, b.Score, a.At, b.At, at);

    private static double Lerp(double va, double vb, long ta, long tb, long at) =>
        tb <= ta ? (va + vb) / 2 : va + (vb - va) * Math.Clamp((double)(at - ta) / (tb - ta), 0, 1);

    /// <summary>案の計算の数え（試算の回数・時間・ロックを持った最長）。計算は1つずつしか走らない（AutoDispatchService）。</summary>
    private sealed class SearchStats { public int Evals; public double EvalMs, MaxLockMs; }
    private SearchStats _searchStats = new();
    private AutoDispatchOptions? _searchOptions;

    /// <summary>案を置き換え、中身が変わったときだけ進路の記録に残す。_lock の中で呼ぶ。</summary>
    private void Publish(object result, string line, DateTime now, string? logKey = null)
    {
        _suggestion = result;
        var key = logKey ?? line;
        if (line.Length == 0 || key == _suggestionNote) return;
        _suggestionNote = key;
        RouteLogLine(now, line);
    }
}

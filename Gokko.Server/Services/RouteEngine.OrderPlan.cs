namespace Gokko.Server.Services;

// ダイヤ運転中の運転順序。順序の元はダイヤグラムだけ（ダイヤの時刻・◆を横にずらした発車時刻・司令員が手で決めた出発順序と走行順）。
// ・駅を進む順に、列車ごとの「調整したダイヤ」の着・発を出し、駅の出発順序はその発の順にする
// ・ある駅で順序を入れ替えた・◆をずらした列車は、遅れた分をこの先の駅にも足すので、この先の駅の順序も同じように入れ替わる
// ・駅間では追い越せない（先に出た列車より先に着かない）。同じ番線の先の列車が出るまでは、その番線に入れない
// ・いまの遅れは順序に入れない（遅れだけでは順序を変えない。変えるのは司令員がダイヤグラムで調整したときだけ）
// ・前を走る列車を追い越すのは、ダイヤの追い越し・司令員が決めた順序・◆をずらしたときだけ（PlanMayOvertake）
// ・駅を抜けた列車も、そこで足していた遅れた分をこの先の駅に足したままにする（_shiftCarry。駅を抜けても、入れ替えた前後はこの先の駅で保つ）
// ・駅の自動の出発順序・単線区間の走行順は、どちらもこの計画から作る（固めずに、計画が変われば並びも変わる）
// ・ダイヤのない列車（時刻表にない列番の参加者の列車など）も、今の位置からの見込みの時刻で入れる。ダイヤの列車の着・発・前後は、
//   ダイヤのない列車で動かさない（続いて着く・同じ番線・前を走る・手の順序のどれでも待たない。司令員が2本とも手で並べたときだけ待つ）
// 計算は Tick で、順序に関わるもの（集中扱いの指示・列車の出入り・駅を抜けた）が変わったときだけ行う
public sealed partial class RouteEngine
{
    /// <summary>続く列車の間隔（ロープレ秒）。先の列車が着いて（同じ番線なら出て）から、これだけあとでないと着かない。</summary>
    private const double OrderHeadwaySeconds = 60;

    /// <summary>
    /// 調整したダイヤの、その駅の着・発（運転日の秒）。Leader は手前から続いて着く1本前の列車、TrackLeader は同じ番線を先に使う列車。
    /// </summary>
    private sealed record OrderTimes(double Arr, double Dep, string? Leader, string? TrackLeader);

    private sealed class OrderPlan
    {
        /// <summary>駅・向き → 出発の順（列番）。</summary>
        public Dictionary<(string Station, Dir Dir), List<string>> Depart { get; } = new();
        /// <summary>列番・駅 → 調整したダイヤの着・発。</summary>
        public Dictionary<(string Train, string Station), OrderTimes> Times { get; } = new();
        /// <summary>列番 → 計画のいちばん手前の駅と、そこに入るときの遅れた分（Initial）・そこを出るときの遅れた分（After）。ダイヤの列車だけ。</summary>
        public Dictionary<string, ShiftCarry> Carry { get; } = new();
    }

    /// <summary>調整で遅れた分の引き継ぎ（OrderPlan.Carry）。</summary>
    private sealed record ShiftCarry(string Station, double Initial, double After);

    private OrderPlan? _orderPlan;
    /// <summary>
    /// 本物の計画（RefreshOrderPlan で作ったもの）の Carry。駅を抜けた列車は、そこで足していた遅れた分を、この先の駅にも足したままにする
    /// （手前の駅で司令員が入れ替えた・◆をずらした前後は、その駅を抜けたあとも、この先の駅で保つ）。試算（WithWhatIf）では書き換えない
    /// </summary>
    private Dictionary<string, ShiftCarry> _shiftCarry = new();
    private int _orderPlanKey;
    /// <summary>集中扱いの指示が変わった回数（_central.Changed）。順序を作り直すかの目安。</summary>
    private long _centralVersion;

    private double ClockSpeed => _clock.Now != null && _clock.Speed > 0 ? _clock.Speed : 1;

    /// <summary>ダイヤのその駅の時刻（運転日の秒。4時前は翌日）。depart なら発（通過）、なければ着。運転停車（運停）も止まる駅として扱う。</summary>
    private double? DiaDaySec(TrainRun run, string stationId, bool depart)
    {
        var stop = run.Dia?.Stops.FirstOrDefault(x => x.StationId == stationId);
        if (stop == null) return null;
        var arr = StopArr(run.Dia!, stop); // 催物用臨停設定の臨時停車は、通過時刻の少し前に着く
        return depart ? NearSec(stop.Dep) ?? NearSec(arr) : NearSec(arr) ?? NearSec(stop.Dep);
    }

    /// <summary>
    /// 運転順序の計画に使う、その駅の着・発（運転日の秒）。ダイヤの列車はダイヤの時刻。
    /// ダイヤのない列車は、今の位置から標準運転時分で着く見込みと、その駅の停車時分（通過は 0）。分からなければ null。
    /// </summary>
    private (double A, double D)? PlanTimes(TrainRun r, StationRun s, int z, double nowSec)
    {
        if (r.Dia != null)
            return DiaDaySec(r, s.St.Id, false) is { } a && DiaDaySec(r, s.St.Id, true) is { } d ? (a, d) : null;
        double? sec = s.IsStart || r.Front == z ? 0 : _model.SecondsTo(RunType(r), r.Dir, r.Front, r.Fraction, s.St.Id);
        if (sec is not { } v) return null;
        var arr = nowSec + v;
        return (arr, arr + DwellSeconds(r, s));
    }

    /// <summary>
    /// 運転順序を、変わったときだけ作り直す（Tick から。_lock の中）。変わったかは、集中扱いの指示の回数・列車ごとの抜けた駅の数などで見る。
    /// </summary>
    private void RefreshOrderPlan(DateTime now)
    {
        if (!DiaMode) { _orderPlan = null; _shiftCarry = new(); return; }
        var h = new HashCode();
        h.Add(Interlocked.Read(ref _centralVersion));
        foreach (var r in _runs.Values)
        {
            if (!r.HasPosition || !r.Initialized) continue;
            h.Add(r.Train);
            h.Add(r.Dir);
            h.Add(r.Stations.Count);
            if (r.Dia == null) h.Add(r.Front); // ダイヤのない列車は今の位置から見込むので、ゾーンが進んだら作り直す
            foreach (var s in r.Stations) { h.Add(s.Done); h.Add(s.Track); }
        }
        // ◆をずらした発車時刻（UTC）を運転日の秒に直すずれ。時計を合わせ直したら作り直す
        var speed = ClockSpeed;
        h.Add(speed);
        h.Add(Math.Floor((NowSec() - (now - DateTime.UnixEpoch).TotalSeconds * speed) / 5));
        var key = h.ToHashCode();
        if (_orderPlan != null && key == _orderPlanKey) return;
        _orderPlanKey = key;
        _orderPlan = BuildOrderPlan(now);
        _shiftCarry = _orderPlan.Carry;
    }

    /// <summary>
    /// 計画を作るときの、列車の遅れた分の初め（_shiftCarry から）。前の計画のいちばん手前の駅をもう抜けていれば、そこを出るときの分。
    /// まだその駅にいれば、そこに入るときの分（その駅から計算し直す）。ダイヤのない列車は 0（今の位置から見込む）。
    /// </summary>
    private double CarriedShift(TrainRun r)
    {
        if (r.Dia == null || !_shiftCarry.TryGetValue(r.Train, out var c)) return 0;
        if (r.Stations.FirstOrDefault(s => s.St.Id == c.Station) is not { } s) return 0;
        return s.Done ? c.After : c.Initial;
    }

    private OrderPlan BuildOrderPlan(DateTime now)
    {
        var plan = new OrderPlan();
        var nowSec = NowSec();
        var speed = ClockSpeed;
        double ToSec(DateTime utc) => nowSec + (utc - now).TotalSeconds * speed;

        foreach (var dir in new[] { Dir.Down, Dir.Up })
        {
            var step = dir.Step();
            // ダイヤのない列車（時刻表にない列番で走る参加者の列車など）も入れる。着・発は今の位置からの見込み（PlanTimes）
            var runs = _runs.Values.Where(r => r.HasPosition && r.Initialized && r.Dir == dir).ToList();
            if (runs.Count == 0) continue;
            // 調整で遅れた分（この先の駅にも足す）。抜けた駅で足していた分から始める（CarriedShift）
            var shift = runs.ToDictionary(r => r, CarriedShift);
            var departed = new Dictionary<TrainRun, long>();  // 手前の駅を出た順（小さいほど先）
            long seq = 0;

            var stations = _data.ControlStations
                .Select(s => (St: s, Z: _data.Line.ZoneOfStation(s.Id)))
                .Where(x => x.Z >= 0)
                .OrderBy(x => x.Z * step)
                .ToList();
            foreach (var (station, z) in stations)
            {
                var here = new List<(TrainRun R, StationRun S, double A, double D, int? Track, bool Ends)>();
                foreach (var r in runs)
                {
                    var s = r.Stations.FirstOrDefault(x => x.St.Id == station.Id && !x.Done);
                    if (s == null || IsCutOff(r, s)) continue;
                    if (PlanTimes(r, s, z, nowSec) is not { } pt) continue;
                    var (a, d) = pt;
                    if (d < a) d = a;
                    var track = WhatIfTrack(r, station.Id) ?? s.Track ?? r.Dia?.Stops.FirstOrDefault(x => x.StationId == station.Id)?.Track;
                    here.Add((r, s, a, d, track, s.Terminal || IsTurnbackTrack(r, s)));
                }
                if (here.Count == 0) continue;

                // 着く順: もう着いている列車（始発・在線）→ 駅間にいる列車（近い順）→ 手前の駅を出た順
                var present = here.Where(x => x.S.IsStart || (x.R.Front - z) * step >= 0).OrderBy(x => x.D + shift[x.R]).ToList();
                // 着いている列車（始発を除く）どうしは、先に着いた順に並べ直す（始発の列車の位置はそのまま）
                var arrivedSlots = present.Select((x, i) => (x, i)).Where(p => !p.x.S.IsStart).Select(p => p.i).ToList();
                var arrivedByHere = present.Where(x => !x.S.IsStart).ToList();
                for (var i = 0; i < arrivedByHere.Count; i++) // 前を走る列車を前へ（IsAheadOf。前後が分からなければダイヤの発の順のまま）
                    for (var j = i + 1; j < arrivedByHere.Count; j++)
                        if (IsAheadOf(arrivedByHere[j].R, arrivedByHere[i].R)) (arrivedByHere[i], arrivedByHere[j]) = (arrivedByHere[j], arrivedByHere[i]);
                for (var i = 0; i < arrivedSlots.Count; i++) present[arrivedSlots[i]] = arrivedByHere[i];
                // 駅間にいる列車は、先のゾーンにいる順。同じゾーンでは、駅間のどこにいるかが分かればその順、分からなければ調整したダイヤの着の順
                // （同じ駅間を続いて走る2本の前後が、位置の分からないうちに入れ替わらないように）
                var between = here.Except(present).Where(x => !departed.ContainsKey(x.R))
                    .GroupBy(x => x.R.Front * step).OrderByDescending(g => g.Key)
                    .SelectMany(g => g.All(x => x.R.FractionKnown)
                        ? g.OrderByDescending(x => x.R.Fraction).ThenBy(x => x.A + shift[x.R])
                        : g.OrderBy(x => x.A + shift[x.R]));
                var coming = between.Concat(here.Except(present).Where(x => departed.ContainsKey(x.R)).OrderBy(x => departed[x.R])).ToList();
                // 入換で番線に入る始発列車（検車区・引上線から。まだ入換を始めていない）は、入換の時刻から番線を使う。
                // それより前に着く列車は、その番線に入れる（入換の列車がもう番線をふさいでいるとは考えない）
                var shuntIn = present.Where(x => x.S.IsStart && x.S.ShuntFrom != null && x.S.Shunt != GroupState.Requested).ToList();
                present = present.Except(shuntIn).ToList();
                double ShuntAt((TrainRun R, StationRun S, double A, double D, int? Track, bool Ends) x) =>
                    x.R.Dia != null && ShuntSec(x.R.Dia.Number) is { } st ? Math.Min(st, x.D) : x.D - 120;
                // 番線に入る順: もう着いている列車 → 手前から着く列車（着く順）と、入換で入る列車（入換の時刻）を時刻で合わせる
                var sequence = present.Select(x => (X: x, Kind: 0)).ToList();
                var pendingShunt = new Queue<(TrainRun R, StationRun S, double A, double D, int? Track, bool Ends)>(shuntIn.OrderBy(ShuntAt));
                foreach (var c in coming)
                {
                    while (pendingShunt.Count > 0 && ShuntAt(pendingShunt.Peek()) <= c.A + shift[c.R]) sequence.Add((pendingShunt.Dequeue(), 2));
                    sequence.Add((c, 1));
                }
                while (pendingShunt.Count > 0) sequence.Add((pendingShunt.Dequeue(), 2));
                var manual = CentralOrder(station.Id, dir);
                var section = ManualSectionDeparters(station.Id, dir); // この駅から出る単線区間の、手で決めた走行順
                var floor = new Dictionary<TrainRun, double>(); // 手で決めた出発順序で、先の列車を待つ発
                var times = new Dictionary<TrainRun, OrderTimes>();
                List<string> order = new();
                var arrival = sequence.Select((x, i) => (x.X.R, i)).ToDictionary(p => p.R, p => p.i); // 番線に入る順

                // 手で決めた出発順序で先の列車を待つと、同じ番線の後ろの列車も遅れるので、もう一度まわす
                for (var pass = 0; pass < 4; pass++)
                {
                    times.Clear();
                    // ダイヤの列車は、ダイヤのない列車に続いて着く・番線を空けるのを待つとは見ない（ダイヤの列車の着・発・前後を、ダイヤのない列車の見込みで動かさない）。
                    // ダイヤのない列車は、どの列車にも続く
                    var lastOnTrack = new Dictionary<int, (string Train, double Dep)>();
                    var lastOnTrackDia = new Dictionary<int, (string Train, double Dep)>();
                    string? leader = null, leaderDia = null;
                    double? leaderArr = null, leaderDiaArr = null;
                    foreach (var (x, kind) in sequence)
                    {
                        var isComing = kind == 1;
                        var isDia = x.R.Dia != null;
                        var tracks = isDia ? lastOnTrackDia : lastOnTrack;
                        var arr = kind == 2 ? ShuntAt(x) : x.A + shift[x.R];
                        string? trackLeader = null;
                        if (kind == 2 && x.Track is { } ts && tracks.TryGetValue(ts, out var lts))
                        {
                            arr = Math.Max(arr, lts.Dep + OrderHeadwaySeconds); // 入換は、その番線の先の列車が出てから
                            trackLeader = lts.Train;
                        }
                        if (isComing)
                        {
                            if ((isDia ? leaderDiaArr : leaderArr) is { } la) arr = Math.Max(arr, la + OrderHeadwaySeconds);
                            if (x.Track is { } t && tracks.TryGetValue(t, out var lt))
                            {
                                arr = Math.Max(arr, lt.Dep + OrderHeadwaySeconds);
                                trackLeader = lt.Train;
                            }
                        }
                        // 遅れた分は、停車時間を最小（標準の停車時分）まで縮めて取り戻す（ダイヤの見込みの線と同じ）
                        var dep = x.Ends ? arr : Math.Max(x.D, arr + Math.Min(x.D - x.A, _data.DefaultDwellSeconds));
                        if (!x.Ends && _central.OpenAt(x.R.Train, station.Id) is { } open) dep = Math.Max(dep, ToSec(open));
                        if (floor.TryGetValue(x.R, out var f)) dep = Math.Max(dep, f);
                        // 前を走る列車（先に番線に入る・着いている列車。始発・終わる列車を除く）より先には出ない。
                        // 遅れで順番が入れ替わっていても、ダイヤ・司令員が決めた追い越しでなければ、追い越さない（AheadHold と同じ）
                        if (!x.Ends && kind != 2 && !x.S.IsStart)
                            foreach (var (y, ykind) in sequence)
                            {
                                if (y.R == x.R) break;
                                if (ykind == 2 || y.S.IsStart || y.Ends || !times.TryGetValue(y.R, out var yt)) continue;
                                if (isDia && y.R.Dia == null) continue; // ダイヤのない列車が前にいても、ダイヤの列車の発は遅らせない（物の上の待ちは運転で）
                                if (!IsAheadOf(y.R, x.R)) continue;
                                if (PlanMayOvertake(x.R, y.R, station.Id, manual, section)) continue;
                                dep = Math.Max(dep, yt.Dep + OrderHeadwaySeconds);
                            }
                        times[x.R] = new OrderTimes(arr, dep, isComing ? (isDia ? leaderDia : leader) : null, trackLeader);
                        if (x.Track is { } t2 && !x.Ends) // 終わる列車がいつ番線を空けるかは分からないので数えない
                        {
                            lastOnTrack[t2] = (x.R.Train, dep);
                            if (isDia) lastOnTrackDia[t2] = (x.R.Train, dep);
                        }
                        if (isComing)
                        {
                            (leader, leaderArr) = (x.R.Train, arr);
                            if (isDia) (leaderDia, leaderDiaArr) = (x.R.Train, arr);
                        }
                    }

                    // 出発の順: 手で決めていればその順（入っていない列車は発の順の位置のまま）、なければ調整したダイヤの発の順
                    var byDep = here.OrderBy(x => times[x.R].Dep).ThenBy(x => x.D).ThenBy(x => x.R.Train, StringComparer.Ordinal)
                        .Select(x => x.R.Train).ToList();
                    // 手で決めた順は、決めた列車どうしの前後だけ。入っていない列車は調整したダイヤの発の順の位置のまま（EffectiveOrder と同じ）
                    // 走行順の前後を先に効かせ、出発順序をその上に効かせる（出発順序は、あとから入れた走行順にもう合わせてある。MergedOrder）
                    order = section == null ? byDep : Reorder(byDep, section.Where(byDep.Contains).ToList());
                    if (manual != null) order = Reorder(order, manual.Where(byDep.Contains).ToList());
                    if (manual == null && section == null) break;
                    // 手で決めた順で、先の列車が出てから出る。ただし同じ番線で後ろにいる列車は追い越させられないので待たない（OrderHold と同じ）
                    var changed = false;
                    var fixedDeps = new List<(TrainRun R, int? Track, double Dep)>();
                    foreach (var name in order)
                    {
                        var x = here.First(y => y.R.Train == name);
                        if (x.Ends) continue;
                        var dep = times[x.R].Dep;
                        foreach (var y in fixedDeps)
                        {
                            if (x.Track != null && y.Track == x.Track && arrival[y.R] > arrival[x.R]) continue;
                            var bySection = section != null && section.Contains(x.R.Train) && section.Contains(y.R.Train);
                            if (manual == null && !bySection) continue; // 走行順だけなら、並べた列車どうしの前後だけに効かせる
                            // ダイヤの列車は、ダイヤのない列車を待たない。司令員が2本とも手で並べたときだけ待つ
                            if (x.R.Dia != null && y.R.Dia == null && !bySection && !(manual!.Contains(x.R.Train) && manual.Contains(y.R.Train))) continue;
                            dep = Math.Max(dep, y.Dep + OrderHeadwaySeconds);
                        }
                        if (dep > times[x.R].Dep && (!floor.TryGetValue(x.R, out var f0) || f0 < dep)) { floor[x.R] = dep; changed = true; }
                        fixedDeps.Add((x.R, x.Track, dep));
                    }
                    if (!changed) break;
                }

                plan.Depart[(station.Id, dir)] = order;
                foreach (var x in here)
                {
                    var t = times[x.R];
                    if (floor.TryGetValue(x.R, out var f) && f > t.Dep) t = t with { Dep = f };
                    plan.Times[(x.R.Train, station.Id)] = t;
                    var before = shift[x.R];
                    if (!x.Ends) shift[x.R] = Math.Max(0, t.Dep - x.D);
                    if (x.R.Dia != null) plan.Carry.TryAdd(x.R.Train, new ShiftCarry(station.Id, before, shift[x.R]));
                }
                // この先の駅に着く順は、実際に出る順（同じ番線で追い越せず、手で決めた順のとおりに出ないこともある）
                foreach (var x in here.Where(x => !x.Ends).OrderBy(x => plan.Times[(x.R.Train, station.Id)].Dep).ThenBy(x => order.IndexOf(x.R.Train)))
                    departed[x.R] = seq++;
            }
        }

        return plan;
    }

    // ---- 遠い列車を待たない地点 ----
    // 駅の自動の出発順序は、いつも運転順序の計画の順（ダイヤ＋司令員の調整）。並びは固めない。
    // 並びには遠い列車も計画の位置で入るが、待つのは、その駅に近づいた列車（OrderLocked）だけ（OrderHold。遠い列車を待つと遅れる）

    private readonly Dictionary<(string Station, Dir Dir), HashSet<string>> _lockCircuits = new();

    /// <summary>
    /// 遠い列車を待たない地点の回路。RouteRules.json の orderLock に書いてあればそれ、なければ、その駅・向きの場内（通過）の進路の
    /// いちばん手前の進路の接近の回路（接近鎖錠の区間。たいてい2〜10個）。
    /// </summary>
    private HashSet<string> LockCircuitsOf(StationDef st, Dir dir)
    {
        if (_lockCircuits.TryGetValue((st.Id, dir), out var c)) return c;
        if (!_data.OrderLockCircuits.TryGetValue((st.Id, dir), out c))
        {
            var routes = st.Routes[dir];
            c = routes.Arrive.Values.Append(routes.Through).Where(p => p.Count > 0).SelectMany(p => p[0].Approach).ToHashSet();
        }
        return _lockCircuits[(st.Id, dir)] = c;
    }

    /// <summary>
    /// 列車が、駅 s に近づいたか（自動の出発順序で、ほかの列車がこの列車を待つか）。番線にいる始発列車（入換で入る前の列車を除く）は、もう近づいている。
    /// 手前の駅（進路を扱う駅）を出た列車（出発信号機を過ぎた）も近づいた: 次にこの駅に来ることが決まっていて、ほかに入れ替わる所がない。
    /// 地点（接近の回路）だけで見ると、手前の駅を出たダイヤで先の列車がまだ地点に来ないうちに、始発列車が先に出て前をふさいでいた
    /// （試験 12:00: 日野森始発の 1251 が、西赤山を出た 1103A より先に出て、大道寺で 1103A・1251・Y線の 1299C が待ち合った）。
    /// </summary>
    private bool OrderLocked(TrainRun r, StationRun s)
    {
        if (s.IsStart) return s.ShuntFrom == null;
        if (!r.HasPosition) return false;
        if ((r.Front - s.Zone) * r.Dir.Step() >= 0 || s.Arrive == GroupState.Requested) return true;
        if (r.Stations.TakeWhile(x => x != s).LastOrDefault() is { } prev && !IsCutOff(r, prev)
            && (prev.Done || DepartedFrom(r, prev))) return true;
        var lockAt = LockCircuitsOf(s.St, r.Dir);
        return r.Player.TrackCircuits.Any(lockAt.Contains);
    }

    /// <summary>ダイヤグラムの見込みの線を、ダイヤより遅らせた理由のうち、いま記録に出ているもの（列番 → 駅と理由）。変わったときだけ書く。</summary>
    private readonly Dictionary<string, string> _bendNotes = new();

    /// <summary>
    /// ダイヤグラムの見込みの線を、ほかの列車を待つためにダイヤより1分以上遅らせたら、理由を進路の記録（routes の記録ファイル）に残す。
    /// 画面には出さない（あとから、線がダイヤどおりでない訳を調べるため）。列車ごとに、いちばん手前の駅の理由を、変わったときだけ書く
    /// </summary>
    private void NoteBends(DateTime now, Dictionary<TrainRun, List<(int Z, bool Dep, double Sec)>> bends, Dictionary<(TrainRun, int, bool), string> why)
    {
        if (!DiaMode) { _bendNotes.Clear(); return; }
        var seen = new HashSet<string>();
        foreach (var (r, list) in bends)
        {
            if (r.Dia == null || list.FirstOrDefault(x => x.Sec >= 60) is not { Sec: >= 60 } b) continue;
            seen.Add(r.Train);
            var station = _data.Line.StationAtZone(b.Z) is { } sid ? _data.Line.StationName(sid) : b.Z.ToString();
            // 同じ駅・同じ理由のあいだは、遅らせる分が変わっても書かない
            var key = $"{station}の{(b.Dep ? "発" : "着")}（{why.GetValueOrDefault((r, b.Z, b.Dep)) ?? "理由不明"}）";
            if (_bendNotes.TryGetValue(r.Train, out var last) && last == key) continue;
            _bendNotes[r.Train] = key;
            RouteLogLine(now, $"見込みの線: {r.Train} {station}の{(b.Dep ? "発" : "着")}を約{Math.Round(b.Sec / 60)}分遅らせる（{why.GetValueOrDefault((r, b.Z, b.Dep)) ?? "理由不明"}）");
        }
        foreach (var t in _bendNotes.Keys.Where(t => !seen.Contains(t)).ToList()) _bendNotes.Remove(t);
    }

    /// <summary>
    /// 運転順序の計画で、後ろを走る x が前の y を追い越してよいか（ダイヤの追い越し・司令員が決めた出発順序か走行順・y の◆をずらした）。
    /// 運転の MayOvertake と同じく、走行順も見る（見ないと、計画だけが追い越さない順のままになり、この先の駅の順・見込みの線が運転と食い違う）
    /// </summary>
    private bool PlanMayOvertake(TrainRun x, TrainRun y, string stationId, params IReadOnlyList<string>?[] entered)
    {
        if (DiaOvertakes(x, y, stationId) || _central.OpenAt(y.Train, stationId) != null) return true;
        return entered.Any(list => list != null && list.TakeWhile(t => t != y.Train).Contains(x.Train) && list.Contains(y.Train));
    }

    /// <summary>司令員が決めた走行順のうち、駅 stationId から dir へ単線区間に出る列車の並び。単線区間へ出ない駅・走行順を決めていない区間なら null。</summary>
    private List<string>? ManualSectionDeparters(string stationId, Dir dir)
    {
        foreach (var other in SingleTrackNeighbors(stationId))
            if (CentralSectionOrder(stationId, other) is { } order && SectionDeparters(order, stationId, other, dir) is { Count: >= 2 } list) return list;
        return null;
    }

    /// <summary>
    /// ダイヤグラムの見込みの線で、先の列車に詰まる分だけ着を遅らせる（駅間で追いつかない・同じ番線は先の列車が出てから）。
    /// prev は先の列車の見込み（前の回の計算）。ダイヤ運転でなければ null。
    /// </summary>
    private DateTime? MinArrive(Dictionary<TrainRun, PlanResult> prev, TrainRun r, int z, Action<string>? why = null, DateTime? now = null)
    {
        if (!DiaMode || _orderPlan is not { } op || _data.Line.StationAtZone(z) is not { } sid) return null;
        if (!op.Times.TryGetValue((r.Train, sid), out var ot)) return null;
        var gap = TimeSpan.FromSeconds(OrderHeadwaySeconds / ClockSpeed);
        DateTime? m = null;
        if (ot.Leader is { } l && RunByTrain(l) is { } p && prev.TryGetValue(p, out var pp) && pp.ArrAt.TryGetValue(z, out var la))
        {
            m = la + gap;
            why?.Invoke($"{l} に続いて着く");
        }
        if (ot.TrackLeader is { } tl && RunByTrain(tl) is { } q && prev.TryGetValue(q, out var qp) && qp.DepAt.TryGetValue(z, out var ld)
            && (m == null || ld + gap > m))
        {
            m = ld + gap;
            why?.Invoke($"{tl} が同じ番線を出てから");
        }
        // まだ乗っていないユーザーの始発列車が、ダイヤで先にこの駅を発車する（その番線に入る・進路が重なる）なら、その発車のあと（運転の DiaStartFirstHold と同じ）
        if (r.Dia != null && r.Stations.FirstOrDefault(s => s.St.Id == sid && !s.Done) is { IsStart: false, ArrivePath.Count: > 0 } rs
            && UserStartFirst(r, rs, ot.Arr, Circuits(rs.ArrivePath).ToHashSet(), rs.Track) is { } user
            && PendingTimeAt(user, z, depart: true, now ?? DateTime.UtcNow) is { } ud && (m == null || ud + gap > m))
        {
            m = ud + gap;
            why?.Invoke($"{user}（乗務前）が先に発車してから");
        }
        return m;
    }
}

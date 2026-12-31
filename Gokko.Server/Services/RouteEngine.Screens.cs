using Gokko.Common;

namespace Gokko.Server.Services;

// 画面用の答えを作る所（ダイヤグラム・出発順序・単線区間・旅客案内・TID・行路・タブレット・発車標・時刻表・管理画面）。
// RouteEngine.cs から中身を変えずに移したもの。作り置きのしくみは RouteEngine.Views.cs
public sealed partial class RouteEngine
{
    // =========================================================================================
    // 管理画面
    // =========================================================================================

    /// <summary>
    /// ダイヤグラム用のデータ。列車ごとに、走った実績・この先の見込み（標準運転時分）・駅ごとの開通の目印を返す。
    /// 縦の位置はゾーン（駅＝偶数）、時刻は UTC。
    /// </summary>
    public object DiagramView()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            // 在線を共有している列車だけ（特発のみ共有の列車は _runs に入らないが、念のためここでも絞る）
            var runs = ForecastRuns();

            // 見込みの線（RouteEngine.WhatIf.cs）。線を遅らせた理由（列車・ゾーン・発か → 待った相手）は、記録に残す（NoteBends）
            var why = new Dictionary<(TrainRun, int, bool), string>();
            var bends = new Dictionary<TrainRun, List<(int Z, bool Dep, double Sec)>>();
            var sectionOrders = new SectionOrderCache(this); // 走行順は、出現前の列車の線でも同じものを使う
            var plans = ForecastPlans(now, runs, why, bends, sectionOrders);
            NoteBends(now, bends, why);

            return runs.Select(r =>
            {
                var step = r.Dir.Step();
                var type = RunType(r);
                var plan = plans[r];
                var forecast = plan.Points;
                var arrAt = plan.ArrAt;

                // 駅の目印（◆）: 進路を扱う駅ごとに、その駅を通過する（停車駅は着く）予想時刻に置く（見込みの線の上）。
                // 開通の時刻（開通済みならその時刻、まだなら2つ手前の駅に着く見込み）は、説明に出す
                var markers = r.Stations.Where(s => !s.Done && !IsCutOff(r, s)).Select(s =>
                {
                    var started = s.Arrive == GroupState.Requested || s.Depart == GroupState.Requested || s.Shunt == GroupState.Requested;

                    // 通過・到着の予想。今いる駅（始発・停車中）は今
                    var here = s.IsStart || r.Front == s.Zone;
                    DateTime? time = here ? now : arrAt.TryGetValue(s.Zone, out var at) ? at : null; // 待避線の延長を足した見込み
                    var arriveAt = time; // 着（通過）の見込み。停車駅は、着の◆と発の◆に分けて描く
                    DateTime? leaveAt = plan.DepAt.TryGetValue(s.Zone, out var lv) ? lv : null;
                    // スジずらしで発車時刻を決めた駅は、◆を発車時刻に置く（ずらした位置に残る）
                    var departAt = _central.OpenAt(r.Train, s.St.Id);
                    if (departAt != null && plan.DepAt.TryGetValue(s.Zone, out var dt)) time = dt;
                    var stops = s.StopType != "通過" || s.DepartStop || s.Passing || IsTurnbackTrack(r, s) || s.Terminal;
                    var source = here ? "在線" : stops ? "到着予想" : "通過予想";

                    // 開通の時刻
                    DateTime? open = null;
                    var openSource = "見込み";
                    if (started) (open, openSource) = (s.TriggeredUtc != default ? s.TriggeredUtc : open, "開通済み");
                    else
                    {
                        if (s.Triggered) (open, openSource) = (s.TriggeredUtc, "到着済み");
                        else if (_data.Line.StationAtZone(s.Zone - 2 * TriggerAhead(r, s) * step) is { } prev)
                            open = _model.SecondsTo(type, r.Dir, r.Front, r.Fraction, prev) is { } sec ? now.AddSeconds(sec) : null;
                    }

                    // 番線を変えられるか: 選べる番線が2つ以上あり、列車がまだその駅の進路に入っていない
                    // 入換を出したあとの始発駅は、番線を変えられない
                    var entered = r.Requests.Any(q => q.Station == s && !q.Released && q.CancelledUtc == null
                                                      && q.Def.Circuits.Any(r.Player.TrackCircuits.Contains))
                                  || (s.IsStart && s.ShuntFrom != null && s.Shunt == GroupState.Requested);
                    return new
                    {
                        stationId = s.St.Id,
                        name = s.St.Name,
                        passingStation = _data.PassingStations.ContainsKey(s.St.Id),
                        y = (double)s.Zone,
                        t = time,
                        arriveAt,
                        leaveAt,
                        stops,
                        source,
                        openAt = open,
                        openSource,
                        editable = !started,
                        // ◆を横にずらすと、その駅の発車時刻を決められる（出発の進路をまだ取っていない、その駅で終わらない列車）
                        draggable = !s.Terminal && !IsTurnbackTrack(r, s) && s.Depart != GroupState.Requested,
                        departAt,
                        held = _central.IsHeld(r.Train, s.St.Id),
                        holdArrive = (_central.Hold(r.Train, s.St.Id) & HoldKind.Arrive) != 0,
                        holdDepart = (_central.Hold(r.Train, s.St.Id) & HoldKind.Depart) != 0,
                        // 臨時停車・臨時通過・打ち切りの指定（◆の窓で打ち切りを選べる）
                        stopOverride = _central.StopKind(r.Train, s.St.Id),
                        terminal = s.Terminal,
                        stopType = s.StopType, // 停車・通過（臨時停車・臨時通過の指定を入れたもの）
                        manual = ManualOptions(r, s).Select(o => new { action = o.Action, label = o.Label }).ToList(),
                        manualTaken = s.ManualUsed || s.ForceArrive || s.ForceDepart, // 駅扱いで取った（待っている）進路がある。列車別設定に［駅扱いを取消］を出す
                        singleNext = NextControlStation(r, s) is { } nx && _data.IsSingleTrack(s.St.Id, nx) ? nx : null,
                        status = Status(r, s),
                        track = s.Track,
                        trackSource = s.TrackSource,
                        options = s.Options.ToList(), // 写す（JSON にするのはロックの外）
                        changeable = s.Options.Count > 1 && !entered
                    };
                }).Where(m => m.t != null).ToList();

                return new
                {
                    train = r.Train,
                    type = r.Type,
                    direction = r.Dir.Label(),
                    // 遅れ（分。1分未満は 0）
                    delay = r.Delay is { } dl && dl >= 60 ? (int)(dl / 60) : 0,
                    // 調整したダイヤ（運転順序の計画。ダイヤの時刻＋司令員の手直し（◆のずらし・出発順序・走行順）。いまの遅れは入れない）の、
                    // これから通る駅の着・発（運転日の秒）。ダイヤグラムの「進路の順番」の表示は、この時刻で線を引く（サーバーが運転で使う順そのもの）
                    adjusted = _orderPlan == null ? null : r.Stations.Where(s => !s.Done && _orderPlan.Times.ContainsKey((r.Train, s.St.Id)))
                        .Select(s => { var ot = _orderPlan.Times[(r.Train, s.St.Id)]; return new { y = s.Zone, arr = Math.Round(ot.Arr), dep = Math.Round(ot.Dep) }; }).ToList(),
                    history = r.History.Select(h => new { t = h.Utc, y = h.Y, row = h.Row }).ToList(), // lock の中で写す（JSON にするのは lock の外。Tick が書き足すと「Collection was modified」になる）
                    forecast,
                    // 駅ごとの番線（通った駅も含む。ダイヤグラムの番線の段に線を引くため）
                    tracks = r.Stations.Where(s => s.Track != null).Select(s => new { y = s.Zone, track = s.Track }).ToList(),
                    markers,
                    // 後運用（ダイヤの列車だけ。◆の窓で差し替える）
                    unyo = r.Dia != null ? _data.Turns.UnyoOf(r.Dia) : null,
                    turn = DiaMode && r.Dia != null ? _data.Turns.View(r.Dia) : null
                };
            }).Cast<object>().Concat(PendingDiagram(now, runs, plans, sectionOrders)).Concat(FarDiagram(now, runs)).ToList();
        }
    }

    /// <summary>出現前の列車（自動運転の列車として、これから始発駅に出すもの）。AiTrains が作る。</summary>
    public Func<IReadOnlyList<AiTrains.PendingTrain>> PendingTrains { get; set; } = () => [];

    /// <summary>まだ乗っていないユーザーの列車（後運用・行路の列車。自動では出さない）。AiTrains が作る。走行順にだけ入れる（OrderPendingTrains）。</summary>
    public Func<IReadOnlyList<AiTrains.PendingTrain>> UserPendingTrains { get; set; } = () => [];

    /// <summary>
    /// 走行順に入れる、まだ走っていない列車: 出現前の自動運転列車と、まだ乗っていないユーザーの列車（User）、自動運転列車の後運用（After。RouteEngine.FollowOns.cs）。
    /// ユーザーの列車も、ダイヤの時刻で走行順に入れる（入れないと、ユーザーが列番を入れるまで対向列車が先に単線区間を取り、ダイヤの順が崩れる）
    /// </summary>
    private IEnumerable<AiTrains.PendingTrain> OrderPendingTrains() => PendingTrains().Concat(UserPendingTrains()).Concat(FollowPendingTrains());

    /// <summary>
    /// ダイヤグラムに出す、出現前の列車（ダイヤ運転中だけ）。線はダイヤの時刻（◆で決めた発車時刻・遅れの分だけずらす。単線区間では走っている対向列車を待つ）。
    /// ◆は、始発駅と、その先の進路を扱う駅。
    /// ◆の窓で、出る前から発車時刻・抑止・番線を入れておける（CentralControl は列番で覚えるので、出たあともそのまま効く）。
    /// _lock の中で呼ぶ（PendingTrains はロックを取らずに読める）
    /// </summary>
    private IEnumerable<object> PendingDiagram(DateTime now, List<TrainRun> runs, Dictionary<TrainRun, PlanResult> plans, SectionOrderCache sectionOrders)
    {
        if (!DiaMode) yield break;
        foreach (var p in PendingTrains())
        {
            if (runs.Any(r => r.Train == p.Number) || _data.DiaOf(p.Number) is not { } dia) continue;
            var from = dia.Stops.FindIndex(x => x.StationId == p.Station);
            var status = p.Held ? "出現前（抑止中なので出しません。外すと出します）"
                : p.Late ? "出現前（時刻を過ぎましたが、番線があかないので出せていません）" : null;
            if (NotYetRunning(now, dia, p.Number, from, NearNow(DiaTime.DaySec(p.Due.TotalSeconds)), p.Track, p.TrackFixed, NearSec, runs, plans, status, sectionOrders: sectionOrders) is { } view)
                yield return view;
        }
    }

    // ---- 先の列車（走っても、出現前の一覧にも入っていない列車） ----
    // ダイヤグラムでは、終日の列車に指示を入れられる。指示は列番と駅で覚えるので（CentralControl）、その列番が走り始めたときに効く。
    // 図の◆は、指示のない列車は画面の側が計画の線（/diagram/plan）から作る。ここで作るのは、指示の入った列車（FarDiagram）と、◆の窓で開いた列車（FarTrain）だけ。
    // 走行順・出発順序には入れない（入れるのは、これまでどおり出現前の一覧の60分先まで）

    /// <summary>
    /// ◆を置く始めの駅（ダイヤの stops の番号）: 進路を扱う駅で、番線を使わずに通過する駅を除いた最初の駅（自動運転列車を出す駅と同じ）。
    /// 途中折返しで途中の駅から走る列車は、その駅。なければ -1
    /// </summary>
    public int FirstMarkStop(DiaTrain dia)
    {
        if (TrainInfo(dia.Number) is not { } info) return -1;
        var into = _data.Turns.MidwayInto(dia.Number)?.Station;
        var begin = into != null ? Math.Max(0, dia.Stops.FindIndex(s => s.StationId == into)) : 0;
        return dia.Stops.FindIndex(begin, s => s.StationId != null && _data.Stations.TryGetValue(s.StationId, out var st) && st.RouteControl
            && !(s.Stop == "通" && s.Track == null && st.Routes[info.Dir].Through.Count > 0));
    }

    /// <summary>指示の入っている先の列車（ダイヤグラムに、出現前の列車と同じ形で出す）。_lock の中で呼ぶ。</summary>
    private IEnumerable<object> FarDiagram(DateTime now, List<TrainRun> runs)
    {
        if (!DiaMode) yield break;
        var pending = PendingTrains().Select(p => p.Number).ToHashSet();
        foreach (var number in _central.InstructedTrains().Order(StringComparer.Ordinal))
            if (!pending.Contains(number) && FarView(now, number, runs, single: false) is { } view) yield return view;
    }

    /// <summary>先の列車1本（◆の窓で、指示のない列車を開いたとき）。走っている・出現前の一覧にある・もう走り終えた時刻の列車は null。</summary>
    public object? FarTrain(string number)
    {
        lock (_lock)
        {
            var key = RailData.NormalizeTrain(number);
            return !DiaMode || PendingTrains().Any(p => p.Number == key) ? null : FarView(DateTime.UtcNow, key, ForecastRuns(), single: true);
        }
    }

    private object? FarView(DateTime now, string number, List<TrainRun> runs, bool single)
    {
        if (RunByTrain(number) != null || _data.DiaOf(number) is not { } dia || _data.IsIdleTrial(dia)) return null;
        var from = FirstMarkStop(dia);
        if (from < 0) return null;
        // 走っている列車がこのあと受け持つ列車は、時刻を過ぎていても（遅れて）これから走る。
        // それ以外は、運転日の時刻のまま比べる（NearNow は夜と朝のつなぎ目で前後の日に寄せるので、朝に見た夜の列車が前の日になる）
        // （続きが1周して翌日の列車に戻る終夜運転では、朝の列車を「これから」としない。遅れは3時間まで見る）
        var nowSec = NowSec();
        var start = dia.Stops[from].Dep ?? dia.Stops[from].Arr;
        var chained = NearSec(start) > nowSec - 3 * 3600 && runs.Any(r => IsLaterPartOf(r, number));
        Func<string?, double?> sec = chained ? NearSec : DiaTime.DaySec;
        if (sec(start) is not { } due) return null;
        double? LastOf() => dia.Stops.Skip(from).Select(s => sec(s.Arr ?? s.Dep)).LastOrDefault(t => t != null);
        // 3時〜4時の間、ダイヤグラムはもう次の1日を描いている（運転日の切り替わりは4時）。もう過ぎた列車は、次の日の列車として数える
        if (!chained && nowSec >= DiaTime.Day + DiaTime.DiagramStart && Math.Max(LastOf() ?? due, due) < nowSec)
        {
            sec = t => DiaTime.DaySec(t) + DiaTime.Day;
            due += DiaTime.Day;
        }
        if (dia.Stops[from].StationId is { } sid && _central.OpenAt(number, sid) is { } at)
            due = Math.Max(due, nowSec + (at - now).TotalSeconds * ClockSpeed);
        if (!chained && Math.Max(LastOf() ?? due, due) < nowSec) return null;
        // 始めの駅の時刻を過ぎて走っていない（遅れで消した・早く走り終えた・出せなかった列車）。指示が残っていても、毎秒の図には出さない
        // （今から発車する線になり、消した列車が何十分も遅れて走るように見える）。◆の窓で開いているときは、ダイヤの時刻のまま出す
        var gone = !chained && due < nowSec;
        if (gone && !single) return null;
        var track = dia.Stops[from].StationId is { } id ? _central.TrackOverride(number, id) : null;
        return NotYetRunning(now, dia, number, from, due, track ?? dia.Stops[from].Track, track != null, sec, runs, null,
            chained ? "この列車になる前（前の列車が走っています）" : gone ? "走っていません（始発の時刻を過ぎています）" : "まだ走っていません（先の列車）", withTurn: single, asPlanned: gone);
    }

    /// <summary>
    /// まだ走っていない列車を、走っている列車と同じ形（線と◆）にする。from は◆を置く始めの駅、due はそこを出る時刻（運転日の秒）、
    /// sec はダイヤの時刻の読み方。plans は走っている列車の見込み（単線区間の対向列車を待つ線にする。null なら待たない）。
    /// status は◆の説明（null なら、自動運転列車として出す時刻）。asPlanned なら、due が過ぎていても今からの発車にしない
    /// </summary>
    private object? NotYetRunning(DateTime now, DiaTrain dia, string number, int from, double due, int? startTrack, bool trackFixed,
        Func<string?, double?> sec, List<TrainRun> runs, Dictionary<TrainRun, PlanResult>? plans, string? status, bool withTurn = true, bool asPlanned = false, SectionOrderCache? sectionOrders = null)
    {
        var nowSec = NowSec();
        var speed = ClockSpeed;
        DateTime UtcOf(double daySec) => now.AddSeconds((daySec - nowSec) / speed);
        if (from < 0 || TrainInfo(number) is not { } info || dia.Stops[from].StationId is not { } startId) return null;
        if (!_data.Stations.TryGetValue(startId, out var st) || sec(dia.Stops[from].Dep ?? dia.Stops[from].Arr) is not { } diaDep) return null;
        var leave = asPlanned ? due : Math.Max(due, nowSec); // 時刻を過ぎても出せていなければ、今から
        var shift = leave - diaDep;

        // 線: 始発駅の発車から、ダイヤの時刻をずらして。
        // 単線区間へ出る駅では、反対向きの走っている列車が区間にいる・この列車より先に区間に入る見込みなら、
        // その列車がこの駅に着くまで待つ（走っている列車の線と、単線区間の中で交差させない）
        var forecast = new List<object>();
        var tracks = new List<object>();
        var stationMarks = new List<object>(); // 始発駅の先の、進路を扱う駅の◆
        var before = plans != null ? "出現前" : "先の列車";
        for (var i = from; i < dia.Stops.Count; i++)
        {
            var s = dia.Stops[i];
            if (s.StationId == null || _data.Line.ZoneOfStation(s.StationId) is var z && z < 0) continue;
            double? arrSec = i == from ? null : sec(s.Arr) + shift;
            var depBase = i == from ? leave : sec(s.Dep) + shift;
            // 遅れていれば、停車時間を最小（標準の停車時分）まで縮めて取り戻す（走っている列車の見込みと同じ。ダイヤより早くは出ない）
            if (i != from && sec(s.Dep) is { } diaD && arrSec is { } ar && sec(s.Arr) is { } diaA)
            {
                depBase = Math.Max(diaD, ar + Math.Min(Math.Max(0, diaD - diaA), _data.DefaultDwellSeconds));
                shift = depBase.Value - diaD;
            }
            // この駅の◆で発車時刻を決めていれば、その時刻まで待つ。延びた分は、この先の駅にも足す
            var openAt = _central.OpenAt(number, s.StationId);
            if (i != from && depBase is { } db && openAt is { } oa && nowSec + (oa - now).TotalSeconds * speed is var openSec && openSec > db)
            {
                shift += openSec - db;
                depBase = openSec;
            }
            var cutHere = i != from && _central.StopKind(number, s.StationId) == "打ち切り"; // 打ち切った駅で線を切る（始めの駅で切ると、◆が図から消えて打ち切りを取り消せない）
            var depSec = cutHere ? null : depBase;
            if (plans != null && depSec != null && SingleTrackWait(number, dia, i, z, info.Dir, depSec.Value, shift, plans, runs, UtcOf, speed, now, sectionOrders ??= new(this)) is { } wait && wait > 0)
            {
                if (i != from && arrSec == null) forecast.Add(new { t = UtcOf(depSec.Value), y = (double)z }); // 通過する駅で待つなら、着いて待つ線にする
                shift += wait;
                depSec += wait;
            }
            if (i == from) forecast.Add(new { t = UtcOf(leave), y = (double)z });
            else if (arrSec is { } arr) forecast.Add(new { t = UtcOf(arr), y = (double)z });
            if (depSec is { } dep && dep != (i == from ? leave : arrSec)) forecast.Add(new { t = UtcOf(dep), y = (double)z });
            var track = i == from ? startTrack : _central.TrackOverride(number, s.StationId) ?? s.Track;
            if (track != null) tracks.Add(new { y = z, track });

            // ◆: 始発駅の先の、進路を扱う駅にも置く（出る前から番線・発車時刻・抑止を入れておける。列番と駅で覚えるので、出たあとも効く）
            if (i == from) continue;
            if (!_data.Stations.TryGetValue(s.StationId, out var ms) || !ms.RouteControl || s.Stop == "運停") continue;
            var mTime = arrSec ?? depBase;
            if (mTime == null) continue;
            var terminal = s.StationId == dia.TerminalId || cutHere;
            var mNext = dia.Stops.Skip(i + 1).Select(x => x.StationId)
                .FirstOrDefault(id => id != null && _data.Stations.TryGetValue(id, out var nd) && nd.RouteControl);
            var mOptions = ms.Routes[info.Dir].Arrive.Keys.Concat(ms.Routes[info.Dir].Depart.Keys).Distinct().Order().ToList();
            var mHold = _central.Hold(number, s.StationId);
            var mOverride = _central.TrackOverride(number, s.StationId);
            stationMarks.Add(new
            {
                stationId = s.StationId,
                name = ms.Name,
                passingStation = _data.PassingStations.ContainsKey(s.StationId),
                y = (double)z,
                t = (DateTime?)UtcOf(openAt != null && depSec is { } od ? od : mTime.Value), // 発車時刻を決めた駅は、走っている列車と同じく発車時刻に置く
                arriveAt = (DateTime?)UtcOf(mTime.Value),
                leaveAt = depSec is { } ld ? (DateTime?)UtcOf(ld) : null,
                stops = s.Stop == "停" || terminal,
                source = s.Stop == "停" || terminal ? $"{before}・到着予想" : $"{before}・通過予想",
                openAt = (DateTime?)null,
                openSource = "見込み",
                editable = true,
                draggable = !terminal,
                departAt = openAt,
                held = mHold != HoldKind.None,
                holdArrive = (mHold & HoldKind.Arrive) != 0,
                holdDepart = (mHold & HoldKind.Depart) != 0,
                stopOverride = _central.StopKind(number, s.StationId),
                terminal,
                stopType = s.Stop == "停" ? "停車" : "通過",
                manual = new List<object>(),
                singleNext = mNext != null && _data.IsSingleTrack(s.StationId, mNext) ? mNext : null,
                status = plans != null ? $"出現前（{st.Name}に出す前の列車）" : status,
                track = mOverride ?? s.Track,
                trackSource = mOverride != null ? "集中" : "ダイヤ",
                options = mOptions,
                changeable = mOptions.Count > 1
            });
            if (cutHere) break;
        }
        if (forecast.Count < 2) return null;

        string? next = dia.Stops.Skip(from + 1).Select(x => x.StationId)
            .FirstOrDefault(id => id != null && _data.Stations.TryGetValue(id, out var nd) && nd.RouteControl);
        var options = st.Routes[info.Dir].Depart.Keys.Order().ToList();
        status ??= $"出現前（{_clock.TextAt(UtcOf(leave).AddSeconds(-120 / speed))}ごろ出します）";
        var hold = _central.Hold(number, startId);
        var marker = new
        {
            stationId = startId,
            name = st.Name,
            passingStation = _data.PassingStations.ContainsKey(startId),
            y = (double)_data.Line.ZoneOfStation(startId),
            t = (DateTime?)UtcOf(leave),
            arriveAt = (DateTime?)UtcOf(leave),
            leaveAt = (DateTime?)UtcOf(leave),
            stops = false, // 始発駅は発の◆だけ
            source = $"{before}・発車",
            openAt = (DateTime?)null,
            openSource = "見込み",
            editable = true,
            draggable = true,
            departAt = _central.OpenAt(number, startId),
            held = hold != HoldKind.None,
            holdArrive = (hold & HoldKind.Arrive) != 0,
            holdDepart = (hold & HoldKind.Depart) != 0,
            stopOverride = _central.StopKind(number, startId),
            terminal = false,
            stopType = dia.Stops[from].Stop == "停" ? "停車" : "通過",
            manual = new List<object>(),
            singleNext = next != null && _data.IsSingleTrack(startId, next) ? next : null,
            status,
            track = startTrack,
            trackSource = trackFixed ? "集中" : "ダイヤ",
            options,
            changeable = options.Count > 1
        };
        return new
        {
            train = number,
            type = info.Type,
            direction = info.Dir.Label(),
            pending = true,
            far = plans == null, // 先の列車（出現前の一覧に入っていない）
            history = new List<object>(),
            forecast,
            tracks,
            markers = new List<object> { marker }.Concat(stationMarks).ToList(),
            unyo = _data.Turns.UnyoOf(dia),
            // 後運用の差し替え先の一覧は1列車で20KBを超え、使うのは◆の窓だけ。毎秒の /diagram に載せる先の列車には付けない
            turn = withTurn ? _data.Turns.View(dia) : null
        };
    }

    /// <summary>
    /// 出現前の列車が、ダイヤの i 番目の駅（ゾーン z）から単線区間へ出るとき、反対向きの走っている列車を待つ秒（ロープレ時刻）。待たなくてよければ null。
    /// 反対向きの列車が区間にいる・この列車がその先の駅に着くより前に区間へ入る見込みで、この駅に着くのがこの列車の発車より後なら、着くまで待つ。
    /// depSec はこの駅の発車（ロープレ時刻の秒）、shift はダイヤからのずれ（その先の駅の着に足す）
    /// </summary>
    private double? SingleTrackWait(string number, DiaTrain dia, int i, int z, Dir dir, double depSec, double shift, Dictionary<TrainRun, PlanResult> plans,
        List<TrainRun> runs, Func<double, DateTime> utcOf, double speed, DateTime now, SectionOrderCache sectionOrders)
    {
        var sid = dia.Stops[i].StationId!;
        if (!_data.Stations.TryGetValue(sid, out var a) || !a.RouteControl) return null;
        var j = dia.Stops.FindIndex(i + 1, x => x.StationId != null && _data.Stations.TryGetValue(x.StationId, out var b) && b.RouteControl);
        if (j < 0 || !_data.IsSingleTrack(sid, dia.Stops[j].StationId!)) return null;
        var nextId = dia.Stops[j].StationId!;
        var zb = _data.Line.ZoneOfStation(nextId);
        if (NearSec(dia.Stops[j].Arr ?? dia.Stops[j].Dep) is not { } arrB) return null;
        var (lo, hi) = (Math.Min(z, zb), Math.Max(z, zb));

        // 走行順に入っていれば（ダイヤ運転中）、運転と同じく、走行順で先の対向列車だけを待つ（その列車がこの駅に着くまで）
        if (sectionOrders.Of(sid, nextId) is { } order && order.Contains(number))
        {
            var dep0 = utcOf(depSec);
            DateTime? until = null;
            foreach (var name in order.TakeWhile(t => t != number))
            {
                DateTime? arr = null;
                if (RunByTrain(name) is { } r)
                {
                    if (r.Dir == dir || SectionCleared(r, sid, nextId) || !plans.TryGetValue(r, out var pl) || !pl.ArrAt.TryGetValue(z, out var ra)) continue;
                    arr = ra;
                }
                else if (TrainInfo(name) is { } ni && ni.Dir != dir) arr = PendingTimeAt(name, z, depart: false, now);
                if (arr is { } t && t > dep0 && (until == null || t > until)) until = t;
            }
            return until is { } u ? (u - dep0).TotalSeconds * speed : null;
        }

        double wait = 0;
        for (var guard = 0; guard < 10; guard++)
        {
            var dep = utcOf(depSec + wait);
            var arrive = utcOf(arrB + shift + wait);
            DateTime? until = null;
            foreach (var r in runs.Where(r => r.Dir != dir && r.HasPosition))
            {
                if (!plans.TryGetValue(r, out var pl) || !pl.ArrAt.TryGetValue(z, out var rArr) || rArr <= dep) continue;
                // 区間に入るのが、この列車が先の駅に着くより前か（もう区間にいる・先の駅を出る見込みが早い）
                var inSection = InSection(r, lo, hi);
                var enters = inSection || (pl.DepAt.TryGetValue(zb, out var rDep) && rDep < arrive);
                if (enters && (until == null || rArr > until)) until = rArr;
            }
            if (until == null) break;
            wait += (until.Value - dep).TotalSeconds * speed;
        }
        return wait > 0 ? wait : null;
    }

    private sealed record PlanResult(List<object> Points, Dictionary<int, DateTime> ArrAt, Dictionary<int, DateTime> DepAt);

    private static bool SameTimes(PlanResult a, PlanResult b) =>
        a.ArrAt.Count == b.ArrAt.Count && a.DepAt.Count == b.DepAt.Count
        && a.ArrAt.All(kv => b.ArrAt.TryGetValue(kv.Key, out var v) && v == kv.Value)
        && a.DepAt.All(kv => b.DepAt.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>
    /// 見込みの線の終わり: 行き止まりの番線に入る駅・終着（列車別設定の打ち切りを含む）のゾーン。もう抜けた扱い（Done）の駅も含める。
    /// 大道寺の Y 線・新野崎の5番線などへの入換では、分岐の回路が駅間のゾーンにあるので、最後尾がそこに入ると駅を抜けた扱いになる。
    /// そのときも、終着より先へは線を延ばさない
    /// </summary>
    private static int? PlanEnd(TrainRun r) => r.Stations.FirstOrDefault(s => IsTurnbackTrack(r, s) || s.Terminal)?.Zone;

    /// <summary>スジずらしで決めた発車時刻（そのゾーンが進路を扱う駅なら）。</summary>
    private DateTime? SlideDepart(TrainRun r, int zone) =>
        _data.Line.StationAtZone(zone) is { } sid ? _central.OpenAt(r.Train, sid) : null;

    /// <summary>
    /// 列車の見込み（ダイヤグラムの点線）。今の位置から終着駅（なければ路線の端）まで、標準運転時分で各駅に着く・出る時刻を出す。
    /// 待避線では最低の停車時分まで止め、minDepart（スジずらし・走行順・出発順序で決まる、その駅を出られる最も早い時刻）より前には出ない。
    /// 延びた分は、その先の駅にも足す。停車は水平の線で描く。
    /// </summary>
    private PlanResult Plan(TrainRun r, DateTime now, Func<int, DateTime?> minDepart, Func<int, DateTime?>? minArrive = null,
        Action<int, bool, double>? bent = null)
    {
        // ダイヤ運転中のダイヤの列車: この先はダイヤどおりの線（遅れていればその分ずらす）。過去は実績（history）のまま
        if (DiaMode && r.Dia != null && DiaPlan(r, now, minDepart, minArrive, bent) is { } dp) return dp;

        var step = r.Dir.Step();
        var type = RunType(r);
        var terminal = r.Player.Stops.Count > 0 ? _data.Line.StationIdByName(r.Player.Stops[^1].Name) : null;
        var terminalZone = terminal != null ? _data.Line.ZoneOfStation(terminal) : -1;
        // 行き止まりの番線に入る駅・終着（列車別設定の打ち切りを含む）があれば、線はその駅で切る
        if (PlanEnd(r) is { } cut) terminalZone = cut;

        var points = new List<object> { new { t = now, y = DiagramY(r), row = SidingRow(r) } };
        var arrAt = new Dictionary<int, DateTime>();
        var depAt = new Dictionary<int, DateTime>();
        double extra = 0;
        if (r.Front % 2 == 0 && r.Stations.FirstOrDefault(s => s.Zone == r.Front && !s.Done) is { } curSt)
        {
            // 今いる駅: 待避線の最低の停車時分の残り（入りきる前なら全部）と、決められた発車時刻
            var leave = now;
            if (IsLoopTrack(r, curSt))
            {
                var left = curSt.LoopArrivedUtc is { } la ? _data.MinLoopDwellSeconds - (now - la).TotalSeconds : _data.MinLoopDwellSeconds;
                if (left > 0) leave = now.AddSeconds(left);
            }

            if (minDepart(r.Front) is { } md && md > leave) leave = md;
            arrAt[r.Front] = now;
            depAt[r.Front] = leave;
            if (leave > now)
            {
                extra += (leave - now).TotalSeconds;
                points.Add(new { t = leave, y = (double)r.Front });
            }
        }

        for (var z = (r.Front % 2 == 0 ? r.Front : r.Front + step) + (r.Front % 2 == 0 ? 2 * step : 0);
             _data.Line.StationAtZone(z) is { } sid; z += 2 * step)
        {
            if (terminalZone >= 0 && (z - terminalZone) * step > 0) break; // 終着より先（入換で終着の先の分岐まで出ていても、線は延ばさない）
            if (_model.SecondsTo(type, r.Dir, r.Front, r.Fraction, sid) is not { } sec) { if (z == terminalZone) break; continue; }
            var arr = now.AddSeconds(sec + Loss(r, r.Front, z) + extra);
            arrAt[z] = arr;
            points.Add(new { t = arr, y = (double)z });
            if (z == terminalZone) break;

            // この駅の停車時分: 標準運転時分の値。待避線なら最低の停車時分まで延ばし、決められた発車時刻より前には出ない
            var modelDwell = _model.DwellAt(type, r.Dir, sid);
            var dwell = modelDwell;
            if (r.Stations.FirstOrDefault(s => s.Zone == z && !s.Done) is { } zs && IsLoopTrack(r, zs))
                dwell = Math.Max(modelDwell, Math.Max(_data.DefaultDwellSeconds, _data.MinLoopDwellSeconds));
            var dep = arr.AddSeconds(dwell);
            if (minDepart(z) is { } md2 && md2 > dep) dep = md2;
            depAt[z] = dep;
            extra += (dep - arr).TotalSeconds - modelDwell;
            if (dep > arr) points.Add(new { t = dep, y = (double)z });
        }

        AddSidingWait(r, points, now, depAt.TryGetValue(r.Front, out var sidingLeave) ? sidingLeave : null);
        return new PlanResult(points, arrAt, depAt);
    }

    /// <summary>
    /// ダイヤ運転中の見込み: この先の駅を、ダイヤの着・発の時刻に、いまの遅れの分だけ遅らせて引く。
    /// 遅れ = 今いる駅ならダイヤの発車時刻からの遅れ（まだ発車時刻前なら0）、駅間なら次の駅に着く見込み（標準運転時分）とダイヤの着の差（早着は0）。
    /// 時刻はロープレ時刻なので、ダイヤグラムの横軸（実時間）に直す（時計を早回ししていれば、その速さで割る）。
    /// minDepart（スジずらし・走行順・出発順序）でダイヤより遅く出る駅は、その時刻に出し、延びた分をこの先の駅にも足す
    /// </summary>
    private PlanResult? DiaPlan(TrainRun r, DateTime now, Func<int, DateTime?> minDepart, Func<int, DateTime?>? minArrive,
        Action<int, bool, double>? bent = null)
    {
        var step = r.Dir.Step();
        var nowSec = NowSec();
        var speed = _clock.Now != null && _clock.Speed > 0 ? _clock.Speed : 1;
        DateTime Utc(double sec) => now.AddSeconds((sec - nowSec) / speed);

        // 線の終わり: ダイヤで線区の最後の駅（打ち切り・行き止まりの番線があればそこ）
        var lastDia = r.Dia!.Stops.LastOrDefault(s => s.StationId != null && _data.Line.ZoneOfStation(s.StationId) >= 0);
        if (lastDia == null) return null;
        var terminalZone = _data.Line.ZoneOfStation(lastDia.StationId!);
        if (PlanEnd(r) is { } cut) terminalZone = cut;

        double? Arr(string sid) => DiaSec(r, sid, depart: false);
        double? Dep(string sid) => DiaSec(r, sid, depart: true);

        // 遅れ
        double shift = 0;
        var lossZone = r.Front; // 速度規制の分を、ここまで足した
        var atStation = r.Front % 2 == 0 && _data.Line.StationAtZone(r.Front) is { } curSid && r.Dia.Stops.Any(s => s.StationId == curSid);
        if (atStation)
        {
            if (Dep(_data.Line.StationAtZone(r.Front)!) is { } d) shift = Math.Max(0, nowSec - d);
        }
        else
        {
            for (var z = r.Front + step; _data.Line.StationAtZone(z) is { } sid || z % 2 != 0; z += step)
            {
                if (_data.Line.StationAtZone(z) is not { } s2 || Arr(s2) is not { } a) continue;
                if (_model.SecondsTo(RunType(r), r.Dir, r.Front, r.Fraction, s2) is { } sec)
                {
                    shift = Math.Max(0, nowSec + sec + Loss(r, r.Front, z) - a);
                    lossZone = z;
                }
                break;
            }
        }

        var points = new List<object> { new { t = now, y = DiagramY(r), row = SidingRow(r) } };
        var arrAt = new Dictionary<int, DateTime>();
        var depAt = new Dictionary<int, DateTime>();
        var first = r.Front % 2 == 0 ? r.Front : r.Front + step;
        for (var z = first; _data.Line.StationAtZone(z) is { } sid; z += 2 * step)
        {
            if ((z - terminalZone) * step > 0) break; // 終着より先
            if (Arr(sid) is not { } a || Dep(sid) is not { } d) { if (z == terminalZone) break; continue; }
            var here = z == r.Front && atStation;
            if ((z - lossZone) * step > 0)
            {
                shift += Loss(r, lossZone, z);
                lossZone = z;
            }
            var arr = here ? now : Utc(a + shift);
            if (arr < now) arr = now;
            // 先の列車に詰まる（駅間で追いつく・同じ番線がまだふさがっている）なら、その分だけ遅く着く（線の傾きが寝る）。延びた分は、この先の駅にも足す
            if ((z != r.Front || !atStation) && minArrive?.Invoke(z) is { } ma && ma > arr)
            {
                bent?.Invoke(z, false, (ma - arr).TotalSeconds * speed);
                shift += (ma - arr).TotalSeconds * speed;
                arr = ma;
            }
            // 遅れていれば、停車時間を最小（標準の停車時分 DefaultDwellSeconds。ダイヤの停車時間より長くはしない）まで縮めて、最速で出る。
            // 縮めた分だけ遅れを取り戻す（24分着・26分発に2分遅れて着けば、26分着・26分20秒発）。ダイヤより早くは出ない。今いる駅は、今から出られる
            var minDwell = Math.Min(Math.Max(0, d - a), _data.DefaultDwellSeconds);
            var depSec = here ? Math.Max(d, nowSec) : Math.Max(d, a + shift + minDwell);
            shift = Math.Max(0, depSec - d);
            var dep = Utc(depSec);
            if (dep < arr) dep = arr;
            arrAt[z] = arr;
            if (z != r.Front || !atStation) points.Add(new { t = arr, y = (double)z });
            if (z == terminalZone) break;
            // スジずらし（◆を横にずらした発車時刻）・走行順・出発順序で、ダイヤより遅く出るなら、その時刻に出る。延びた分は、この先の駅にも足す
            if (minDepart(z) is { } md && md > dep)
            {
                bent?.Invoke(z, true, (md - dep).TotalSeconds * speed);
                shift += (md - dep).TotalSeconds * speed;
                dep = md;
            }
            depAt[z] = dep;
            if (dep > arr) points.Add(new { t = dep, y = (double)z });
        }

        AddSidingWait(r, points, now, depAt.TryGetValue(r.Front, out var sidingLeave) ? sidingLeave : null);
        return points.Count > 1 ? new PlanResult(points, arrAt, depAt) : null;
    }

    /// <summary>shuntSeconds に書いていない入換にかかる秒数。</summary>
    public const int DefaultShuntMoveSeconds = 75;

    /// <summary>
    /// 引上線・入換線（新野崎の5番線、大道寺のY線など）にいる始発の列車の見込み: スタフの入換時刻まではその段にいて、
    /// 入換にかかる秒数（shuntSeconds、なければ 75 秒）で出る番線へ移る。入れないと、引上線にいる間ずっと出る番線にいることになり、
    /// その番線を使う列車と番線の競合に見えてしまう。入換時刻が書かれていなければ、発車の入換の秒数前まで引上線にいるものとする
    /// </summary>
    private void AddSidingWait(TrainRun r, List<object> points, DateTime now, DateTime? leave)
    {
        if (r.Front % 2 != 0 || SidingRow(r) is not { } row || _data.Line.StationAtZone(r.Front) is not { } sid
            || !_data.Stations.TryGetValue(sid, out var st)) return;
        // ここから出る列車だけ（終着で引上線に入った列車は、そのまま引上線にいる）
        if (r.Dia?.Stops.FirstOrDefault(s => s.StationId == sid) is not { Dep: not null } diaStop) return;
        var track = r.Stations.FirstOrDefault(s => s.Zone == r.Front)?.Track ?? diaStop.Track;
        var speed = _clock.Now != null && _clock.Speed > 0 ? _clock.Speed : 1;
        var move = (track != null && st.ShuntSeconds.TryGetValue($"{row}>{track}", out var sec) ? sec : DefaultShuntMoveSeconds) / speed;
        DateTime? start = ShuntSec(r.Dia.Number) is { } t ? now.AddSeconds((t - NowSec()) / speed)
            : leave?.AddSeconds(-move);
        if (start == null) return;
        var s0 = start.Value < now ? now : start.Value;
        if (leave is { } l && s0.AddSeconds(move) > l) s0 = l.AddSeconds(-move) < now ? now : l.AddSeconds(-move);
        var y = (double)r.Front;
        points.Insert(1, new { t = s0, y, row = (string?)row });
        points.Insert(2, new { t = s0.AddSeconds(move), y, row = (string?)null });
    }

    /// <summary>
    /// 駅ごとの出発順序（ダイヤグラム・管理画面の編集用）。その駅をこれから通る列車（上下とも）を、順序の指定があればその順、
    /// なければ発車（通過）の見込みの順に並べる。番線を変えられるか・競合の注意も付ける。
    /// </summary>
    public object OrdersView()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            var list = new List<object>();
            var plannedAll = PlannedTrains();
            var ranks = ForecastRanks(plannedAll);
            foreach (var station in _data.ControlStations)
            {
                // 出発順序は上り・下りで別々（片方だけ自動に戻せる）
                var orders = new Dictionary<Dir, List<string>>
                {
                    [Dir.Down] = CentralOrder(station.Id, Dir.Down)?.ToList() ?? new List<string>(),
                    [Dir.Up] = CentralOrder(station.Id, Dir.Up)?.ToList() ?? new List<string>()
                };
                // 自動のときの並び（ダイヤ運転中は、ダイヤグラムで調整したダイヤの発の順）
                var auto = new Dictionary<Dir, List<string>>
                {
                    [Dir.Down] = (DiaMode ? _orderPlan?.Depart.GetValueOrDefault((station.Id, Dir.Down)) : null) ?? new List<string>(),
                    [Dir.Up] = (DiaMode ? _orderPlan?.Depart.GetValueOrDefault((station.Id, Dir.Up)) : null) ?? new List<string>()
                };
                var here = _runs.Values
                    .Where(r => r.HasPosition)
                    .Select(r => (Run: r, St: r.Stations.FirstOrDefault(s => s.St.Id == station.Id && !s.Done)))
                    .Where(x => x.St != null && !IsCutOff(x.Run, x.St))
                    .ToList();

                // 表示の並び（在線位置の画面の出発・到着の枠）: RouteEngine.Forecast.cs（ForecastRanks）
                var down = ranks.GetValueOrDefault((station.Id, Dir.Down));
                var upr = ranks.GetValueOrDefault((station.Id, Dir.Up));
                ForecastRank? RankOf(Dir d) => d == Dir.Down ? down : upr;

                var trains = here
                    .Select(x =>
                    {
                        double? sec = x.St!.IsStart ? 0 : _model.SecondsTo(RunType(x.Run), x.Run.Dir, x.Run.Front, x.Run.Fraction, station.Id);
                        var arriveSec = sec;
                        if (sec != null) sec += DwellSeconds(x.Run, x.St); // 待避線なら最低の停車時分
                        var order = orders[x.Run.Dir];
                        var entered = x.Run.Requests.Any(q => q.Station == x.St && !q.Released && q.CancelledUtc == null
                                                              && q.Def.Circuits.Any(x.Run.Player.TrackCircuits.Contains));
                        return new
                        {
                            train = x.Run.Train,
                            type = x.Run.Type,
                            direction = x.Run.Dir.Label(),
                            stop = x.St.StopType,
                            eta = sec is { } s ? now.AddSeconds(s) : (DateTime?)null,
                            index = order.IndexOf(x.Run.Train),
                            autoIndex = auto[x.Run.Dir].IndexOf(x.Run.Train),
                            track = x.St.Track,
                            trackSource = x.St.TrackSource,
                            options = x.St.Options.ToList(), // 写す（JSON にするのはロックの外）
                            changeable = x.St.Options.Count > 1 && !entered && !(x.St.IsStart && x.St.ShuntFrom != null && x.St.Shunt == GroupState.Requested),
                            warning = order.Count > 0 ? OrderWarning(x.Run, x.St, order) : "",
                            // 指定した発車時刻（ダイヤグラムのスジずらし・出発順序の手打ち）。この30秒前まで出発を開通させない
                            departAt = _central.OpenAt(x.Run.Train, x.St.St.Id),
                            departable = !x.St.Terminal && !IsTurnbackTrack(x.Run, x.St) && x.St.Depart != GroupState.Requested,
                            // その駅で運転を終える列車（終着・行き止まりの番線）。出発順序には出さず、到着順序にだけ出す
                            ends = x.St.Terminal || IsTurnbackTrack(x.Run, x.St),
                            // もうこの駅に着いている（始発・停車中・通過中）。到着順序には出さない
                            arrived = x.St.IsStart || (x.Run.Front - x.St.Zone) * x.Run.Dir.Step() >= 0,
                            // この駅に着く（通過する）見込みの時刻。到着順序はこの順
                            arrive = arriveSec is { } a ? now.AddSeconds(a) : (DateTime?)null,
                            // 出発抑止中（順序に入っていても、ほかの列車を先に出す）
                            held = (_central.Hold(x.Run.Train, station.Id) & HoldKind.Depart) != 0,
                            // 在線位置の画面の並び（出発・到着）。小さいほど先
                            departRank = RankOf(x.Run.Dir)?.Depart.GetValueOrDefault(x.Run.Train, int.MaxValue) ?? int.MaxValue,
                            arriveRank = RankOf(x.Run.Dir)?.Arrive.GetValueOrDefault(x.Run.Train, int.MaxValue) ?? int.MaxValue,
                            status = Status(x.Run, x.St)
                        };
                    })
                    .OrderBy(x => x.index < 0 ? int.MaxValue : x.index)
                    .ThenBy(x => x.held)
                    .ThenBy(x => x.autoIndex < 0 ? int.MaxValue : x.autoIndex)
                    .ThenBy(x => x.eta ?? DateTime.MaxValue)
                    .ToList();
                list.Add(new
                {
                    station = station.Id,
                    name = station.Name,
                    loopTrack = _data.PassingStations.TryGetValue(station.Id, out var ps) ? $"下り{ps.DownTrack}・上り{ps.UpTrack}番線" : null,
                    // 指定中: 順序の列車が1本でもいま走っている（退出した列車だけの古い指定は数えない）。上り・下り別にも出す
                    fixedOrder = trains.Any(t => t.index >= 0),
                    fixedUp = trains.Any(t => t.index >= 0 && t.direction == "上り"),
                    fixedDown = trains.Any(t => t.index >= 0 && t.direction == "下り"),
                    // 入れ物の出発順序の出所（走行順から合わせただけの並びには付かない）
                    orderByUp = _central.OrderMark(station.Id, Dir.Up)?.View(),
                    orderByDown = _central.OrderMark(station.Id, Dir.Down)?.View(),
                    trains,
                    // ダイヤ運転中の、まだ走っていない後運用の列車（在線位置の画面の到着・出発の表だけに出す。出発順序の編集には出さない）
                    planned = plannedAll.Where(p => PlannedPasses(p, station.Id) && !trains.Any(t => t.train == p.Train)).Select(p => new
                    {
                        train = p.Train,
                        type = p.Dia.Type,
                        direction = p.Dir.Label(),
                        from = p.From?.Train,
                        planned = true,
                        ends = p.Dia.TerminalId == station.Id,
                        arrived = p.StartId == station.Id,
                        departRank = RankOf(p.Dir)?.Depart.GetValueOrDefault(p.Train, int.MaxValue) ?? int.MaxValue,
                        arriveRank = RankOf(p.Dir)?.Arrive.GetValueOrDefault(p.Train, int.MaxValue) ?? int.MaxValue
                    }).ToList()
                });
            }

            return list;
        }
    }

    /// <summary>
    /// 単線区間（駅間）ごとの走行順（編集用）。これからその区間を通る列車（上下とも）を、走行順の指定があればその順、
    /// なければ区間に入る見込みの順に並べる。
    /// </summary>
    public object SectionsView()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            var list = new List<object>();
            foreach (var (a, b) in _data.SingleTrackSections)
            {
                var order = CentralSectionOrder(a, b)?.ToList() ?? new List<string>();
                // 自動のときの並び（ダイヤ運転中は、ダイヤグラムで調整したダイヤの、区間に入る発の順。在線位置の画面の走行順の表もこの順）。
                // 出現前の自動運転列車（三郷に出す下りなど）も、出す駅の発車時刻で同じ並びに入れる（出てからでないと表に出なかった）
                // 出す駅から入る区間だけでなく、その先で通る区間（赤山町〜西赤山など）にも出す。並びは運転と同じ（EffectiveSectionOrder）
                var pending = PendingSectionEntries(a, b);
                // 手で決めた並びがあっても、運転と同じ並び（決めた列車どうしの前後だけを入れ替え、ほかの列車・出現前の列車は自動の順の位置）で出す
                // 待たない出現前の列車（抑止中など）は運転の並びに入らないが、手で決めていれば決めた位置に出す（末尾に出すと、次に並べ替えて決定したときに末尾で決まる）
                var auto = PlaceManual(EffectiveSectionOrder(a, b) ?? [], order, t => pending.Any(x => x.P.Number == t));
                var nowSec = NowSec();
                var speed = ClockSpeed;
                var trains = _runs.Values.Where(r => r.HasPosition && !SectionCleared(r, a, b))
                    .Select(r =>
                    {
                        var entry = r.Dir == Dir.Down
                            ? (_data.Line.ZoneOfStation(a) < _data.Line.ZoneOfStation(b) ? a : b)
                            : (_data.Line.ZoneOfStation(a) < _data.Line.ZoneOfStation(b) ? b : a);
                        var es = r.Stations.FirstOrDefault(s => s.St.Id == entry);
                        double? sec = es == null || es.Done ? 0 : es.IsStart ? 0 : _model.SecondsTo(RunType(r), r.Dir, r.Front, r.Fraction, entry);
                        if (sec != null && es is { Done: false }) sec += DwellSeconds(r, es);
                        return new
                        {
                            train = r.Train,
                            type = r.Type,
                            direction = r.Dir.Label(),
                            from = _data.Line.StationName(entry),
                            eta = sec is { } s ? now.AddSeconds(s) : (DateTime?)null,
                            index = order.IndexOf(r.Train),
                            autoIndex = IndexIn(auto, r.Train),
                            status = es is { Done: false } ? Status(r, es) : "区間内"
                        };
                    })
                    .Concat(pending.Select(x => new
                    {
                        train = x.P.Number,
                        type = x.Info.Type,
                        direction = x.Info.Dir.Label(),
                        from = _data.Line.StationName(x.Entry),
                        eta = (DateTime?)now.AddSeconds((x.T - nowSec) / speed),
                        index = order.IndexOf(x.P.Number),
                        autoIndex = IndexIn(auto, x.P.Number),
                        status = (x.P.User ? "乗務前" : "出現前") + (x.P.Held ? "（抑止中）" : "")
                    }))
                    .OrderBy(x => x.autoIndex < 0 ? int.MaxValue : x.autoIndex)
                    .ThenBy(x => x.index < 0 ? int.MaxValue : x.index)
                    .ThenBy(x => x.eta ?? DateTime.MaxValue)
                    .ToList();
                list.Add(new
                {
                    a, b,
                    name = $"{_data.Line.StationName(a)}〜{_data.Line.StationName(b)}",
                    fixedOrder = trains.Any(t => t.index >= 0),
                    orderBy = _central.SectionOrderMark(a, b)?.View(), // 入れ物の走行順の出所（出発順序から合わせただけの並びには付かない）
                    trains
                });
            }

            return list;
        }
    }

    private static int IndexIn(IReadOnlyList<string> list, string train)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == train) return i;
        return -1;
    }

    /// <summary>列車走行位置に出す列車: 本線・旅客ホーム側の回路に少しでもいる。編成全体が側線・留置線に入ったら出さない。</summary>
    private bool VisibleOnPassengerMap(TrainRun run) =>
        run.HasPosition && _data.Line.HasPassengerCircuit(run.Player.TrackCircuits)
        && !run.Train.StartsWith("連") && !run.Train.StartsWith("解"); // 増結・解放用の入換列番は旅客案内の対象外

    private static bool NonPassengerService(TrainRun run) => run.NumberKind == "回送" || run.Type == "回送";

    private static string PassengerMapLabel(TrainRun run)
    {
        if (NonPassengerService(run))
            return run.Train.StartsWith("試") || run.Dia?.TypeLabel == "試運転" ? "試運転" : "回送";
        return run.Dia is { } dia && dia.Type == run.NumberKind ? dia.TypeLabel : run.NumberKind;
    }

    // 非営業列車がその駅で行う扱いと所定時刻。停車・着止まりを通過として案内しない。
    private static (string Action, string? Time) NonPassengerCall(DiaStop stop, string? change)
    {
        if (change == "打ち切り") return ("着", stop.Arr ?? stop.Dep);
        if (change == "通過" || change != "停車" && stop.Stop == "通") return ("通過", stop.Dep ?? stop.Arr);
        return stop.Dep != null ? ("発", stop.Dep) : ("着", stop.Arr);
    }

    /// <summary>
    /// 列車走行位置（passenger.html）で列車を押したとき: 行き先・編成（車両運用の割り当て。PassengerCars）と、お客様が乗り降りする駅の定刻着・到着見込み。
    /// 信号場は出さない。打ち切りの駅で終える。在線していない列車は null。
    /// 増結車の付く列車は、coupling の区間にいれば編成を coupled（増結車を含む）にする。
    /// </summary>
    public object? PassengerTrain(string train, PassengerCars cars, PassengerCars? coupled = null, Coupling? coupling = null)
    {
        lock (_lock)
        {
            var run = _runs.Values.FirstOrDefault(r => VisibleOnPassengerMap(r) && r.Train == train);
            if (run == null) return null;
            if (coupled != null && coupling != null)
            {
                // その駅に着いたか、通り過ぎたか
                bool Reached(string? id) => id != null && (run.ActualArr.ContainsKey(id) || run.ActualDep.ContainsKey(id)
                    || _data.Line.ZoneOfStation(id) is var zone && zone >= 0 && (run.Rear - zone) * run.Dir.Step() > 0);
                var partners = CouplingPartnerNumbers(coupling.ParentTrain);
                if (PassengerCars.IsCoupled(coupling, Reached(coupling.AfterStation), _runs.Values.Any(r => partners.Contains(r.Train)),
                        Reached(coupling.BeforeStation), _runs.Values.Any(r => r.Train == "解" + run.Train)))
                    cars = coupled;
            }
            var nonPassenger = NonPassengerService(run);
            var rows = new List<object>();
            var dest = "";
            if (run.Dia is { } dia)
            {
                // 通り過ぎた最後の駅（発車の実績があるか、最後尾がその駅より先）
                var lastPassed = dia.Stops.FindLastIndex(stop =>
                {
                    if (stop.StationId is not { } id) return false;
                    var zone = _data.Line.ZoneOfStation(id);
                    return run.ActualDep.ContainsKey(id) || zone >= 0 && (run.Rear - zone) * run.Dir.Step() > 0;
                });
                for (var i = 0; i < dia.Stops.Count; i++)
                {
                    var s = dia.Stops[i];
                    var change = s.StationId is { } sid ? StopChange(train, dia, sid) : null;
                    var end = change == "打ち切り";
                    // 臨時停車の運転停車（乗り降りしない）は、案内の行き先・停車駅に入れない
                    var passengerStop = change == "停車" && !(s.StationId is { } os && _central.StopKind(train, os) == "運転停車") || (change != "通過" && change != "停車" && s.Stop is not ("通" or "運停"));
                    if ((nonPassenger ? s.StationId is { } lineId && _data.Line.ZoneOfStation(lineId) >= 0 : end || passengerStop) && !(s.StationId?.EndsWith("S") == true || s.Name.Contains("信号場") || s.Name is "江原信" or "珠川信"))
                    {
                        dest = s.Name;
                        var call = NonPassengerCall(s, change);
                        var scheduled = nonPassenger ? call.Time : StopArr(dia, s) ?? s.Dep; // 着時刻のない駅（始発・発時刻だけの駅）は発時刻。催物用臨停設定の臨時停車は、通過時刻 − 停車時間
                        var arrived = s.StationId != null && run.ActualArr.ContainsKey(s.StationId);
                        var passed = i <= lastPassed;
                        // 到着見込み: 遅れがあれば定刻に足す。なければ、次の駅だけ走行時間から見込む
                        var scheduledSeconds = NearSec(scheduled);
                        double? expectedSeconds = !passed && !arrived && run.Delay is { } delay && scheduledSeconds is { } sec
                            ? sec + Math.Max(0, delay) + (s.StationId != null ? RestrictionExtra(run, s.StationId) : 0) : null;
                        if (expectedSeconds == null && !passed && !arrived && scheduled != null
                            && _clock.Now is { } now && s.StationId is { } nextId
                            && (_data.Line.ZoneOfStation(nextId) - run.Front) * run.Dir.Step() > 0
                            && _data.Line.ZoneOfStation(nextId) >= 0
                            && _model.SecondsTo(RunType(run), run.Dir, run.Front, run.Fraction, nextId) is { } remaining)
                        {
                            // 4時前は、時刻表と同じく前の日の24時以降として数える（定刻の 24:35 と比べられるように）
                            var nowSeconds = DiaTime.DaySec(now.TotalSeconds);
                            expectedSeconds = nowSeconds + remaining + Loss(run, run.Front, _data.Line.ZoneOfStation(nextId));
                        }
                        var expected = expectedSeconds is { } eta ? DiaTime.Format(eta) : null;
                        // 到着見込みが定刻より後の分（画面で赤く出す）
                        var isLate = expectedSeconds is { } estimate && scheduledSeconds is { } plan
                            && Math.Floor(Math.Round(estimate) / 60) > Math.Floor(plan / 60);
                        rows.Add(new { name = s.Name, scheduled, expected, isLate, action = nonPassenger ? call.Action : null });
                    }
                    if (end) break;
                }
                // 行き先は時刻表の行き先。司令が途中で打ち切りにしたときだけ、打ち切りの駅
                if (!dia.Stops.Any(s => s.StationId is { } sid && _central.StopOverride(train, sid) == "打ち切り") && dia.Dest.Length > 0) dest = dia.Dest;
            }
            return new { train, dest, nonPassenger, cars = cars.Cars, formation = cars.Formation, averageOccupancy = run.Player.AverageOccupancy, stops = rows };
        }
    }

    /// <summary>
    /// ダイヤの時刻＋今の遅れ の見込みに足す、速度規制の分（秒）。駅にいれば、そこからの分。駅間なら、次の駅に着く見込みが
    /// 定刻＋遅れ より延びる分と、その先の分。
    /// </summary>
    private double RestrictionExtra(TrainRun run, string stationId)
    {
        if (Speeds is not { HasAny: true } speeds || !run.HasPosition) return 0;
        var step = run.Dir.Step();
        var target = _data.Line.ZoneOfStation(stationId);
        if (target < 0 || (target - run.Front) * step <= 0) return 0;
        var delay = Math.Max(0, run.Delay ?? 0);
        // 遅れ（Delay）は連動駅の出発でしか変わらないので、そのあとに規制を通っていれば、今の位置から遅れを出す
        var passed = PassedRestriction(run, speeds);
        if (run.Front % 2 == 0)
        {
            var late = passed && _data.Line.StationAtZone(run.Front) is { } here && !run.ActualDep.ContainsKey(here) && DiaSec(run, here, depart: true) is { } dep
                ? Math.Max(0, NowSec() - dep - delay) : 0;
            return late + Loss(run, run.Front, target);
        }

        // 次のダイヤの駅
        var next = run.Front + step;
        while (next != target && _data.Line.StationAtZone(next) is { } sid && DiaSec(run, sid, depart: false) == null) next += 2 * step;
        var toNext = Loss(run, run.Front, next);
        double extra = 0;
        if ((toNext > 0 || passed)
            && _data.Line.StationAtZone(next) is { } nextId && DiaSec(run, nextId, depart: false) is { } due
            && _model.SecondsTo(RunType(run), run.Dir, run.Front, run.Fraction, nextId) is { } sec)
            extra = Math.Max(0, NowSec() + sec + toNext - due - delay);
        else extra = toNext; // ダイヤの時刻がない
        return extra + speeds.LossSeconds(RunType(run), run.Dir, next, 0, target);
    }

    /// <summary>最後に出発の実績がついた駅から今の位置までに、速度規制の範囲があるか。</summary>
    private bool PassedRestriction(TrainRun run, SpeedRestrictions speeds)
    {
        for (var (z, n) = (run.Front, 0); n < 12; z -= run.Dir.Step(), n++)
        {
            if (z != run.Front && _data.Line.StationAtZone(z) is { } sid && run.ActualDep.ContainsKey(sid)) return false;
            if (speeds.MaxKmh(z, run.Dir) != null) return true;
        }
        return false;
    }

    /// <summary>発車案内の1本。EventDia があれば、時刻表では通過の駅（その時刻表の EventIndex 番目）: 催物用臨停設定で臨時停車になるときだけ出す。</summary>
    private sealed record PassengerDeparture(string Train, string Kind, string Dest, string Time, int? Track, Dir Direction, double Seconds, DiaTrain? EventDia = null, int EventIndex = -1);
    private ILookup<string, PassengerDeparture>? _departuresByStation; // 時刻表が変わったとき（臨時列車の適用・取消）だけ作り直す
    private object? _departuresDia; // _departuresByStation を作ったときのダイヤの表

    private static readonly string[] PassengerKindOrder = ["特急", "快急", "急行", "区急", "準急", "普通"];
    private ILookup<string, string>? _passengerKinds; // 所定の時刻表から一度だけ作る

    /// <summary>
    /// 駅に「普段」止まる種別（駅 → 種別）: その駅を走るその種別の列車のうち、1割以上が止まるもの。
    /// 浜園の特急のように、臨時停車のときだけ止まるものは入らない（発車案内では「臨時停車」と出す）。
    /// </summary>
    private ILookup<string, string> PassengerKinds() => _passengerKinds ??= _data.BaseDia.Values.Where(t => PassengerKindOrder.Contains(t.Type))
        .SelectMany(t => t.Stops.Where(s => s.StationId != null).Select(s => (Id: s.StationId!, Kind: t.Type, Stop: s.Stop == "停")))
        .GroupBy(x => (x.Id, x.Kind))
        .Where(g => g.Count(x => x.Stop) * 10 >= g.Count())
        .ToLookup(g => g.Key.Id, g => g.Key.Kind);

    /// <summary>時刻表の、駅ごとのお客様が乗れる発車（回送を除く。終着の駅は含めない）。時刻の順。</summary>
    private ILookup<string, PassengerDeparture> BuildPassengerDepartures()
    {
        var entries = new List<(string Station, PassengerDeparture Train)>();
        foreach (var dia in _data.Dia.Values)
        {
            if (dia.Type == "回送" || TrainInfo(dia.Number) is not { } info) continue;
            var dest = dia.Stops.LastOrDefault(s => s.Stop == "停");
            if (dest == null) continue;
            foreach (var stop in dia.Stops)
            {
                // 最後の停車駅は終着なので出さない。ただし発時刻があり、行き先がその先（路線の外）なら、そこからも発車する
                if (stop == dest && (stop.Dep == null || dia.Dest.Length == 0 || stop.Name == dia.Dest)) break;
                // 通過の駅は、催物用臨停設定で臨時停車になりうる種別だけ（出すかは、案内のときに設定を見て決める。発は通過時刻）
                // 秒は運転日の秒（4時前は翌日。NowSec と比べる）
                if (stop.Stop == "通" && stop.StationId != null && EventStops.KindOrder.Contains(dia.Type) && (stop.Dep ?? stop.Arr) is { } passAt && DiaTime.DaySec(passAt) is { } passSec)
                {
                    entries.Add((stop.StationId, new PassengerDeparture(dia.Number, dia.Type, dia.Dest.Length > 0 ? dia.Dest : dest.Name, passAt, stop.Track, info.Dir, passSec, dia, dia.Stops.IndexOf(stop))));
                    continue;
                }
                if (stop.Stop != "停" || stop.StationId == null || stop.Dep == null || DiaTime.DaySec(stop.Dep) is not { } sec) continue;
                entries.Add((stop.StationId, new PassengerDeparture(dia.Number, dia.Type, dia.Dest.Length > 0 ? dia.Dest : dest.Name, stop.Dep, stop.Track, info.Dir, sec)));
            }
        }
        return entries.OrderBy(e => e.Train.Seconds).ToLookup(e => e.Station, e => e.Train);
    }

    // 本線に在線する非営業列車について、その駅の次の扱いを返す。
    private PassengerDeparture? NonPassengerBoardRow(TrainRun run, string id, int zone, double now)
    {
        var step = run.Dir.Step();
        if (run.ActualDep.ContainsKey(id) || (run.Rear - zone) * step > 0) return null;
        var end = PlanEnd(run);
        if (end is { } endZone && (zone - endZone) * step > 0) return null;
        var station = run.Stations.FirstOrDefault(s => s.St.Id == id);
        if (station?.Done == true) return null;

        var dia = run.Dia;
        var stop = dia?.Stops.FirstOrDefault(s => s.StationId == id);
        var change = StopChange(run.Train, dia, id);
        var plan = _orderPlan?.Times.GetValueOrDefault((run.Train, id));
        if (stop != null)
        {
            var call = NonPassengerCall(stop, change);
            if (call.Action == "着" && run.ActualArr.ContainsKey(id)) return null;
            if (call.Time is { } time && NearSec(time) is { } seconds)
            {
                var orderAt = (call.Action == "着" ? plan?.Arr : plan?.Dep) ?? seconds + Math.Max(0, run.Delay ?? 0);
                return new PassengerDeparture(run.Train, "回送", "", time, station?.Track ?? stop.Track, run.Dir, orderAt);
            }
            if (call.Action != "通過") return null;
        }

        // スタフに通過時刻を載せていない途中駅。列車がこの先の駅まで走ることを確認してから見込む。
        if ((zone - run.Front) * step <= 0 || change is "停車" or "打ち切り" || station?.Terminal == true) return null;
        var line = _data.Line;
        var gameStop = run.Player.Stops.FirstOrDefault(s => line.StationIdByName(s.Name) == id);
        if (change != "通過" && (station?.StopType is "停車" or "運転停車" || StopTypeLabel(gameStop?.StopType) != "通過")) return null;
        bool Beyond(string? sid)
        {
            var z = sid != null ? line.ZoneOfStation(sid) : -1;
            return z >= 0 && (z - zone) * step > 0;
        }
        var continues = dia != null ? dia.Stops.Any(s => Beyond(s.StationId))
            : run.Player.Stops.Any(s => Beyond(line.StationIdByName(s.Name)));
        if (!continues && !(end is { } terminal && (terminal - zone) * step > 0)) return null;
        var estimate = plan?.Arr;
        if (estimate == null && _model.SecondsTo(RunType(run), run.Dir, run.Front, run.Fraction, id) is { } left)
            estimate = now + left;
        return estimate is { } eta ? new PassengerDeparture(run.Train, "回送", "", DiaTime.Format(eta), station?.Track,
            run.Dir, eta) : null;
    }

    /// <summary>
    /// 列車走行位置で駅を押したときの発車案内: 方面ごとに、これから発車する4本（定刻発・種別・行き先・のりば・運転整理中か）。
    /// まだ出ていない列車は時刻表の時刻から、走っている列車はまだその駅を出ていなければ入れる（通過・打ち切りの指示がある列車は除く）。
    /// 出発順序の指示があれば、その順に並べ替える。
    /// </summary>
    public object PassengerDepartures(string id)
    {
        lock (_lock)
        {
            if (_departuresByStation == null || !ReferenceEquals(_departuresDia, _data.Dia))
            {
                _departuresDia = _data.Dia;
                _departuresByStation = BuildPassengerDepartures();
            }
            var now = NowSec();
            var advisories = _central.PassengerAdvisoryTrains();
            var zone = _data.Line.ZoneOfStation(id);
            var running = _runs.Values.Where(r => r.HasPosition && r.Dia != null).ToLookup(r => r.Dia!.Number);
            var candidates = new List<PassengerDeparture>();
            foreach (var dep in _departuresByStation[id].Where(d => d.EventDia == null || EventStops.Applies(d.EventDia, d.EventIndex)))
            {
                var runs = running[dep.Train];
                if (!runs.Any())
                {
                    // 4時前は、4時過ぎの発車も翌朝のこれからの列車として出す
                    var next = DiaMode && now >= DiaTime.Day ? NearNow(dep.Seconds) : dep.Seconds;
                    if (next >= now) candidates.Add(dep with { Seconds = next });
                    continue;
                }
                foreach (var run in runs)
                {
                    if (run.ActualDep.ContainsKey(id) || (run.Rear - zone) * run.Dir.Step() > 0) continue;
                    var station = run.Stations.FirstOrDefault(s => s.St.Id == id);
                    if (station != null && (station.Done || IsCutOff(run, station))) continue;
                    if (_central.StopOverride(run.Train, id) is "通過" or "打ち切り") continue;
                    var adjusted = _orderPlan?.Times.GetValueOrDefault((run.Train, id))?.Dep ?? NearNow(dep.Seconds);
                    if (!NonPassengerService(run)) // 本線の非営業列車は下で通過駅も含めて扱う
                        candidates.Add(dep with { Train = run.Train, Kind = run.NumberKind, Seconds = adjusted });
                }
            }

            foreach (var run in _runs.Values)
            {
                if (NonPassengerService(run) && VisibleOnPassengerMap(run)
                    && NonPassengerBoardRow(run, id, zone, now) is { } row)
                    candidates.Add(row);
            }

            PassengerDeparture[] Next(Dir dir)
            {
                var rows = candidates.Where(d => d.Direction == dir).OrderBy(d => d.Seconds).ToArray();
                var order = EffectiveOrder(id, dir);
                if (order is { Count: > 0 })
                {
                    // 順序の指示に入っていない列車（まだ走っていないものなど）は、時刻の位置に残す
                    var ranks = order.Select((name, i) => (name, i)).ToLookup(x => x.name, x => x.i);
                    var ordered = new Queue<PassengerDeparture>(rows.Where(d => ranks.Contains(d.Train)).OrderBy(d => ranks[d.Train].First()));
                    for (var i = 0; i < rows.Length; i++)
                        if (ranks.Contains(rows[i].Train)) rows[i] = ordered.Dequeue();
                }
                return rows.Take(4).ToArray();
            }

            return new
            {
                time = DiaTime.Format(now),
                boards = new[] { Dir.Up, Dir.Down }.Select(dir => new
                {
                    direction = dir.Label(),
                    trains = Next(dir).Select(d => new
                    {
                        train = d.Train, kind = d.Kind, dest = d.Dest, time = d.Time, track = d.Track,
                        // その種別がこの駅に普段は止まらない（浜園の特急など）: 臨時停車
                        specialStop = d.EventDia != null || PassengerKindOrder.Contains(d.Kind) && !PassengerKinds()[id].Contains(d.Kind),
                        advisory = advisories.Contains(d.Train)
                    }).ToArray()
                }).ToArray()
            };
        }
    }

    /// <summary>
    /// 列車走行位置（passenger.html）用。駅（信号場を除く。路線の順）と、その駅に止まる種別、在線している列車の位置（ゾーン）・種別・行き先・遅れ。
    /// </summary>
    public object PassengerPositions()
    {
        lock (_lock)
        {
            var line = _data.Line;
            var kinds = PassengerKinds();
            var stations = line.StationIds.Where(id => !line.StationName(id).Contains("信号場"))
                .Select(id => new
                {
                    id, name = line.StationName(id), zone = line.ZoneOfStation(id),
                    kinds = PassengerKindOrder.Where(kind => kinds[id].Contains(kind)).ToArray()
                }).ToArray();
            var advisories = _central.PassengerAdvisoryTrains();
            var trains = _runs.Values.Where(VisibleOnPassengerMap).Select(r => new
            {
                // 種別は今の列番の記号から。時刻表と同じ種別なら時刻表の書き方（通勤特急 など）
                train = r.Train, advisory = advisories.Contains(r.Train), kind = NonPassengerService(r) ? "回送" : r.NumberKind,
                type = PassengerMapLabel(r), direction = r.Dir.Label(), zone = r.Front,
                destination = r.Dia is { } d ? (d.Dest.Length > 0 ? d.Dest : d.Stops.LastOrDefault()?.Name) : null, // 時刻表の行き先
                delay = r.Delay is { } seconds && seconds >= 60 ? (int)(seconds / 60) : 0
            }).ToArray();
            return new { stations, trains, updated = DateTimeOffset.UtcNow, gameTime = _clock.NowText }; // 最終更新はゲームの時刻（時計がなければ updated）
        }
    }

    /// <summary>
    /// 在線位置の画面（tid.html）用。列車が踏んでいる軌道回路と、開通させている進路のうち、まだ使う軌道回路を返す。
    /// </summary>
    public object TidView()
    {
        lock (_lock)
        {
            var runs = _runs.Values.Where(r => r.HasPosition).ToList();
            return new
            {
                trains = runs.Select(r => new
                {
                    train = r.Train,
                    type = r.Type,
                    direction = r.Dir.Label(),
                    ai = r.ConnId.StartsWith(PlayerRegistry.AiPrefix), // にぎやかしの列車（札の右上に * を付ける）
                    circuits = r.Player.TrackCircuits.ToList(),
                    // 少し前（1分以内）に踏んでいた回路。在線をどの枝で塗るかの手がかり（通ってきた側の枝を選ぶ）
                    recent = r.SeenCircuits.Keys.Where(c => !r.Player.TrackCircuits.Contains(c)).ToList(),
                    // 遅れ（分）。1分以上のときだけ
                    delay = r.Delay is { } dl && dl >= 60 ? (int)(dl / 60) : (int?)null
                }).ToList(),
                routes = runs.SelectMany(r => r.Requests
                    .Where(q => !q.Released && q.CancelledUtc == null)
                    .Select(q => new
                    {
                        train = r.Train,
                        station = q.Station.St.Id,
                        route = q.Def.Name,
                        // 開通を確認できたか: ゲームの進路の一覧に出ている（一覧から消えたら解除済みで、ここには出ない）。
                        // ゲームが受け付けた返事（OK・同一進路）だけでは、まだ要求中とする（信号制御盤の白い灯と同じ条件。2026-11-19 ユーザーの決まり）
                        open = q.Seen,
                        reply = r.Results.GetValueOrDefault($"{q.Def.Interlock}/{q.Def.Name}") ?? "",
                        circuits = LiveCircuits(r, q).ToList(),
                        // 進路の回路全部。列車が入って circuits が鎖錠中の回路だけになっても、在線位置の画面が通る側を引けるように
                        all = q.Def.Circuits,
                        // 接近鎖錠の区間（出発なら出る番線の回路）。在線位置の画面が、進路の線をどちらの枝へ引くかの手がかりにする
                        approach = q.Def.Approach,
                        // 行き先の番線の回路（「3番線」へ入る進路なら、その番線の回路）。新野崎の 10LC・10LD のように
                        // 回路の並びが同じで行き先の番線だけ違う進路を、在線位置の画面が正しい枝へ引くための手がかり
                        dest = DestCircuit(q.Def)
                    }))
                    // 手動介入で取った進路（司令員の進路。RouteEngine.Dispatch.cs）も、自動の進路と同じく、要求中は黄色の破線・開通したら緑の線で出す。
                    // 列車の進路ではないので train は空（列番の札とは結びつけない）
                    .Concat(_dispatch.Select(d => new
                    {
                        train = "",
                        station = d.Def.StationId,
                        route = d.Def.Name,
                        open = d.Seen,
                        reply = "",
                        circuits = d.Def.Circuits.ToList(),
                        all = d.Def.Circuits,
                        approach = d.Def.Approach,
                        dest = DestCircuit(d.Def)
                    })).ToList(),
                // 単線区間の方向てこ: direction は "下り" / "上り"（まだ一度も使われていなければ null）。locked は、いま使われているか
                levers = _data.SingleTrackSections.Select(s => new
                {
                    a = s.Item1,
                    b = s.Item2,
                    direction = _levers.TryGetValue(s, out var lv) ? lv.Dir.Label() : null,
                    locked = _levers.TryGetValue(s, out var lk) && lk.Locked
                }).ToList()
            };
        }
    }

    /// <summary>
    /// 連動装置と進路名から、行き先の番線の軌道回路と、進路の始端・終端（信号制御盤で取った進路を、在線位置の画面で正しい枝へ引くため）。
    /// 名前は半角の「ﾛ」もあるので全角にそろえる（前の進路の終端と、続く進路の始端を比べる）
    /// </summary>
    public (string? Dest, string From, string To) PanelRouteInfo(string interlock, string route) =>
        _data.Routes.TryGetValue((interlock, route), out var def)
            ? (DestCircuit(def), def.From.Normalize(System.Text.NormalizationForm.FormKC), def.To.Normalize(System.Text.NormalizationForm.FormKC))
            : (null, "", "");

    /// <summary>進路の行き先が「N番線」なら、その番線の軌道回路（Stations の番線の回路）。それ以外は null。</summary>
    private string? DestCircuit(RouteDef def)
    {
        var m = System.Text.RegularExpressions.Regex.Match(def.To, @"^(\d+)番線$");
        return m.Success && _data.Stations.TryGetValue(def.StationId, out var st)
               && st.TrackCircuit.TryGetValue(int.Parse(m.Groups[1].Value), out var c) ? c : null;
    }

    /// <summary>
    /// 列車の時刻表（在線位置の画面で、列番を押したときに出す）。全駅（進路を扱わない駅も含む）の着・発（通過）時刻。
    /// ダイヤにある列車はダイヤの時刻。ない列車は、ロープレ時刻（なければ今の時刻）に始発駅を発車したとして、標準運転時分で見込む。
    /// </summary>
    /// <summary>行路の項目の、乗る区間とダイヤの時刻（列車の途中から・途中までなら、その駅）。</summary>
    private (string? From, string? Dep, string? To, string? Arr, bool DepIsArr) DutySpan(DutyItem x)
    {
        // 運休の列車は、所定の時刻で出す（行路には「運休」と付ける。DutyView）
        if (x.Kind == "休憩" || (CancelledBase(x.Train) ?? _data.DiaOf(x.Train)) is not { } td) return (x.From, null, x.To, null, false);
        var inLine = td.Stops.Where(s => s.StationId != null && _data.Line.ZoneOfStation(s.StationId) >= 0).ToList();
        if (inLine.Count == 0) inLine = td.Stops;
        var a = x.From != null ? td.Stops.FirstOrDefault(s => s.Name == x.From) ?? inLine[0] : inLine[0];
        var b = x.To != null ? td.Stops.LastOrDefault(s => s.Name == x.To) ?? inLine[^1] : inLine[^1];
        // 列車の途中の駅から乗る（交代）ときは、その駅の着時刻から受け持つ（着いた列車を引き継ぐ）
        var mid = !ReferenceEquals(a, inLine[0]) && a.Arr != null;
        return (a.Name, mid ? a.Arr : a.Dep ?? a.Arr, b.Name, b.Arr ?? b.Dep, mid || a.Dep == null);
    }

    /// <summary>
    /// 行路の表示用データ: 項目（区間・時刻・切れ目の記号）、ハンドルタイム（乗務・入換・便乗と、切れ目が「－」「待」「交」の間の時間の合計。休憩・換・渡・取は入れない）、始まり・終わりの時刻。
    /// current の列車の項目に印を付ける。記号（－・交・渡・取・待・換）は roster（交代の相手を探す行路表）から決める（DutyRoster.MarksOf）。
    /// </summary>
    /// <summary>運休の列車なら、所定の列車（運休の区間も含む時刻表）。運休でなければ null。</summary>
    private DiaTrain? CancelledBase(string train)
    {
        var no = RailData.NormalizeTrain(train);
        return _data.Cancelled.ContainsKey(no) ? _data.BaseDia.GetValueOrDefault(no) : null;
    }

    /// <summary>運休の文（タブレットの行路・スタフに出す）: 「運休」「浜園から先 運休」「浜園まで 運休」に、運行番号でつながって運休になったなら元の列車を添える。</summary>
    private string CancelLabel(CancelInfo c, string? number = null)
    {
        string St() => _data.Line.StationName(c.StationId!);
        if (c.Kind == CancelInfo.Swap)
            return number != null && _data.BaseDia.TryGetValue(number, out var b) && b.Stops.FirstOrDefault(s => s.StationId != null)?.StationId == c.StationId
                ? $"{c.From} の車両で運転（差し替え）"
                : $"{St()}まで 運休・{St()}から {c.From} の車両で運転（差し替え）";
        var head = c.Kind switch
        {
            CancelInfo.After when c.To != null => $"{St()}から先 運休（{c.To} に差し替え）",
            CancelInfo.After => $"{St()}から先 運休",
            CancelInfo.Until => $"{St()}まで 運休",
            _ => "運休"
        };
        if (c.To != null && c.Kind == CancelInfo.All) return $"{head}（{c.By} の車両を {c.To} に回したため）";
        return c.By != null ? $"{head}（{c.By} の運休による）" : head;
    }

    public object DutyView(Duty d, string? current, DutyRoster roster)
    {
        double handle = 0;
        var marks = roster.MarksOf(d);
        string? prevArr = null; // 前の列車の着（－・待・交の間をハンドルに入れる）
        string? first = null, last = null;
        var items = d.Items.Select((x, i) =>
        {
            var sp = DutySpan(x);
            // 入換の行は、その列車が駅に着いた時刻から、すぐあとの行（休憩を挟まない次の列車）がその駅を出る時刻までを受け持つ（入換中もハンドル）。
            // 例: 入換 1182C 大道寺 → 乗務 1283C なら、1182C の大道寺着から 1283C の発車まで。次の行がなければ着いた時刻だけ（0分）
            if (x.Kind == "入換")
            {
                var at = sp.Arr ?? sp.Dep;
                var n = i + 1 < d.Items.Count && d.Items[i + 1].Kind == "休憩" && DutyEdit.GapKindOf(d.Items[i + 1].Note) is DutyEdit.GapKeep or DutyEdit.GapWait or DutyEdit.GapExchange ? i + 2 : i + 1; // 間が－・待・交なら、その次の列車（換・休憩の間は入換に入れない）
                var next = n < d.Items.Count && d.Items[n].Kind != "休憩" ? DutySpan(d.Items[n]).Dep : null;
                sp = (sp.From, at, sp.To, next ?? at, (CancelledBase(x.Train) ?? _data.DiaOf(x.Train))?.Stops.FirstOrDefault(s => s.Name == sp.From)?.Arr != null);
            }
            if (x.Kind != "休憩")
            {
                // 切れ目が－・待・交なら、前の列車の着からこの列車の発（途中から受け継ぐなら着）までもハンドルに入れる。休憩・換・取・渡の間は入れない
                if (marks[i].In is DutyRoster.MarkKeep or DutyRoster.MarkWait or DutyRoster.MarkExchange && DiaTime.DaySec(prevArr) is { } w1 && DiaTime.DaySec(sp.Dep) is { } w2
                    && DiaTime.Wrap(w2 - w1) is > 0 and var wait)
                    handle += wait;
                prevArr = sp.Arr;
                if (DiaTime.DaySec(sp.Dep) is { } t1 && DiaTime.DaySec(sp.Arr) is { } t2 && DiaTime.Wrap(t2 - t1) is > 0 and var span) handle += span; // 0時・4時をまたぐ列車も
                first ??= sp.Dep;
                last = sp.Arr ?? last;
            }
            else if (DutyEdit.GapKindOf(x.Note) == DutyEdit.GapBreak) prevArr = null;

            // 種別と、館浜を通るか（勤怠管理の「行路を組む」でセルの色を分ける。館浜を通らない普通は大道寺から先の普通）
            var dia = x.Kind == "休憩" ? null : CancelledBase(x.Train) ?? _data.DiaOf(x.Train);
            return new
            {
                kind = x.Kind, train = x.Train, from = sp.From, dep = sp.Dep, depIsArr = sp.DepIsArr, to = sp.To, arr = sp.Arr, note = x.Note, current = current != null && x.Train == current,
                mark = marks[i].In, markOut = marks[i].Out, gap = x.Kind == "休憩" ? DutyEdit.GapKindOf(x.Note) : null,
                type = dia?.Type, viaTatehama = dia?.Stops.Any(s => s.Name == UnyoDuties.StartName) ?? false,
                cancel = x.Kind != "休憩" && _data.Cancelled.TryGetValue(RailData.NormalizeTrain(x.Train), out var c) ? CancelLabel(c, RailData.NormalizeTrain(x.Train)) : null
            };
        }).ToList();
        return new { id = d.Id, items, handleMinutes = (int)Math.Round(handle / 60), start = first, end = last };
    }

    /// <summary>
    /// 行路のうち、いま乗る列車: 走っている列車があればそれ。なければロープレ時刻（なければ今）でまだ終わっていない最初の列車。
    /// すべて終わっていれば最後の列車。乗る列車がなければ null。
    /// </summary>
    public string? CurrentTrainOf(IEnumerable<Duty> duties)
    {
        lock (_lock) return CurrentTrainLocked(duties, RunningNumbers());
    }

    /// <summary>
    /// 行路の列車のうち、受け持ちがまだ終わっていないもの（行路の順）。行路の列車を運転していれば、その列車から後ろ。
    /// 運転していなければ、受け持つ区間の終わりの時刻（走っている列車は遅れを足す）を過ぎた列車を除く。
    /// </summary>
    public List<string> RemainingTrainsOf(Duty duty, IReadOnlySet<string> driving)
    {
        lock (_lock)
        {
            var at = duty.Items.FindIndex(x => x.Kind != "休憩" && driving.Contains(RailData.NormalizeTrain(x.Train)));
            var now = NowSec();
            bool Finished(DutyItem x)
            {
                if (DiaTime.DaySec(DutySpan(x).Arr) is not { } arr) return false;
                var end = now >= DiaTime.Day ? NearNow(arr) : arr; // 4時前は、4時過ぎの列車も翌朝のこれからの列車として数える
                return end + Math.Max(0, RunByTrain(RailData.NormalizeTrain(x.Train))?.Delay ?? 0) < now;
            }
            return duty.Items.Skip(Math.Max(0, at)).Where(x => x.Kind != "休憩" && (at >= 0 || !Finished(x))).Select(x => x.Train).ToList();
        }
    }

    /// <summary>行路ごとの、いま乗る列車（行路の一覧用。<see cref="CurrentTrainOf"/> を行路1本ずつ呼ぶのと同じ答えを、1回のロックで出す）。</summary>
    public List<string?> CurrentTrainsOf(IReadOnlyList<Duty> duties)
    {
        lock (_lock)
        {
            var running = RunningNumbers();
            return duties.Select(d => CurrentTrainLocked([d], running)).ToList();
        }
    }

    /// <summary>走っている列車の列番（サーバーの列番と、ゲームの列番）。_lock の中で呼ぶ。</summary>
    private HashSet<string> RunningNumbers()
    {
        var set = new HashSet<string>();
        foreach (var r in _runs.Values)
        {
            if (!r.HasPosition) continue;
            set.Add(r.Train);
            set.Add(RailData.NormalizeTrain(r.GameTrain));
        }
        return set;
    }

    private string? CurrentTrainLocked(IEnumerable<Duty> duties, HashSet<string> runningNumbers)
    {
        var items = duties.SelectMany(d => d.Items).Where(x => x.Kind != "休憩" && _data.DiaOf(x.Train) != null).ToList();
        if (items.Count == 0) return null;
        var running = items.FirstOrDefault(x => runningNumbers.Contains(x.Train));
        if (running != null) return running.Train;
        var now = NowSec();
        // 4時前は、4時過ぎの列車も翌朝のこれからの列車として数える
        double? NextSec(string? text) => DiaTime.DaySec(text) is { } v ? now >= DiaTime.Day ? NearNow(v) : v : null;
        var ordered = items.Select(x => (x, Arr: NextSec(DutySpan(x).Arr), Dep: NextSec(DutySpan(x).Dep))) // NowSec と比べるので 4時前は翌日
            .OrderBy(t => t.Dep ?? double.MaxValue).ToList();
        return (ordered.FirstOrDefault(t => t.Arr is { } a && a >= now).x ?? ordered[^1].x).Train;
    }

    /// <summary>
    /// 走っている列車の、時刻表の列番。同じ列番が2本走ってサーバーでは 1985CX と呼んでいる列車は、時刻表の 1985C を返す。
    /// 走っていない・時刻表にない列車は、受け取った列番のまま。
    /// </summary>
    public string DiaNumberOf(string train)
    {
        var key = RailData.NormalizeTrain(train);
        lock (_lock) return RunByTrain(key)?.Dia?.Number ?? key;
    }

    /// <summary>その列車が今走っているか（勤怠管理の画面用）。</summary>
    public bool IsRunning(string train)
    {
        lock (_lock)
            return _runs.Values.Any(r => r.HasPosition && (r.Train == train || RailData.NormalizeTrain(r.GameTrain) == train));
    }

    /// <summary>
    /// 乗務タブレット用のデータ。スタフと同じ並び（ダイヤの全駅。時刻・番線・記事）に、実際の着発・通過済みか・進路の状態（運転士に見せる3段階）、
    /// 次の駅、遅れ、終点のあと（折返・列番変更）、受け持つ行路（Data/Duties.csv）を付ける。ダイヤにない列車は null。
    /// </summary>
    public object? TabletView(string train, DutyRoster roster, List<Duty>? crewDuties = null, string? crew = null)
    {
        lock (_lock)
        {
            var key = RailData.NormalizeTrain(train);
            var run = _runs.Values.FirstOrDefault(r => r.Train == key) ?? _runs.Values.FirstOrDefault(r => RailData.NormalizeTrain(r.GameTrain) == key);
            // 運休の列車（臨時列車のグループの運休）は、所定の時刻表を出し、運休の区間の駅に印を付ける。後運用は、運休の区間を除いた列車のもの
            var runDia = run?.Dia ?? _data.DiaOf(key);
            var cancelNo = runDia?.Number ?? key;
            var cancel = _data.Cancelled.GetValueOrDefault(cancelNo);
            var dia = cancel != null ? _data.BaseDia.GetValueOrDefault(cancelNo) ?? runDia : runDia;
            if (dia == null) return null;
            var cutAt = cancel?.StationId is { } cs ? dia.Stops.FindIndex(s => s.StationId == cs) : -1;
            bool StopCancelled(int i) => cancel != null && (cancel.Kind == CancelInfo.All || cancel.Kind == CancelInfo.After && cutAt >= 0 && i > cutAt || cancel.Kind is CancelInfo.Until or CancelInfo.Swap && i < cutAt);

            // どこまで通ったか（実際に出た駅、または列車がもう先にいる駅）
            var stepD = run?.Dir.Step() ?? 0;
            var lastPassed = -1;
            if (run is { HasPosition: true })
                for (var i = 0; i < dia.Stops.Count; i++)
                {
                    if (dia.Stops[i].StationId is not { } sid) continue;
                    var z = _data.Line.ZoneOfStation(sid);
                    if (run.ActualDep.ContainsKey(sid) || z >= 0 && (run.Front - z) * stepD > 0 && (run.Rear - z) * stepD > 0) lastPassed = i;
                }

            var nextIndex = -1;
            var row = (DiaStop s, int i) =>
            {
                var control = s.StationId != null && _data.Stations.TryGetValue(s.StationId, out var sd) && sd.RouteControl;
                var st = run != null && s.StationId != null ? run.Stations.FirstOrDefault(x => x.St.Id == s.StationId && !x.Done) : null;
                var passed = i <= lastPassed;
                if (!passed && nextIndex < 0 && run is { HasPosition: true } && s.StationId != null && _data.Line.ZoneOfStation(s.StationId) >= 0) nextIndex = i;
                // 臨時停車（催物用臨停設定・列車別設定）: 時刻表で通過の駅を「臨停」にし、通過時刻を発車時刻として書く（通過時刻がなければ空）
                // 司令員などの指示の臨時停車（通告になるもの）は stopChange に分けて渡し、タブレットが、その運転通告券を受領してからスタフに書く
                var stopOv = s.StationId != null ? _central.StopKind(run?.Train ?? dia.Number, s.StationId) : null;
                var special = s.Stop == "通" && s.StationId != null && stopOv == null && StopChange(run?.Train ?? dia.Number, dia, s.StationId) == "停車";
                return new
                {
                    name = s.Name,
                    id = s.StationId,
                    control,
                    stop = special ? "臨停" : s.Stop,
                    arr = s.Arr, // 臨時停車用に時刻を変えた列車は、臨時停車の駅にも着が書いてある
                    dep = special ? s.Dep ?? s.Arr : s.Dep,
                    track = s.Track ?? (s.StationId != null && dia.Stations.TryGetValue(s.StationId, out var ds) ? ds.Track : null),
                    // 番線の指示（司令員の番線変更など）で所定と違う番線。タブレットは、この変更の運転通告券を受領したら、スタフの所定を二重線で消してこの番線を書く
                    // 指示の臨時停車（「停車」＝乗降扱い・「運転停車」。通過の駅だけ）・臨時通過（「通過」。止まる駅だけ）・「打ち切り」
                    stopChange = stopOv switch { "停車" or "運転停車" when s.Stop == "通" => stopOv, "通過" when s.Stop != "通" => stopOv, "打ち切り" => stopOv, _ => null },
                    newTrack = s.StationId != null && _central.TrackOverride(run?.Train ?? dia.Number, s.StationId) is { } nt
                        && nt != (s.Track ?? (dia.Stations.TryGetValue(s.StationId, out var ds0) ? ds0.Track : null)) ? nt : (int?)null,
                    note = s.Note ?? "",
                    actArr = s.StationId != null && run != null && run.ActualArr.TryGetValue(s.StationId, out var aa) ? DiaTime.Format(aa) : null,
                    actDep = s.StationId != null && run != null && run.ActualDep.TryGetValue(s.StationId, out var ad) ? DiaTime.Format(ad) : null,
                    passed,
                    route = st != null && control ? ClientStatus(run!, st) : null,
                    cancelled = StopCancelled(i)
                };
            };
            var stops = dia.Stops.Select(row).ToList();
            // 指示の臨時停車で、ダイヤの駅の並びにない駅（信号を扱わない駅を通過する列車）: 走る区間の駅の順に、通過の行として差し込む
            // （タブレットが、その運転通告券を受領してから「臨時停車」として出す）
            var chain = _data.Line.StationIds;
            int Ci(string? id)
            {
                if (id != null) for (var k = 0; k < chain.Count; k++) if (chain[k] == id) return k;
                return -1;
            }
            var known = dia.Stops.Where(x => x.StationId != null).Select(x => x.StationId!).ToHashSet();
            var ends = dia.Stops.Select(x => Ci(x.StationId)).Where(x => x >= 0).ToList();
            if (ends.Count >= 2)
            {
                var step = ends[^1] > ends[0] ? 1 : -1;
                for (var c = ends[0] + step; c != ends[^1]; c += step)
                {
                    var sid = chain[c];
                    if (known.Contains(sid) || _central.StopKind(run?.Train ?? dia.Number, sid) is not ("停車" or "運転停車")) continue;
                    // 前の駅（走る向きでこの駅より手前の、いちばん後ろのダイヤの駅）の次に入れる
                    var prev = -1;
                    for (var k = 0; k < dia.Stops.Count; k++)
                        if (Ci(dia.Stops[k].StationId) is var ck && ck >= 0 && (c - ck) * step > 0) prev = k;
                    if (prev < 0) continue;
                    var at = stops.FindIndex(x => x.id == dia.Stops[prev].StationId) + 1;
                    while (at < stops.Count && Ci(stops[at].id) is var ca && ca >= 0 && (c - ca) * step > 0) at++;
                    var keepNext = nextIndex;
                    stops.Insert(at, row(new DiaStop(_data.Line.StationName(sid), sid, "通", null, null), prev));
                    nextIndex = keepNext >= at ? keepNext + 1 : keepNext;
                }
            }

            // 行路: ログインした乗務員の行路（その列車を含むもの）、なければその列車を受け持つ行路（自分の行路にない列車のスタフは「見るだけ」）。
            // どちらもなければ乗務員の最初の行路。項目をダイヤの時刻つきで並べる
            var d = (crewDuties ?? new List<Duty>()).FirstOrDefault(x => x.Items.Any(i => i.Train == dia.Number))
                    ?? roster.DutyOfTrain(dia.Number) ?? crewDuties?.FirstOrDefault();
            var viewOnly = crewDuties is { Count: > 0 } && !crewDuties.Any(x => x.Items.Any(i => i.Train == dia.Number));
            object? duty = d == null ? null : DutyView(d, dia.Number, roster);

            return new
            {
                train = dia.Number,
                type = dia.Type,
                label = dia.TypeLabel,
                dest = (runDia ?? dia).Stops is { Count: > 0 } ds2 ? ds2[^1].Name : "", // 打ち切りの運休なら、打ち切りの駅
                unyo = _data.Turns.UnyoOf(dia),
                running = run is { HasPosition: true },
                delay = run?.Delay is { } dl && dl >= 60 ? (int)(dl / 60) : (int?)null,
                gameTime = DiaTime.Format(NowSec()),
                next = nextIndex,
                renumber = runDia?.Next is { } nx ? new { number = nx.Number, station = _data.Line.StationName(nx.StationId) } : null,
                // 後運用（差し替えていれば changed、時刻表の後運用が original）
                turn = runDia != null && _data.Turns.TurnOf(runDia) is { } tn
                    ? new { kind = tn.Kind, number = tn.Number, time = tn.Time, how = tn.How, via = tn.Via, inPlace = TurnsInPlace(runDia) || _data.StaysOnTrack(runDia) ? runDia.Stops[^1].Track : null, changed = _data.Turns.IsChanged(runDia.Number), original = dia.Turn?.Number }
                    : null,
                // 前の列車（折り返し前の列車など）の着時刻・着番線。スタフの始発駅の「着」の行に出す
                prev = PreviousTrainView(runDia ?? dia),
                // 運休（臨時列車のグループの運休）: 文（「運休」「浜園から先 運休」など）と中身
                cancel = cancel == null ? null : new { text = CancelLabel(cancel, cancelNo), kind = cancel.Kind, station = cancel.StationId is { } cst ? _data.Line.StationName(cst) : null, by = cancel.By },
                stops,
                duty,
                crew,
                viewOnly
            };
        }
    }

    /// <summary>
    /// 駅の接近案内（乗務タブレットの tablet-arrivals.html）。上り・下りごとに、駅にいる列車と駅へ向かってくる列車を、駅に来る順に 1 列車 1 行で、直近 maxTrains 列車まで並べる。
    /// 行は「着」と「発」の 2 段の時刻を持つ。待避などで、あとから来る列車を先に出す列車も 1 行にまとめ、先に出す列車の列番を Wait に入れる
    /// （行の並びは駅に来る順なので、「1561 着 → 1407A 通過 → 1561 発」は、1561 の行（着・発、1407A 待ち）、1407A の行の順になる）。
    /// 時刻はダイヤの時刻。arr・dep は "HH:mm:ss" か "none"（時刻がない。通過の着・始発の着・終着の発・ダイヤにない列車）。
    /// 順: 在線位置の画面（TID）の到着・出発の表と同じ ForecastRanks の順位（司令員が決めた出発順序を含む）。駅にいる列車（出発の順）が先で、
    /// あとは到着の順。まだ走っていない列車も予告に入れて同じ順位で並べる（この駅で始まる列車だけは、ダイヤの発車時刻で差し込む）。
    /// ダイヤ運転中は、まだ走っていない（現れていない）列車も、ダイヤの計画どおり「予定」（後運用で折り返してくる列車は「折返」）として出す。
    /// 出さないのは、運休（全区間の運休・この駅より手前の打ち切り・列車別設定の打ち切り）でこの駅に来なくなった列車、もう走った列車、
    /// この駅の時刻を EdgeLateSeconds 過ぎても現れない列車（起動し直したあとに、前に走った列車を出さないため）だけ。
    /// </summary>
    public object ArrivalBoard(ArrivalBoards.StationWatch watch, int maxTrains)
    {
        lock (_lock)
        {
            var zone = _data.Line.ZoneOfStation(watch.Id);
            var planned = PlannedTrains();
            var now = NowSec();

            // 駅からの近さ（駅にいれば 0）。この駅へ向かっていない・範囲にいなければ null
            (StationRun St, int Dist, bool Here)? Near(TrainRun r)
            {
                var st = r.Stations.FirstOrDefault(s => s.St.Id == watch.Id && !s.Done);
                if (!r.HasPosition || st == null || r.ActualDep.ContainsKey(watch.Id) || IsCutOff(r, st)) return null;
                if (InSiding(r, st, zone)) return null; // 留置線・引上線にいる列車（お客様には出さない）
                var here = r.Player.Zones.Contains(zone) || (zone - r.Front) * r.Dir.Step() <= 0;
                // 駅に近づく前の列車も、在線の位置から数える（駅までのゾーンの数 × 1000 ＋ 監視の範囲にいれば回路の近さ・いなければ 500）。
                // 予告の到着の順に入っていない列車（ダイヤ運転でないときなど）の並びに使う
                var dist = 0;
                if (!here)
                {
                    var inRange = r.Player.TrackCircuits.Where(watch.Range.Contains).Select(c => watch.Distance.TryGetValue(c, out var d) ? d : 499).DefaultIfEmpty(-1).Min();
                    dist = Math.Max(1, (zone - r.Front) * r.Dir.Step()) * 1000 + (inRange >= 0 ? Math.Min(inRange, 499) : 500);
                }

                return (st, dist, here);
            }

            // 走っている（現れた）列車。ダイヤから「予定」として出すのは、これ以外の列車。
            // ただし、この駅で始まる列車が留置線・引上線で入換を待っている間（Near が出さない）は、予定のまま出す（現れてからホームに入るまで行が消えないように）
            bool WaitingInSiding(TrainRun r) => r.HasPosition && !r.ActualDep.ContainsKey(watch.Id)
                && r.Stations.FirstOrDefault(s => s.St.Id == watch.Id && !s.Done) is { IsStart: true } s0 && InSiding(r, s0, zone);
            var running = _runs.Values.Where(r => !WaitingInSiding(r)).SelectMany(r => new[] { r.Train, r.GameTrain, r.Dia?.Number }).OfType<string>().ToHashSet();

            // まだ走っていない列車（ダイヤ運転中）。並びは在線位置の画面（TID）の到着・出発の表と同じ予告の順位（ForecastRanks）で付けるので、
            // 直近の数本を後運用の列車と同じ「まだ走っていない列車」として予告に入れる（この表を作るときだけ。在線位置の画面の表は変えない）
            var scheduled = new[] { Dir.Down, Dir.Up }.ToDictionary(d => d, d => DiaMode ? ScheduledArrivals(watch.Id, d, running, planned, now) : new());
            var extra = new List<PlannedTrain>();
            foreach (var x in scheduled.Values.SelectMany(l => l.Where(x => x.Row.Status == "予定").OrderBy(x => x.T).Take(maxTrains * 2)))
                if (_data.DiaOf(x.Row.Run) is { } xd && TrainInfo(x.Row.Run) is { } xi)
                    extra.Add(new PlannedTrain(x.Row.Run, xd, xi.Dir, null, xd.Stops.FirstOrDefault(s => s.StationId != null)?.StationId ?? ""));
            var extraNames = extra.Select(p => p.Train).ToHashSet();
            var ranks = ForecastRanks(planned.Where(p => p.From != null || !extraNames.Contains(p.Train)).Concat(extra).ToList());

            var boards = new List<object>();
            foreach (var dir in new[] { Dir.Down, Dir.Up })
            {
                var rank = ranks.GetValueOrDefault((watch.Id, dir));
                // 先に出す順（手で決めた順・ダイヤ運転中だけ。ダイヤ運転でなく手で決めていなければ、待たない）
                var order = EffectiveOrder(watch.Id, dir) == null && !DiaMode ? null
                    : rank?.Depart.OrderBy(x => x.Value).Select(x => x.Key).ToList();

                var near = new List<(TrainRun Run, StationRun St, int Dist, bool Here)>();
                foreach (var r in _runs.Values.Where(r => r.HasPosition && r.Dir == dir))
                    if (Near(r) is { } n) near.Add((r, n.St, n.Dist, n.Here));
                var sched = scheduled[dir];
                var nearTrains = near.Select(x => x.Run.Train).ToHashSet();
                var scheduledTrains = sched.Select(x => x.Row.Run).ToHashSet();

                var here = new List<(ArrivalStage Row, int Rank, double T)>();
                var coming = new List<(ArrivalStage Row, int Rank, int Dist, double T)>();
                foreach (var (r, st, dist, isHere) in near)
                {
                    var stop = r.Dia?.Stops.FirstOrDefault(x => x.StationId == watch.Id);
                    var arrT = stop?.Arr ?? (st.StopType != "通過" ? stop?.Dep : null);
                    var depT = stop?.Dep ?? stop?.Arr;
                    var wait = new List<string>();
                    string? arr, dep, kind;
                    if (st.Terminal) (arr, dep, kind) = (arrT ?? depT, null, "終着");
                    else if (st.StopType == "通過" && !st.DepartStop) (arr, dep, kind) = (null, depT, "通過");
                    else
                    {
                        // この列車より先に出す列車（待避の相手・発車順で前の列車）で、まだこの駅を出ていないもの。
                        // まだ現れていない待避の相手も、ダイヤの予定に出していれば待つ
                        wait.AddRange(st.Partners.Select(p => p.Train)
                            .Where(t => t != r.Train && (nearTrains.Contains(t) || scheduledTrains.Contains(t) || !PassedStation(t, watch.Id)))
                            .Distinct());
                        if (order != null)
                            foreach (var t in order.TakeWhile(t => t != r.Train))
                                if (!wait.Contains(t) && near.Any(o => o.Run.Train == t && (o.Dist > dist || o.Dist == 0 && dist == 0))) wait.Add(t);
                        (arr, dep, kind) = (st.IsStart ? null : arrT, depT, st.IsStart ? "発" : "着発");
                    }

                    var row = new ArrivalStage(
                        r.Train,
                        r.Dia?.Number ?? r.Train,
                        r.Type,
                        r.Dia?.TypeLabel ?? r.Type,
                        r.Dia is { Stops.Count: > 0 } d ? d.Stops[^1].Name : "",
                        st.Track ?? (r.Dia != null && r.Dia.Stations.TryGetValue(watch.Id, out var ds) ? ds.Track : null),
                        arr ?? "none",
                        dep ?? "none",
                        kind,
                        st.IsStart ? "始発" : r.ActualArr.ContainsKey(watch.Id) ? (st.StopType == "通過" && !st.DepartStop ? "通過中" : "到着") : "接近",
                        r.Delay is { } dl && dl >= 60 ? (int)(dl / 60) : null,
                        wait);
                    if (isHere) here.Add((row, rank?.Depart.GetValueOrDefault(r.Train, int.MaxValue) ?? int.MaxValue, DiaSec(r, watch.Id, depart: true) ?? double.MaxValue));
                    else coming.Add((row, rank?.Arrive.GetValueOrDefault(r.Train, int.MaxValue) ?? int.MaxValue, dist,
                        DiaSec(r, watch.Id, depart: false) ?? DiaSec(r, watch.Id, depart: true) ?? now));
                }

                // まだ走っていない列車: この駅に着く（通る）列車は、走っている列車と同じく予告の到着の順。
                // この駅で始まる列車（到着の順がない）は、ダイヤの発車時刻で差し込む
                var starts = new List<(ArrivalStage Row, double T)>();
                foreach (var x in sched)
                    if (x.Row.Stage == "発") starts.Add(x);
                    else coming.Add((x.Row, rank?.Arrive.GetValueOrDefault(x.Row.Run, int.MaxValue) ?? int.MaxValue, int.MaxValue, x.T));

                // 並びは在線位置の画面（TID）の到着・出発の表と同じ: 駅にいる列車は出発の表の順（departRank）、
                // 向かってくる列車は到着の表の順（arriveRank）。どちらも ForecastRanks の順位。駅にいる列車を先に出す
                var rows = here.OrderBy(x => x.Rank).ThenBy(x => x.T).Select(x => x.Row).ToList();
                var queue = new Queue<(ArrivalStage Row, double T)>();
                var last = double.MinValue;
                foreach (var x in coming.OrderBy(x => x.Rank).ThenBy(x => x.Dist).ThenBy(x => x.T)) queue.Enqueue((x.Row, last = Math.Max(last, x.T)));
                var plan = new Queue<(ArrivalStage Row, double T)>(starts.OrderBy(x => x.T));
                while (queue.Count > 0 || plan.Count > 0)
                    rows.Add(plan.Count == 0 || queue.Count > 0 && queue.Peek().T <= plan.Peek().T ? queue.Dequeue().Row : plan.Dequeue().Row);

                // まだ走っていない列車の待避の相手: 予告で、この列車よりあとに着いて先に出る列車（TID の到着・出発の表の順で入れ違う列車）。
                // 予告の順位がなければダイヤの時刻から。出す行だけ求める
                List<string> PlanWaits(string train)
                {
                    if (rank == null || !rank.Arrive.TryGetValue(train, out var ma) || !rank.Depart.TryGetValue(train, out var md)) return DiaWaits(train, watch.Id, dir);
                    return rank.Depart.Where(o => o.Key != train && o.Value < md && rank.Arrive.TryGetValue(o.Key, out var oa) && oa > ma)
                        .OrderBy(o => o.Value).Select(o => o.Key).ToList();
                }

                // 直近 maxTrains 列車まで（第三接近まで）
                var shown = rows.Take(maxTrains)
                    .Select(x => x.Status is "予定" or "折返" && x.Stage == "着発" ? x with { Wait = PlanWaits(x.Run) } : x)
                    .ToList();
                boards.Add(new { direction = dir.Label(), stages = shown });
            }

            return new { station = watch.Id, name = watch.Name, gameTime = DiaTime.Format(now), boards };
        }
    }

    /// <summary>
    /// 接近案内に出す、まだ走っていない（現れていない）列車（ダイヤ運転中）。その駅を通るその向きのダイヤの列車で、running にないもの。
    /// T は、その駅の着時刻（始発・通過なら発時刻）。運休（ダイヤから外した区間）・手前の駅の打ち切り（列車別設定）の列車、もう走った列車、
    /// T を EdgeLateSeconds 過ぎた列車（この駅で折り返して次になる後運用の列車は除く）は出さない。
    /// </summary>
    private List<(ArrivalStage Row, double T)> ScheduledArrivals(string stationId, Dir dir, HashSet<string> running, List<PlannedTrain> planned, double now)
    {
        var list = new List<(ArrivalStage Row, double T)>();
        foreach (var (dia, idx, info) in DiaAtStation(stationId, dir))
        {
            if (running.Contains(dia.Number)) continue;
            if (_data.IsCancelledAt(dia.Number, stationId, departure: false) && _data.IsCancelledAt(dia.Number, stationId, departure: true)) continue;
            // 手前の駅で打ち切る列車（列車別設定）は、この駅に来ない
            if (dia.Stops.Take(idx).Any(s => s.StationId is { } sid && StopChange(dia.Number, dia, sid) == "打ち切り")) continue;
            // 後運用で、この駅で折り返して次になる列車（折り返す前の列車が走っている）
            var turn = planned.FirstOrDefault(p => p.Train == dia.Number && p.From != null && p.StartId == stationId);
            if (turn == null && _seenAt.TryGetValue(dia.Number, out var seenAt) && NearNow(seenAt) is var seen && seen <= now + 1 && now - seen < 6 * 3600) continue;

            var stop = dia.Stops[idx];
            var change = StopChange(dia.Number, dia, stationId);
            var start = dia.Stops.Take(idx).All(s => s.StationId == null);
            var end = change == "打ち切り" || dia.TerminalId == stationId || idx == dia.Stops.Count - 1;
            var pass = !start && !end && (change == "通過" || stop.Stop == "通" && change != "停車");
            var arrT = StopArr(dia, stop) ?? (pass ? null : stop.Dep);
            var depT = stop.Dep ?? stop.Arr;
            string? arr, dep, kind;
            if (end) (arr, dep, kind) = (arrT ?? depT, null, "終着");
            else if (start) (arr, dep, kind) = (null, depT, "発");
            else if (pass) (arr, dep, kind) = (null, depT, "通過");
            else (arr, dep, kind) = (arrT, depT, "着発");
            if (NearSec(arr ?? dep) is not { } t) continue;
            if (turn == null && t < now - EdgeLateSeconds) continue;

            list.Add((new ArrivalStage(
                dia.Number,
                dia.Number,
                info.Type,
                dia.TypeLabel,
                dia.Stops.Count > 0 ? dia.Stops[^1].Name : "",
                _central.TrackOverride(dia.Number, stationId) ?? stop.Track ?? (dia.Stations.TryGetValue(stationId, out var ds) ? ds.Track : null),
                arr ?? "none",
                dep ?? "none",
                kind,
                turn != null ? "折返" : "予定",
                null,
                []), t));
        }

        return list;
    }

    /// <summary>
    /// ダイヤで、その列車がその駅に止まっている間に先に出る（通る）同じ向きの列車（待避の相手）。着いてから出るまでの間に、その駅を出る・通る列車。
    /// まだ走っていない列車の行の「待ち」に使う。
    /// </summary>
    private List<string> DiaWaits(string train, string stationId, Dir dir)
    {
        if (_data.DiaOf(train) is not { } dia || dia.Stops.FirstOrDefault(s => s.StationId == stationId) is not { } stop) return [];
        if (NearSec(StopArr(dia, stop)) is not { } a || NearSec(stop.Dep) is not { } d || d <= a) return [];
        return DiaAtStation(stationId, dir)
            .Where(o => o.Dia.Number != dia.Number)
            .Select(o => (o.Dia.Number, T: NearSec(o.Dia.Stops[o.Index].Dep ?? o.Dia.Stops[o.Index].Arr)))
            .Where(x => x.T is { } t && t > a && t < d)
            .OrderBy(x => x.T)
            .Select(x => x.Number)
            .ToList();
    }

    // 駅・向きごとの、その駅を通るダイヤの列車（列車・その駅の行の位置・列番の種類）。ダイヤ（臨時列車の足し外し・運休）が変わったときだけ作り直す。
    // 接近案内は 2 秒ごと・端末ごとに読まれるので、毎回すべてのダイヤの列番を読み直さない
    private (Dictionary<string, DiaTrain>? Dia, Dictionary<(string, Dir), List<(DiaTrain Dia, int Index, (string Type, Dir Dir) Info)>> Map) _diaAtStation = (null, new());

    private List<(DiaTrain Dia, int Index, (string Type, Dir Dir) Info)> DiaAtStation(string stationId, Dir dir)
    {
        var all = _data.Dia;
        if (!ReferenceEquals(_diaAtStation.Dia, all))
        {
            var map = new Dictionary<(string, Dir), List<(DiaTrain, int, (string, Dir))>>();
            foreach (var dia in all.Values)
            {
                if (TrainInfo(dia.Number) is not { } info) continue;
                for (var i = 0; i < dia.Stops.Count; i++)
                    if (dia.Stops[i].StationId is { } sid && dia.Stops.FindIndex(s => s.StationId == sid) == i)
                        (map.TryGetValue((sid, info.Dir), out var l) ? l : map[(sid, info.Dir)] = new()).Add((dia, i, info));
            }
            _diaAtStation = (all, map);
        }
        return _diaAtStation.Map.GetValueOrDefault((stationId, dir)) ?? [];
    }

    /// <summary>
    /// その駅で始まる・終わる列車が、留置線・引上線（新野崎5番線、大道寺5番線・X線など。着発の番線でない所）にいるか。
    /// 着発の番線（ホーム）や場内の進路の回路にいれば、いない。始発の入換を待っている・終着の引上げでホームを出た列車は、駅の外の回路（X線）にいても、いる。
    /// </summary>
    private static bool InSiding(TrainRun run, StationRun st, int zone)
    {
        if (!st.Terminal && !st.IsStart && !IsTurnbackTrack(run, st)) return false;
        var mine = run.Player.TrackCircuits;
        if (mine.Count == 0) return false;
        var platforms = new[] { Dir.Down, Dir.Up }.SelectMany(d => st.St.Routes[d].Arrive.Keys.Concat(st.St.Routes[d].Depart.Keys))
            .Select(k => st.St.TrackCircuit.GetValueOrDefault(k)).OfType<string>();
        if (platforms.Any(mine.Contains) || st.ArrivePath.SelectMany(r => r.Circuits).Any(mine.Contains)) return false;
        return st.ShuntOut == GroupState.Requested || st.IsStart && st.ShuntFrom != null || run.Player.Zones.Contains(zone);
    }

    /// <summary>その列車が、もうその駅を出た（通った）か。走っていない列車も出たとみなす。</summary>
    private bool PassedStation(string train, string stationId) =>
        _runs.Values.FirstOrDefault(r => r.Train == train) is not { } r || r.ActualDep.ContainsKey(stationId) || r.Stations.All(s => s.St.Id != stationId || s.Done);

    /// <summary>
    /// 接近案内の 1 行（1 列車）。arr・dep は "HH:mm:ss"・"none"。stage は "着発"・"発"（始発）・"通過"・"終着"。
    /// status は "接近"・"到着"・"通過中"・"始発"・"予定"（ダイヤの計画で、まだ現れていない列車）・"折返"（折り返して次になる、まだ走っていない列車）。
    /// wait は、この列車が止まっている間に先に出す列車（待避の相手・発車順で前の列車）の列番。
    /// </summary>
    public sealed record ArrivalStage(
        [property: System.Text.Json.Serialization.JsonIgnore] string Run,
        string Train, string Kind, string Type, string Dest, int? Track, string Arr, string Dep, string Stage, string Status, int? Delay, IReadOnlyList<string> Wait);

    public object? Timetable(string train, TimeSpan? clock)
    {
        lock (_lock)
        {
            var key = RailData.NormalizeTrain(train);
            var run = _runs.Values.FirstOrDefault(r => r.Train == key);
            var dia = run?.Dia ?? _data.DiaOf(key);
            bool Control(string? id) => id != null && _data.Stations.TryGetValue(id, out var s) && s.RouteControl;

            // 列車別設定の臨時停車・臨時通過・打ち切りと、催物用臨停設定の臨時停車。stop は「臨停」「臨通」「打切」になる
            string? Override(string? id) => id != null ? StopChange(key, dia, id) : null;

            if (dia != null && dia.Stops.Count > 0)
            {
                var rows = new List<(string Name, string? Sid, string Stop, string? Arr, string? Dep)>();
                foreach (var s in dia.Stops)
                {
                    rows.Add(Override(s.StationId) switch
                    {
                        "停車" when s.Stop == "通" => (s.Name, s.StationId, "臨停", s.Arr ?? s.Dep, s.Dep ?? s.Arr),
                        "通過" when s.Stop != "通" => (s.Name, s.StationId, "臨通", null, s.Dep ?? s.Arr),
                        "打ち切り" => (s.Name, s.StationId, "打切", s.Arr ?? s.Dep, null),
                        _ => (s.Name, s.StationId, s.Stop, s.Arr, s.Dep)
                    });
                    if (Override(s.StationId) == "打ち切り") break; // 打ち切った先の駅は出さない
                }

                // 計画（ダイヤの時刻）と実（着いた・出た駅は実際の時刻、これからの駅は計画に今の遅れを足した見込み）。
                // 着いた・出た駅は、計画の欄を「-」にする
                var stepD = run?.Dir.Step() ?? 0;
                var lastPassed = -1; // ここまでの駅はもう出た（通過した）
                if (run is { HasPosition: true })
                    for (var i = 0; i < rows.Count; i++)
                    {
                        if (rows[i].Sid is not { } sid) continue;
                        var z = _data.Line.ZoneOfStation(sid);
                        if (run.ActualDep.ContainsKey(sid) || z >= 0 && (run.Front - z) * stepD > 0 && (run.Rear - z) * stepD > 0) lastPassed = i;
                    }

                var delay = Math.Max(0, run?.Delay ?? 0);
                string? Shift(string? t, string? sid) => run != null && DiaTime.Sec(t) is { } v
                    ? DiaTime.Format(v + delay + (sid != null ? RestrictionExtra(run, sid) : 0)) : null;
                // 番線: 所定（ダイヤ）と、今決まっている番線（走っている列車はその駅で決めた番線、なければ集中扱いの番線変更）
                int? PlanTrack(int i) => dia.Stops[i].Track ?? (dia.Stops[i].StationId is { } psid && dia.Stations.TryGetValue(psid, out var pds) ? pds.Track : null);
                int? NowTrack(string? sid)
                {
                    if (sid == null) return null;
                    if (run?.Stations.LastOrDefault(x => x.St.Id == sid) is { Track: { } rt }) return rt;
                    return _central.TrackOverride(key, sid);
                }
                var stops = rows.Select((r, i) =>
                {
                    var planTrack = PlanTrack(i);
                    var nowTrack = NowTrack(r.Sid);
                    var arrDone = i <= lastPassed || r.Sid != null && run != null && run.ActualArr.ContainsKey(r.Sid);
                    var depDone = i <= lastPassed || r.Sid != null && run != null && run.ActualDep.ContainsKey(r.Sid);
                    var actArr = r.Sid != null && run != null && run.ActualArr.TryGetValue(r.Sid, out var aa) ? DiaTime.Format(aa) : Shift(r.Arr, r.Sid);
                    var actDep = r.Sid != null && run != null && run.ActualDep.TryGetValue(r.Sid, out var ad) ? DiaTime.Format(ad) : Shift(r.Dep, r.Sid);
                    return (object)new
                    {
                        name = r.Name, control = Control(r.Sid), stop = r.Stop,
                        planArr = r.Arr == null ? null : arrDone ? "-" : r.Arr,
                        actArr = r.Arr == null ? null : actArr,
                        planDep = r.Dep == null ? null : depDone ? "-" : r.Dep,
                        actDep = r.Dep == null ? null : actDep,
                        planTrack,
                        // 所定と違う番線になったときだけ入れる（所定がなければ、決まった番線をそのまま）
                        track = nowTrack is { } nt && nt != planTrack ? nt : (int?)null
                    };
                }).ToList();

                return new { train = key, label = dia.TypeLabel, source = "ダイヤ", delay = run?.Delay is { } dl && dl >= 60 ? (int)(dl / 60) : (int?)null, stops };
            }

            if (run == null || !run.HasPosition) return null;

            // ダイヤにない列車: 始発駅（ゲームの停車駅の最初、なければ今いる所）から、終着（ゲームの停車駅の最後、なければ路線の端）まで
            var type = RunType(run);
            var step = run.Dir.Step();
            var ids = _data.Line.StationIds;
            int ZoneOfName(string name) => _data.Line.StationIdByName(name) is { } id ? _data.Line.ZoneOfStation(id) : -1;
            var stopZones = run.Player.Stops.Select(s => (Zone: ZoneOfName(s.Name), s.StopType)).Where(x => x.Zone >= 0).ToList();
            var startZone = stopZones.Count > 0 ? stopZones[0].Zone : run.Front;
            var endZone = run.Dia?.TerminalId is { } tid ? _data.Line.ZoneOfStation(tid)
                : stopZones.Count > 0 ? stopZones[^1].Zone
                : step > 0 ? ids.Max(_data.Line.ZoneOfStation) : ids.Min(_data.Line.ZoneOfStation);
            // 打ち切りの駅があれば、そこを終着にする
            foreach (var id in ids.OrderBy(i => _data.Line.ZoneOfStation(i) * step))
            {
                var z0 = _data.Line.ZoneOfStation(id);
                if ((z0 - startZone) * step <= 0 || (z0 - endZone) * step > 0) continue;
                if (Override(id) == "打ち切り") { endZone = z0; break; }
            }

            var start = clock ?? TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Japan).TimeOfDay;
            string Fmt(double sec) => TimeSpan.FromTicks((start + TimeSpan.FromSeconds(sec)).Ticks % TimeSpan.TicksPerDay).ToString(@"hh\:mm\:ss");

            var list = new List<object>();
            foreach (var id in ids.OrderBy(i => _data.Line.ZoneOfStation(i) * step))
            {
                var z = _data.Line.ZoneOfStation(id);
                if ((z - startZone) * step < 0 || (z - endZone) * step > 0) continue;
                var stopInfo = stopZones.FirstOrDefault(x => x.Zone == z);
                var stops = stopInfo.StopType is "StopForPassenger" or "StopForOperation" || z == startZone || z == endZone;
                var mark = stopInfo.StopType == "StopForOperation" ? "運停" : stops ? "停" : "通";
                switch (Override(id))
                {
                    case "停車" when !stops: (stops, mark) = (true, "臨停"); break;
                    case "通過" when stops && z != startZone && z != endZone: (stops, mark) = (false, "臨通"); break;
                    case "打ち切り": mark = "打切"; break;
                }
                if (z == startZone)
                {
                    list.Add(new { name = _data.Line.StationName(id), control = Control(id), stop = mark, planArr = (string?)null, actArr = (string?)null, planDep = (string?)Fmt(0), actDep = (string?)null });
                    continue;
                }

                var sec = _model.SecondsTo(type, run.Dir, startZone, 0, id);
                if (sec == null) continue;
                var dwell = stops && z != endZone ? Math.Max(_model.DwellAt(type, run.Dir, id), _data.DefaultDwellSeconds) : 0;
                list.Add(new
                {
                    name = _data.Line.StationName(id), control = Control(id), stop = mark,
                    planArr = stops ? Fmt(sec.Value) : null,
                    actArr = (string?)null,
                    planDep = z == endZone ? null : Fmt(sec.Value + dwell),
                    actDep = (string?)null
                });
            }

            return new { train = key, label = run.Type, source = clock != null ? "標準運転時分（ロープレ時刻から）" : "標準運転時分（今の時刻から）", stops = list };
        }
    }

    /// <summary>
    /// 要求のあとで、ゲームがその進路を受け付けた返事をしたか（OK・同一進路への進入）。表示のためだけに使う。
    /// ゲームの進路の一覧に出るまでのつなぎなので、要求から StuckDelay を過ぎても一覧に出なければ、開通とはしない
    /// （OK と返しても、ゲームに残った競合する進路で開通しないことがある。そのまま開通と出すと、サーバーでは開通、ゲームでは停止に見える）。
    /// </summary>
    private static bool Acknowledged(TrainRun run, RouteReq q)
    {
        var key = $"{q.Def.Interlock}/{q.Def.Name}";
        return DateTime.UtcNow - q.RequestedUtc <= StuckDelay
               && run.ResultAt.TryGetValue(key, out var at) && at >= q.RequestedUtc
               && run.Results.TryGetValue(key, out var reply) && (reply == "OK" || reply.Contains("同一進路"));
    }

    /// <summary>
    /// 列車別設定に出す、進路を扱わない駅（羽衣橋など）。臨時停車・臨時通過を選ぶだけの行（番線・抑止・駅扱いはない）。
    /// これから通る、進路を扱う駅どうしの間にある駅を、通る順に返す。afterStation は、その手前の進路を扱う駅（もう通った駅のこともある）。
    /// 時刻表に載っていない駅も出す（司令の臨時停車で止まる）。
    /// </summary>
    private IEnumerable<object> StopOnlyStations(TrainRun r)
    {
        var chain = _data.Line.StationIds;
        int Ci(string id) { for (var k = 0; k < chain.Count; k++) if (chain[k] == id) return k; return -1; }
        for (var i = 1; i < r.Stations.Count; i++)
        {
            if (r.Stations[i].Done) continue;
            var (a, b) = (Ci(r.Stations[i - 1].St.Id), Ci(r.Stations[i].St.Id));
            if (a < 0 || b < 0 || Math.Abs(a - b) < 2) continue;
            var step = b > a ? 1 : -1;
            for (var k = a + step; k != b; k += step)
            {
                var id = chain[k];
                if (_data.Stations.TryGetValue(id, out var sd) && sd.RouteControl) continue;
                var ds = r.Dia?.Stops.FirstOrDefault(x => x.StationId == id);
                var kind = _central.StopKind(r.Train, id);
                var stops = kind is "停車" or "運転停車" || kind == null && ds?.Stop is "停" or "運停";
                yield return new
                {
                    stationId = id,
                    afterStation = r.Stations[i - 1].St.Id,
                    name = _data.Line.StationName(id),
                    stopOnly = true, // 停車の指定だけ
                    stopType = ds == null ? (stops ? "臨時停車" : "通過（時刻表になし）") : ds.Stop is "停" or "運停" ? "停車" : "通過",
                    stopOverride = kind,
                    track = (int?)null,
                    options = new List<int>(),
                    source = "",
                    locked = false,
                    held = false, holdArrive = false, holdDepart = false,
                    manual = new List<object>(),
                    forced = false,
                    status = "",
                    by = new { stop = _central.StopMark(r.Train, id)?.View() }
                };
            }
        }
    }

    public object AdminView()
    {
        lock (_lock)
        {
            return _runs.Values.OrderBy(r => r.Train).Select(r => new
            {
                train = r.Train,
                type = r.Type,
                direction = r.Dir.Label(),
                dia = r.Dia != null,
                unyo = r.Dia != null ? _data.Turns.UnyoOf(r.Dia) : null,
                turn = DiaMode && r.Dia != null ? _data.Turns.View(r.Dia) : null, // 後運用（差し替えの候補つき）
                position = r.HasPosition ? _data.Line.DescribeZones(r.Player.Zones) : "不明",
                // ゲームに今ある進路（手動進路の取消用）
                gameRoutes = r.Player.GameRoutes.Select(g => new { interlock = g.Item1, route = g.Item2 }).ToList(), // lock の中で写しきる（JSON にするのはロックの外）
                stations = r.Stations.Where(s => !s.Done).Select(s => new
                {
                    stationId = s.St.Id,
                    name = s.St.Name,
                    stopType = s.StopType,
                    stopOverride = _central.StopKind(r.Train, s.St.Id),
                    track = s.Track,
                    options = s.Options,
                    source = s.TrackSource,
                    // 本線を通り抜けられる駅なら、その進路の回路（番線の回路を除く）。手動進路構成の配線図に［通過］ボタンを置く。通れなければ null
                    throughCircuits = s.St.Routes[r.Dir].Through.Count > 0 && !s.Terminal && !s.IsStart
                        ? s.St.Routes[r.Dir].Through.SelectMany(d => d.Circuits).Where(c => !s.St.TrackCircuit.ContainsValue(c)).Distinct().ToList()
                        : null,
                    locked = s.Locked,
                    held = _central.IsHeld(r.Train, s.St.Id),
                    holdArrive = (_central.Hold(r.Train, s.St.Id) & HoldKind.Arrive) != 0,
                    holdDepart = (_central.Hold(r.Train, s.St.Id) & HoldKind.Depart) != 0,
                    manual = ManualOptions(r, s).Select(o => new { action = o.Action, label = o.Label }).ToList(),
                    forced = _central.IsForced(r.Train, s.St.Id),
                    manualTaken = s.ManualUsed || s.ForceArrive || s.ForceDepart, // 駅扱いで取った（待っている）進路がある
                    status = Status(r, s),
                    // 指示の出所（司令員・駅扱い・自動＝処理の名前）と入れた時刻。指示がなければ null
                    by = new
                    {
                        track = _central.TrackMark(r.Train, s.St.Id)?.View(),
                        hold = _central.HoldMark(r.Train, s.St.Id)?.View(),
                        force = _central.ForceMark(r.Train, s.St.Id)?.View(),
                        stop = _central.StopMark(r.Train, s.St.Id)?.View(),
                        openAt = _central.OpenAtMark(r.Train, s.St.Id)?.View()
                    }
                }).ToList(),
                // 進路を扱わない駅（羽衣橋など）。列車別設定で臨時停車・臨時通過を選ぶだけの行。afterStation の駅（stations の駅）のすぐ後に並べる。
                // stations には入れない（stations は進路を扱う駅だけ、として読む所がある: 管理画面・試験など）
                stopStations = StopOnlyStations(r).ToList()
            }).ToList();
        }
    }
}

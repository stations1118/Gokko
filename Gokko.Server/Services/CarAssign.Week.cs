namespace Gokko.Server.Services;

/// <summary>
/// 車両部の週予定: 編成ごとに、今日から6日後までの運行番号の予定（乱数を使わない）と、日ごとの差し替え。明日から6日後までは確定の予定で、実際の日もこのとおりに回る。
/// ・今日は今の実際の割り当て。次の日からは、輪のとおりにつなぎ、交換点では車庫に戻し、検査の周期を過ぎた編成は車庫で検査に入れる
/// ・交換点で空いた運行は、戻った編成と同じ表の車庫の編成（走行キロの少ないもの）を充てる。差し替えで空いた運行は埋めず、注意に出す
/// ・車庫に残った編成のうち検査の日が来ているものも入場させる（表ごとに1日の上限まで）
/// ・差し替え（WeekChange）は CarDays.json に保存する。「予備に回す」はその日その編成を車庫に残し、「運行番号を充てる」はその日その運行に入れる
/// ・決めた表（DayState.WeekPlan。ピン）を記録し、次に表を作るときは、できるかぎりそのとおりにする（修繕・司令の変更などでできなくなった所だけ決め直し、注意に出す）
/// ・日が進むとき（Advance）は、この表の明日の分をそのまま実際の割り当てにする（CarAssign.Days.cs）
/// </summary>
public sealed partial class CarAssign
{
    /// <summary>週予定の差し替え1件。Day は絶対の日、Unyo が空なら予備に回す。同じ (Day, Set) は1つだけ。</summary>
    internal sealed class WeekChange
    {
        public int Day { get; set; }
        public string Set { get; set; } = "";
        public string Unyo { get; set; } = "";
        public string By { get; set; } = "";
        public string At { get; set; } = "";
    }

    /// <summary>1マス。Text は画面に出す字（運行番号・予備・検査の名前）、Unyo は運行番号（なければ空）。</summary>
    public sealed record WeekCell(string Text, string Unyo, bool Fixed, bool Changed, bool Editable, bool Out);
    /// <summary>Choices は、その編成を充てられる運行（同じ表の編成が入っている運行だけ。2両の編成を4両の運行に入れないため）。</summary>
    public sealed record WeekRow(string Set, string Pool, string Model, int Cars, IReadOnlyList<WeekCell> Cells, IReadOnlyList<string> Choices);
    /// <summary>Coupled は日ごとの、2本以上の編成で走る運行（その日は充てる先にしない。1本で置き換えると相手が外れるため）。</summary>
    public sealed record WeekView(IReadOnlyList<string> Days, IReadOnlyList<WeekRow> Rows, IReadOnlyList<string> Warnings, IReadOnlyList<string> Choices, IReadOnlyList<IReadOnlyList<string>> Coupled);

    private static readonly string[] WeekDayNames = ["今日", "明日", "明後日", "3日後", "4日後", "5日後", "6日後"];
    private const string SpareText = "予備";

    private sealed class SimSet
    {
        public int OutUntil, MonthlyDay, MajorDay;
        public string? OutReason, Early;
        public string MajorKind = Major;
    }

    /// <summary>BuildWeek の内部の結果（Advance が使う）。添字は今日からの日数（1〜6）。</summary>
    private sealed class WeekInternals
    {
        /// <summary>日ごとの、運行 → 編成。</summary>
        public Dictionary<string, List<string>>[] Runs { get; } = Enumerable.Range(0, 7).Select(_ => new Dictionary<string, List<string>>()).ToArray();
        /// <summary>運行ごとの出どころ（chain=前の日の運行から・plan=車両部の計画・week=週予定の差し替え・depot=車庫から。Prev は chain のときの前の日の運行）。</summary>
        public Dictionary<string, (string Kind, string Prev)>[] Src { get; } = Enumerable.Range(0, 7).Select(_ => new Dictionary<string, (string, string)>()).ToArray();
        /// <summary>その日に検査に入る編成。</summary>
        public List<string>[] Enter { get; } = Enumerable.Range(0, 7).Select(_ => new List<string>()).ToArray();
        /// <summary>明日、当てられなかった計画・差し替え（理由つき）。</summary>
        public List<(string Unyo, List<string> Sets)> BadPlan { get; } = new();
        public List<(WeekChange Change, string Why)> BadWeek { get; } = new();
        /// <summary>前の記録（ピン）と変わったマスがある・明日〜6日後のうちピンのない日がある。</summary>
        public bool PinsDiffer, PinsMissing;
    }

    /// <summary>編成の状態を読むだけ（S() と違い、記録にない編成を足さない）。</summary>
    private SetState Peek(string id) => _state!.Sets.TryGetValue(id, out var s) ? s : new SetState();

    /// <summary>週予定の見込み。</summary>
    public WeekView Week()
    {
        lock (_lock)
        {
            Refresh();
            var ex = new WeekInternals();
            var view = BuildWeek(ex);
            if (ex.PinsMissing || ex.PinsDiffer) WritePins(view);
            return view;
        }
    }

    /// <summary>表の明日〜6日後を、ピン（DayState.WeekPlan）として記録する。今日より前の日のピンは消す（_lock の中で）。</summary>
    private void WritePins(WeekView? view = null)
    {
        var st = _state!;
        view ??= BuildWeek();
        for (var d = 1; d <= 6; d++)
            st.WeekPlan[st.Day + d] = view.Rows.ToDictionary(r => r.Set, r => r.Cells[d].Text == SpareText ? "" : r.Cells[d].Text);
        foreach (var abs in st.WeekPlan.Keys.Where(k => k < st.Day).ToList()) st.WeekPlan.Remove(abs);
        Save();
    }

    /// <summary>運行番号を充てられる運行: 前の日の運行が交換点か車庫で夜を越す、輪の運行。</summary>
    private List<string> WeekChoices() => _day.Cycle.Values
        .Where(c => c.Next.Length > 0 && (c.Exchange || c.DepotNight) && _day.Cycle.TryGetValue(c.Next, out var n) && n.Next.Length > 0)
        .Select(c => c.Next).Distinct().OrderBy(u => u, Gokko.Common.Unyo.Comparer).ToList();

    // _lock の中で
    private WeekView BuildWeek(WeekInternals? ex = null)
    {
        ex ??= new WeekInternals();
        var st = _state!;
        var live = LiveUnyos();
        var poolOf = new Dictionary<string, string>();
        var info = new Dictionary<string, CarPart>();
        var order = new List<string>();
        foreach (var (pool, list) in _tables.Sets)
            foreach (var p in list.Where(p => p.Set != null))
                if (poolOf.TryAdd(p.Set!, pool)) { info[p.Set!] = p; order.Add(p.Set!); }
        var sim = order.ToDictionary(id => id, id =>
        {
            var s = Peek(id);
            return new SimSet { OutUntil = s.OutUntil, OutReason = s.OutReason, MonthlyDay = s.MonthlyDay, MajorDay = s.MajorDay, MajorKind = s.MajorKind, Early = s.Early };
        });
        var monthly = _day.Inspect.GetValueOrDefault(Monthly);
        var majorRule = _day.Inspect.GetValueOrDefault(Major) ?? new(200, 2, 0);
        bool MustS(SimSet s, int day) => !string.IsNullOrEmpty(s.Early) || s.MajorDay + (monthly?.Early ?? 0) <= day || monthly != null && day - s.MonthlyDay >= monthly.Period;
        var lap = new Dictionary<string, int>(); // その日、交換点で車庫に戻った編成 → 輪の日数（月検査の前倒しの幅に使う）
        bool DueS(string id, SimSet s, int day) => s.MajorDay <= day || monthly != null && day - s.MonthlyDay >= monthly.Period - Math.Max(monthly.Early, lap.GetValueOrDefault(id));
        bool BigS(SimSet s, int day) => s.MajorDay <= day && s.Early != Monthly || s.Early is Major or Overhaul;
        // 検査に入場させる（入れたら表の名前）
        bool EnterSim(SimSet s, int abs)
        {
            if (BigS(s, abs))
            {
                var rule = _day.Inspect.GetValueOrDefault(s.MajorKind) ?? majorRule;
                s.OutUntil = abs + Math.Max(1, rule.Out);
                s.OutReason = s.MajorKind;
                s.MonthlyDay = abs;
                s.MajorDay = abs + majorRule.Period;
                s.MajorKind = s.MajorKind == Major ? Overhaul : Major;
            }
            else if (monthly != null)
            {
                s.OutUntil = abs + Math.Max(1, monthly.Out);
                s.OutReason = Monthly;
                s.MonthlyDay = abs;
            }
            else return false;
            s.Early = null;
            return true;
        }
        var choices = WeekChoices();
        var ringUnyos = _rail.BaseDia.Values.Select(d => d.Unyo).OfType<string>().Distinct()
            .Where(u => _day.Cycle.TryGetValue(u, out var c) && c.Next.Length > 0).OrderBy(u => u, Gokko.Common.Unyo.Comparer).ToList();
        // 次の日を車庫で変えられないマス（その夜を駅・路線の外で過ごす運行、行き先の分からない特発臨）
        bool Blocks(WeekCell c) => c.Out || c.Unyo.Length > 0 && NightOutside(c.Unyo) || c.Unyo.Length == 0 && c.Fixed;
        bool NightOutside(string u) => _day.Cycle.TryGetValue(u, out var c) && c.Next.Length > 0 && !c.Exchange && !c.DepotNight;

        var cells = order.ToDictionary(id => id, _ => new WeekCell[7]);
        var warnings = new List<string>();
        var poolsOn = new Dictionary<string, HashSet<string>>(); // 運行 → 入っている編成の表（今日から6日後までの見込み）
        var coupledOn = Enumerable.Range(0, 7).Select(_ => new HashSet<string>()).ToArray(); // 日ごとの、2本以上の編成で走る運行
        WeekChange? ChangeOf(int abs, string id) => st.Week.FirstOrDefault(w => w.Day == abs && w.Set == id);

        void Snapshot(int d, Dictionary<string, List<string>> runs, Func<string, bool> isFixed, Dictionary<string, string>? special = null)
        {
            var abs = st.Day + d;
            var where = new Dictionary<string, string>();
            foreach (var (u, ids) in runs.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
            {
                if (ids.Count > 1) coupledOn[d].Add(u);
                foreach (var id in ids)
                {
                    where.TryAdd(id, u);
                    if (!poolsOn.TryGetValue(u, out var ps)) poolsOn[u] = ps = new();
                    if (poolOf.TryGetValue(id, out var pl)) ps.Add(pl);
                }
            }
            foreach (var id in order)
            {
                var s = sim[id];
                var w = ChangeOf(abs, id);
                WeekCell cell;
                if (s.OutUntil > abs) cell = new WeekCell(s.OutReason ?? "検査", "", false, false, false, true);
                else if (where.TryGetValue(id, out var u))
                    cell = new WeekCell(u, u, isFixed(u), w != null && w.Unyo == u, false, false);
                else if (special != null && special.TryGetValue(id, out var sp)) cell = new WeekCell(sp, "", true, false, false, false);
                else cell = new WeekCell(SpareText, "", false, w != null && w.Unyo.Length == 0, false, false);
                cells[id][d] = cell;
            }
        }

        // ---- 今日: 今の実際の割り当て ----
        var swaps = Swaps();
        var tonight = Night().Where(kv => live.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var runs0 = tonight.ToDictionary(kv => kv.Key, kv => kv.Value.Where(p => p.Set != null).Select(p => p.Set!).ToList());
        var special0 = new Dictionary<string, string>();
        foreach (var r in st.Rinji.Where(r => r.Unyo == null))
            foreach (var id in r.Parts) special0.TryAdd(id, "特発臨");
        Snapshot(0, runs0, u => NightOutside(u) || swaps.ContainsKey(u) || st.ManualBy.GetValueOrDefault(u) == ByDispatcher, special0);

        // ---- 次の日から ----
        var runs = runs0;
        var vacantPrev = new HashSet<string>(); // 前の日に、充てる編成がなく空いたままの運行
        var shortPrev = new HashSet<string>(); // そのうち、編成が足りなくて空いたもの
        for (var d = 1; d <= 6; d++)
        {
            var abs = st.Day + d;
            var dayName = WeekDayNames[d];
            var justBack = new HashSet<string>();
            foreach (var (id, s) in sim.Where(kv => kv.Value.OutUntil > 0 && kv.Value.OutUntil <= abs).ToList())
            { justBack.Add(id); s.OutUntil = 0; s.OutReason = null; }

            var next = new Dictionary<string, List<string>>();
            var src = ex.Src[d];
            var shortage = new HashSet<string>(); // 差し替えではなく、車庫の同じ表の編成が足りなくて空いた運行
            var used = new HashSet<string>();
            var srcPools = new Dictionary<string, List<string>>(); // 空いたときに充てる編成の表（戻った編成の表）
            var pin = st.WeekPlan.GetValueOrDefault(abs); // 前に決めた表（編成 → マスの字）。なければ null
            if (pin == null) ex.PinsMissing = true;
            lap.Clear();
            foreach (var (u, sets) in runs.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
            {
                if (!_day.Cycle.TryGetValue(u, out var c) || c.Next.Length == 0 || sets.Count == 0) continue;
                srcPools[c.Next] = sets.Select(id => poolOf[id]).ToList();
                if (c.Exchange)
                {
                    foreach (var id in sets) lap[id] = _day.RingLength.GetValueOrDefault(u, 1);
                    continue;
                }
                if (d == 1 && c.DepotNight && !swaps.ContainsKey(u) && IsFallback(u)) continue;
                if (d == 1 && c.DepotNight && swaps.ContainsKey(u) && tonight.GetValueOrDefault(u)?.Any(p => p.Set == null) == true) continue;
                if (c.DepotNight && sets.Any(id => MustS(sim[id], abs))) continue;
                if (sets.Any(id => used.Contains(id) || sim[id].OutUntil > abs)) continue;
                next[c.Next] = sets.ToList();
                src[c.Next] = ("chain", u);
                used.UnionWith(sets);
            }
            var weekVacant = new HashSet<string>();
            foreach (var u in vacantPrev) if (_day.Cycle.GetValueOrDefault(u) is { Next.Length: > 0 } pc && !next.ContainsKey(pc.Next))
            {
                weekVacant.Add(pc.Next);
                if (shortPrev.Contains(u)) shortage.Add(pc.Next);
            }

            // 車両部の計画（明日だけ）
            if (d == 1)
                foreach (var (u, ps) in st.Plan.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
                {
                    if (ps.Any(id => !sim.ContainsKey(id) || sim[id].OutUntil > abs || !string.IsNullOrEmpty(sim[id].Early)))
                    {
                        ex.BadPlan.Add((u, ps.ToList()));
                        continue;
                    }
                    foreach (var o in next.Where(kv => kv.Value.Intersect(ps).Any()).Select(kv => kv.Key).ToList()) next.Remove(o);
                    if (next.TryGetValue(u, out var was)) used.ExceptWith(was);
                    next[u] = ps.ToList();
                    src[u] = ("plan", "");
                    used.UnionWith(ps);
                    weekVacant.Remove(u);
                }

            // 週予定の差し替え
            var held = new HashSet<string>();
            foreach (var w in st.Week.Where(w => w.Day == abs).ToList())
            {
                if (!sim.TryGetValue(w.Set, out var ss))
                {
                    if (d == 1) ex.BadWeek.Add((w, "編成の表にないので"));
                    continue;
                }
                var prev = cells[w.Set][d - 1];
                string? why = null;
                if (ss.OutUntil > abs) why = "検査・修繕で出せないので";
                else if (Blocks(prev)) why = "前の夜に車庫に戻らないので";
                else if (d == 1 && st.Plan.Values.Any(v => v.Contains(w.Set))) why = "車両部の計画を先にしたので";
                else if (w.Unyo.Length > 0)
                {
                    if (!string.IsNullOrEmpty(ss.Early)) why = "検査を早めているので";
                    else if (!choices.Contains(w.Unyo)) why = $"運行{w.Unyo} は車庫で入れ替えられないので";
                    else if (coupledOn[d - 1].Contains(_day.Cycle.Values.FirstOrDefault(c => c.Next == w.Unyo)?.Unyo ?? "")) why = $"運行{w.Unyo} は2本以上の編成で走るので";
                    else if (d == 1 && st.Plan.ContainsKey(w.Unyo)) why = "車両部の計画を先にしたので";
                }
                if (why != null)
                {
                    warnings.Add($"{dayName}: {w.Set} の差し替えは使えません（前の夜を車庫で過ごさないか、検査・修繕中です）");
                    if (d == 1) ex.BadWeek.Add((w, why));
                    continue;
                }
                foreach (var o in next.Where(kv => kv.Value.Contains(w.Set)).Select(kv => kv.Key).ToList())
                {
                    next[o] = next[o].Where(id => id != w.Set).ToList();
                    if (next[o].Count == 0) { next.Remove(o); weekVacant.Add(o); }
                }
                used.Remove(w.Set);
                if (w.Unyo.Length == 0) { held.Add(w.Set); continue; }
                if (next.TryGetValue(w.Unyo, out var was)) used.ExceptWith(was);
                next[w.Unyo] = [w.Set];
                src[w.Unyo] = ("week", "");
                used.Add(w.Set);
                weekVacant.Remove(w.Unyo);
            }

            // 車庫にいて、検査に入れる編成（運行に入っていない・検査から戻った日でない・検査中でない）
            bool InDepot(string id) => !used.Contains(id) && !justBack.Contains(id) && sim[id].OutUntil == 0;
            var started = new Dictionary<string, int>(); // その日に入場させた本数（表ごと。重要部・全般検査は 表#major）
            var entered = ex.Enter[d];
            void Enter(string id)
            {
                if (!EnterSim(sim[id], abs)) return;
                entered.Add(id);
                var key = sim[id].OutReason == Monthly ? poolOf[id] : poolOf[id] + "#major";
                started[key] = started.GetValueOrDefault(key) + 1;
            }
            // 検査の周期を過ぎたものは入場。前に決めた表で、その日に検査に入る編成も入場
            foreach (var id in order.Where(id => InDepot(id) && MustS(sim[id], abs)).ToList()) Enter(id);
            if (pin != null)
                foreach (var id in order.Where(id => InDepot(id) && pin.GetValueOrDefault(id) is Monthly or Major or Overhaul).ToList()) Enter(id);

            // 空いた輪の運行を、戻った編成と同じ表の車庫の編成（前に決めた表でその運行に入っていたもの、なければ走行キロの少ないもの）で埋める
            foreach (var u in ringUnyos.Where(u => !next.ContainsKey(u) && !weekVacant.Contains(u)))
            {
                if (!srcPools.TryGetValue(u, out var need)) { weekVacant.Add(u); shortage.Add(u); continue; }
                var got = new List<string>();
                foreach (var pool in need)
                {
                    bool Usable(string id) => poolOf[id] == pool && !used.Contains(id) && sim[id].OutUntil == 0 && !held.Contains(id);
                    var pick = pin == null ? null : order.FirstOrDefault(id => pin.GetValueOrDefault(id) == u && Usable(id));
                    pick ??= order.Where(Usable).OrderBy(id => Peek(id).Km + (DueS(id, sim[id], abs) ? 1e9 : 0)).FirstOrDefault();
                    if (pick == null) continue;
                    got.Add(pick);
                    used.Add(pick);
                }
                if (got.Count > 0) { next[u] = got; src[u] = ("depot", ""); }
                if (got.Count < need.Count) { weekVacant.Add(u); shortage.Add(u); }
            }

            // 車庫に残った編成で、検査の日が来ているものも入場（表ごとに1日の上限まで）。前に決めた表がある日は、その表にないものは入れない
            if (pin == null)
            {
                var skipped = new HashSet<string>();
                foreach (var id in order.Where(id => InDepot(id) && DueS(id, sim[id], abs) && BigS(sim[id], abs)).OrderBy(id => sim[id].MajorDay).ToList())
                {
                    if (started.GetValueOrDefault(poolOf[id] + "#major") >= 1) { skipped.Add(id); continue; }
                    Enter(id);
                }
                foreach (var id in order.Where(id => InDepot(id) && !skipped.Contains(id) && DueS(id, sim[id], abs)).OrderBy(id => sim[id].MonthlyDay).ToList())
                {
                    var limit = Math.Max(1, (int)Math.Ceiling(_tables.Sets[poolOf[id]].Count / 6.0));
                    if (started.GetValueOrDefault(poolOf[id]) >= limit) continue;
                    Enter(id);
                }
            }

            foreach (var u in weekVacant.OrderBy(u => u, Gokko.Common.Unyo.Comparer).Where(u => !next.ContainsKey(u)))
                warnings.Add(shortage.Contains(u) ? $"{dayName}: 運行{u} は、車庫に同じ表の編成が足りません。その日は代わりの組成で埋めます" : $"{dayName}: 運行{u} に充てる編成がありません（充当車両なし）");
            foreach (var g in next.SelectMany(kv => kv.Value).GroupBy(id => id).Where(g => g.Count() > 1))
                warnings.Add($"{dayName}: {g.Key} を2つの運行に入れています");

            runs = next;
            ex.Runs[d] = next;
            vacantPrev = weekVacant.Where(u => !next.ContainsKey(u)).ToHashSet();
            shortPrev = shortage.Where(vacantPrev.Contains).ToHashSet();
            Snapshot(d, runs, NightOutside);
        }

        // 前に決めた表（ピン）と変わったマスは、注意に出す（修繕・司令の変更などで、そのとおりにできなくなった所）
        for (var d = 1; d <= 6; d++)
        {
            if (!st.WeekPlan.TryGetValue(st.Day + d, out var pin)) continue;
            foreach (var id in order)
            {
                if (!pin.TryGetValue(id, out var was)) continue;
                var cell = cells[id][d];
                var now = cell.Text == SpareText ? "" : cell.Text;
                if (was == now) continue;
                ex.PinsDiffer = true;
                var reason = cell.Out ? (cell.Text == Repair ? "修繕のため" : $"{cell.Text}に入るため")
                    : was is Monthly or Major or Overhaul or Repair ? "検査・修繕の予定が変わったため"
                    : !string.IsNullOrEmpty(Peek(id).Early) ? "検査を早めたため" : "";
                warnings.Add($"{WeekDayNames[d]}: {id} の予定が {(was.Length == 0 ? SpareText : was)} から {(now.Length == 0 ? SpareText : now)} に変わりました" + (reason.Length > 0 ? $"（{reason}）" : ""));
            }
        }

        // 変えてよいマス: 前の日のマスが下線でなく、検査・修繕中でもない（今のマスも検査・修繕中でない）
        var rows = new List<WeekRow>();
        foreach (var id in order)
        {
            var row = cells[id];
            for (var d = 1; d <= 6; d++)
                row[d] = row[d] with { Editable = !row[d].Out && !Blocks(row[d - 1]) };
            rows.Add(new WeekRow(id, poolOf[id], info[id].Model, info[id].Cars, row, choices.Where(u => poolsOn.GetValueOrDefault(u)?.Contains(poolOf[id]) == true).ToList()));
        }
        return new WeekView(WeekDayNames, rows, warnings, choices, coupledOn.Select(h => (IReadOnlyList<string>)h.OrderBy(u => u, Gokko.Common.Unyo.Comparer).ToList()).ToList());
    }

    /// <summary>
    /// 週予定の差し替えを決める（remove なら取り消す）。day は今日からの日数（1〜6）、unyo が空なら予備に回す。
    /// 返すのは、だめなときの理由（よければ null）。
    /// </summary>
    public string? SetWeek(int day, string? set, string? unyo, bool remove, string by)
    {
        lock (_lock)
        {
            Refresh();
            var st = _state!;
            if (day is < 1 or > 6) return "日は 1〜6（明日〜6日後）で指定してください";
            var id = AllSets().FirstOrDefault(p => string.Equals(p.Set, set?.Trim(), StringComparison.OrdinalIgnoreCase))?.Set;
            if (id == null) return $"「{set}」は編成の表にない編成番号です";
            var abs = st.Day + day;
            var label = $"{WeekDayNames[day]}（{abs}日目）";
            var existing = st.Week.FirstOrDefault(w => w.Day == abs && w.Set == id);
            if (remove)
            {
                if (existing == null) return $"{id} の{WeekDayNames[day]}の差し替えはありません";
                st.Week.Remove(existing);
                Note($"{label}: {id} の週予定の差し替えを取り消し", abs);
                st.WeekPlan.GetValueOrDefault(abs)?.Remove(id); // この編成のその日のピンは、差し替えで決め直す
                WritePins();
                return null;
            }
            var view = BuildWeek();
            var cell = view.Rows.First(r => r.Set == id).Cells[day];
            if (!cell.Editable) return $"{id} の{WeekDayNames[day]}は変えられません（検査・修繕中か、前の夜を駅などで過ごす運行です）";
            var u = "";
            if (!string.IsNullOrWhiteSpace(unyo))
            {
                if (Gokko.Common.Unyo.Normalize(unyo) is not { } n) return "運行番号を入れてください";
                if (!view.Choices.Contains(n)) return $"運行{n} は選べません（前の日の運行が交換点か車庫で夜を越す、輪の運行だけです）";
                if (view.Rows.First(r => r.Set == id) is var row && !row.Choices.Contains(n)) return $"運行{n} には充てられません（{id}と同じ表（{row.Pool}）の編成が入る運行だけです）";
                if (view.Coupled[day].Contains(n)) return $"運行{n} は{WeekDayNames[day]}に2本以上の編成で走る見込みなので、充てられません";
                if (st.Week.FirstOrDefault(w => w.Day == abs && w.Set != id && w.Unyo == n) is { } other) return $"運行{n} には{other.Set}を充てています";
                u = n;
            }
            st.Week.RemoveAll(w => w.Day == abs && w.Set == id);
            st.Week.Add(new WeekChange { Day = abs, Set = id, Unyo = u, By = by, At = DateTime.Now.ToString("yyyy-MM-dd HH:mm") });
            Note(u.Length == 0 ? $"{label}: {id} を予備に回す（週予定）" : $"{label}: {id} を運行{u} に充てる（週予定）", abs);
            st.WeekPlan.GetValueOrDefault(abs)?.Remove(id); // この編成のその日のピンは、差し替えで決め直す
            WritePins();
            return null;
        }
    }
}

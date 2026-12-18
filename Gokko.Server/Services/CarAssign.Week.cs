namespace Gokko.Server.Services;

/// <summary>
/// 車両部の週予定: 編成ごとに、今日から6日後までの運行番号の見込み（乱数を使わない。記録は変えない）と、日ごとの差し替え。
/// ・今日は今の実際の割り当て。次の日からは、輪のとおりにつなぎ、交換点では車庫に戻し、検査の周期を過ぎた編成は車庫で検査に入れる
/// ・交換点で空いた運行は、戻った編成と同じ表の車庫の編成（走行キロの少ないもの）を充てる見込み。差し替えで空いた運行は埋めず、注意に出す
/// ・差し替え（WeekChange）は CarDays.json に保存する。「予備に回す」はその日その編成を車庫に残し、「運行番号を充てる」はその日その運行に入れる
/// ・日が進むとき（Advance）に、その日の差し替えを当てる（CarAssign.Days.cs）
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

    /// <summary>編成の状態を読むだけ（S() と違い、記録にない編成を足さない）。</summary>
    private SetState Peek(string id) => _state!.Sets.TryGetValue(id, out var s) ? s : new SetState();

    /// <summary>週予定の見込み。</summary>
    public WeekView Week()
    {
        lock (_lock)
        {
            Refresh();
            return BuildWeek();
        }
    }

    /// <summary>運行番号を充てられる運行: 前の日の運行が交換点か車庫で夜を越す、輪の運行。</summary>
    private List<string> WeekChoices() => _day.Cycle.Values
        .Where(c => c.Next.Length > 0 && (c.Exchange || c.DepotNight) && _day.Cycle.TryGetValue(c.Next, out var n) && n.Next.Length > 0)
        .Select(c => c.Next).Distinct().OrderBy(u => u, Gokko.Common.Unyo.Comparer).ToList();

    // _lock の中で
    private WeekView BuildWeek()
    {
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
        bool DueS(SimSet s, int day) => s.MajorDay <= day || monthly != null && day - s.MonthlyDay >= monthly.Period - monthly.Early;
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
            var shortage = new HashSet<string>(); // 差し替えではなく、車庫の同じ表の編成が足りなくて空いた運行
            var used = new HashSet<string>();
            var srcPools = new Dictionary<string, List<string>>(); // 空いたときに充てる編成の表（戻った編成の表）
            foreach (var (u, sets) in runs.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
            {
                if (!_day.Cycle.TryGetValue(u, out var c) || c.Next.Length == 0 || sets.Count == 0) continue;
                srcPools[c.Next] = sets.Select(id => poolOf[id]).ToList();
                if (c.Exchange) continue;
                if (d == 1 && c.DepotNight && !swaps.ContainsKey(u) && IsFallback(u)) continue;
                if (d == 1 && c.DepotNight && swaps.ContainsKey(u) && tonight.GetValueOrDefault(u)?.Any(p => p.Set == null) == true) continue;
                if (c.DepotNight && sets.Any(id => MustS(sim[id], abs))) continue;
                if (sets.Any(id => used.Contains(id) || sim[id].OutUntil > abs)) continue;
                next[c.Next] = sets.ToList();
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
                    if (ps.Any(id => !sim.ContainsKey(id) || sim[id].OutUntil > abs || !string.IsNullOrEmpty(sim[id].Early))) continue;
                    foreach (var o in next.Where(kv => kv.Value.Intersect(ps).Any()).Select(kv => kv.Key).ToList()) next.Remove(o);
                    if (next.TryGetValue(u, out var was)) used.ExceptWith(was);
                    next[u] = ps.ToList();
                    used.UnionWith(ps);
                    weekVacant.Remove(u);
                }

            // 週予定の差し替え
            var held = new HashSet<string>();
            foreach (var w in st.Week.Where(w => w.Day == abs).ToList())
            {
                if (!sim.TryGetValue(w.Set, out var ss)) continue;
                var prev = cells[w.Set][d - 1];
                var bad = ss.OutUntil > abs || Blocks(prev) || d == 1 && st.Plan.Values.Any(v => v.Contains(w.Set))
                    || w.Unyo.Length > 0 && (!choices.Contains(w.Unyo) || coupledOn[d - 1].Contains(_day.Cycle.Values.FirstOrDefault(c => c.Next == w.Unyo)?.Unyo ?? "") || d == 1 && st.Plan.ContainsKey(w.Unyo));
                if (bad) { warnings.Add($"{dayName}: {w.Set} の差し替えは使えません（前の夜を車庫で過ごさないか、検査・修繕中です）"); continue; }
                foreach (var o in next.Where(kv => kv.Value.Contains(w.Set)).Select(kv => kv.Key).ToList())
                {
                    next[o] = next[o].Where(id => id != w.Set).ToList();
                    if (next[o].Count == 0) { next.Remove(o); weekVacant.Add(o); }
                }
                used.Remove(w.Set);
                if (w.Unyo.Length == 0) { held.Add(w.Set); continue; }
                if (next.TryGetValue(w.Unyo, out var was)) used.ExceptWith(was);
                next[w.Unyo] = [w.Set];
                used.Add(w.Set);
                weekVacant.Remove(w.Unyo);
            }

            // 車庫に残った編成で、検査の周期を過ぎたものは入場（日が来ているだけの入場は見込みに入れない）
            foreach (var id in order.Where(id => !used.Contains(id) && !justBack.Contains(id) && sim[id].OutUntil == 0 && MustS(sim[id], abs)).ToList())
            {
                var s = sim[id];
                var big = s.MajorDay <= abs && s.Early != Monthly || s.Early is Major or Overhaul;
                if (big)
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
                else continue;
                s.Early = null;
            }

            // 空いた輪の運行を、戻った編成と同じ表の車庫の編成（走行キロの少ないもの）で埋める見込み
            foreach (var u in ringUnyos.Where(u => !next.ContainsKey(u) && !weekVacant.Contains(u)))
            {
                if (!srcPools.TryGetValue(u, out var need)) { weekVacant.Add(u); shortage.Add(u); continue; }
                var got = new List<string>();
                foreach (var pool in need)
                {
                    var pick = order.Where(id => poolOf[id] == pool && !used.Contains(id) && sim[id].OutUntil == 0 && !held.Contains(id))
                        .OrderBy(id => Peek(id).Km + (DueS(sim[id], abs) ? 1e9 : 0)).FirstOrDefault();
                    if (pick == null) continue;
                    got.Add(pick);
                    used.Add(pick);
                }
                if (got.Count > 0) next[u] = got;
                if (got.Count < need.Count) { weekVacant.Add(u); shortage.Add(u); }
            }

            foreach (var u in weekVacant.OrderBy(u => u, Gokko.Common.Unyo.Comparer).Where(u => !next.ContainsKey(u)))
                warnings.Add(shortage.Contains(u) ? $"{dayName}: 運行{u} は、車庫に同じ表の編成が足りない見込みです（実際は、代わりの組成で埋めることがあります）" : $"{dayName}: 運行{u} に充てる編成がありません（充当車両なし）");
            foreach (var g in next.SelectMany(kv => kv.Value).GroupBy(id => id).Where(g => g.Count() > 1))
                warnings.Add($"{dayName}: {g.Key} を2つの運行に入れています");

            runs = next;
            vacantPrev = weekVacant.Where(u => !next.ContainsKey(u)).ToHashSet();
            shortPrev = shortage.Where(vacantPrev.Contains).ToHashSet();
            Snapshot(d, runs, NightOutside);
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
                Save();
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
            Save();
            return null;
        }
    }
}

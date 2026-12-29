namespace Gokko.Server.Services;

/// <summary>
/// 車両部の週予定: 編成ごとに、今日から6日後までの運行番号の予定（乱数を使わない）と、日ごとの差し替え。明日から6日後までは確定の予定で、実際の日もこのとおりに回る。
/// ・今日は今の実際の割り当て。次の日からは、輪のとおりにつなぎ、交換点では車庫に戻し、検査の周期を過ぎた編成は車庫で検査に入れる
/// ・交換点で空いた運行は、戻った編成と同じ表の車庫の編成（走行キロの少ないもの）を充てる。差し替えで空いた運行は埋めず、注意に出す
/// ・同じ表の編成が揃わなければ、その運行の組成の表から、車庫の編成で組めるものを充てる。どれも組めなければ空けて注意に出す（両数の足りない編成では走らせない）
/// ・車庫に残った編成のうち検査の日が来ているものも入場させる（表ごとに1日の上限まで）
/// ・差し替え（WeekChange）は CarDays.json に保存する。「予備に回す」はその日その編成を車庫に残し、「運行番号を充てる」はその日その運行に入れる
/// ・決めた表（DayState.WeekPlan。ピン）を記録し、次に表を作るときは、できるかぎりそのとおりにする（修繕・今日の差し替えなどでできなくなった所だけ決め直し、注意に出す）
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

    /// <summary>1マス。Text は画面に出す字（運行番号・予備・検査の名前）、Unyo は運行番号（なければ空）。Short は、週予定で充てたが両数が足りず、その日はまだ充てていない扱いのマス（編成は車庫）。</summary>
    public sealed record WeekCell(string Text, string Unyo, bool Fixed, bool Changed, bool Editable, bool Out, bool Short = false);
    /// <summary>Choices は、その編成を充てられる運行（その運行の分類の組成に、この編成の表が入っているものだけ。2両の編成を3両の組成に入れないため）。</summary>
    /// Cross は、Choices のうち分類の違う運行（組成の表にない組み合わせでも充てられる）。
    public sealed record WeekRow(string Set, string Pool, string Model, int Cars, IReadOnlyList<WeekCell> Cells, IReadOnlyList<string> Choices, IReadOnlyList<string> Cross);
    /// <summary>運行番号ごとの表示の行。Need はその運行に要る両数（組成の表で両数が1つに決まらないときは null）、Choosable は週予定で編成を充てられるか。</summary>
    /// Comps はその運行の組成（編成の表の名前を「+」でつないだもの）。画面で、足してゆける編成を選ぶのに使う。
    /// Loose は、日ごとの、手で入れた編成番号のない車両（なければ Text が空）。
    public sealed record WeekUnyo(string Unyo, string Table, int? Need, bool Choosable, IReadOnlyList<string> Comps, IReadOnlyList<WeekLoose> Loose);
    public sealed record WeekLoose(string Text, int Cars);

    /// <summary>今の編成の表の並び（pools）に足していって、その組成（comp）にできるか。</summary>
    private static bool CanGrow(IEnumerable<string> pools, string comp)
    {
        var rest = comp.Split('+').ToList();
        return pools.All(rest.Remove);
    }

    /// <summary>「…ので」の理由を「…ため」にする。</summary>
    private static string Because(string why) => why.EndsWith("ので") ? why[..^2] + "ため" : why;
    /// <summary>入場・出場の予定1件（車両運用報に使う）。Day は今日からの日数、Work は検査・修繕・休車、Trial は出場のあと試運転をするか、Place は入場先・出場元。</summary>
    public sealed record WeekMove(int Day, bool Enter, string Set, string Model, int Cars, string Work, bool Trial, string Place);
    public sealed record WeekView(IReadOnlyList<string> Days, IReadOnlyList<WeekRow> Rows, IReadOnlyList<string> Warnings, IReadOnlyList<string> Choices, IReadOnlyList<WeekUnyo> Unyos, IReadOnlyList<WeekMove> Moves);

    private const string SpareText = "予備";
    /// <summary>検査が重なりそうなときに、重要部・全般検査を期限より早く入れてよい日数。</summary>
    private const int PullAhead = 60;
    /// <summary>同じく、月検査を期限より早く入れてよい日数。</summary>
    private const int PullMonthlyAhead = 15;

    private sealed class SimSet
    {
        public int OutUntil, MonthlyDay, MajorDay;
        public string? OutReason, Early;
        public string MajorKind = Major;
        /// <summary>送り込み・返却を予約した日（なければ 0。CarAssign.FerryBooking.cs）。</summary>
        public int SendDay, BackRunDay;
        /// <summary>休車明けの試運転に入った（次の日に運用へ戻る）。</summary>
        public bool TrialRun;
    }

    /// <summary>BuildWeek の内部の結果（Advance が使う）。添字は今日からの日数（1〜6）。</summary>
    private sealed class WeekInternals
    {
        /// <summary>日ごとの、運行 → 編成。</summary>
        public Dictionary<string, List<string>>[] Runs { get; } = Enumerable.Range(0, 7).Select(_ => new Dictionary<string, List<string>>()).ToArray();
        /// <summary>運行ごとの出どころ（chain=前の日の運行から・plan=車両部の計画・week=週予定の差し替え・depot=車庫から。Prev は chain のときの前の日の運行）。</summary>
        public Dictionary<string, (string Kind, string Prev)>[] Src { get; } = Enumerable.Range(0, 7).Select(_ => new Dictionary<string, (string, string)>()).ToArray();
        /// <summary>その日に検査に入る編成（Big なら重要部・全般検査、そうでなければ月検査）。</summary>
        public List<(string Set, bool Big)>[] Enter { get; } = Enumerable.Range(0, 7).Select(_ => new List<(string, bool)>()).ToArray();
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

    /// <summary>
    /// その表（分類）で出せる組成（編成の表の名前・[形式 N両] の並び）。CarRules.csv をたどる。余り(...) は読まない。
    /// 江限-6 なら [3020形] [江原2連,江原4連] [江原2連,江原2連,江原2連] [江原3連,江原3連]。
    /// usualFirst なら、代わりの組成（割合 0）を後ろに並べる。
    /// </summary>
    private static List<List<string>> Comps(Tables t, string name, int depth = 0, bool usualFirst = false)
    {
        if (t.Sets.ContainsKey(name) || name.StartsWith('[')) return [[name]];
        if (depth > 10 || !t.Rules.TryGetValue(name, out var outs)) return [];
        var res = new List<List<string>>();
        foreach (var o in usualFirst ? outs.OrderBy(o => o.Weight == 0).ToList() : outs)
        {
            if (o.Body.Trim().StartsWith("余り(")) continue;
            var acc = new List<List<string>> { new() };
            foreach (var part in o.Body.Split('+').Select(x => x.Trim()))
            {
                var sub = Comps(t, part, depth + 1, usualFirst);
                acc = acc.SelectMany(a => sub.Select(s => a.Concat(s).ToList())).Take(200).ToList();
            }
            res.AddRange(acc);
        }
        return res;
    }

    /// <summary>組成の1つ分の両数（編成の表ならその表の両数、[形式 N両] なら N）。</summary>
    private static int PartCars(Tables t, string part)
    {
        if (t.Sets.TryGetValue(part, out var l)) return l.Count > 0 ? l[0].Cars : 0;
        var x = part.Trim('[', ']').Trim();
        var sp = x.LastIndexOf(' ');
        return sp > 0 && int.TryParse(x[(sp + 1)..].TrimEnd('両'), out var n) ? n : 0;
    }

    /// <summary>運行の組成の情報: 要る両数（1つに決まらなければ null）・入れてよい編成の表・組成（表の名前を並べ替えたもの）。</summary>
    private (int? Need, HashSet<string> Pools, List<string> Comps) RunComps(string u)
    {
        var comps = Comps(_tables, TableOf(u));
        var sums = comps.Select(c => c.Sum(p => PartCars(_tables, p))).Distinct().ToList();
        return (sums.Count == 1 ? sums[0] : null,
            comps.SelectMany(c => c).Where(_tables.Sets.ContainsKey).ToHashSet(),
            comps.Select(c => string.Join("+", c.OrderBy(p => p, StringComparer.Ordinal))).Distinct().ToList());
    }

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
            return new SimSet { OutUntil = s.OutUntil, OutReason = s.OutReason, MonthlyDay = s.MonthlyDay, MajorDay = s.MajorDay, MajorKind = s.MajorKind, Early = s.Early, SendDay = SendBookDay(id), BackRunDay = ReturnBookDay(id) };
        });
        var monthly = _day.Inspect.GetValueOrDefault(Monthly);
        var majorRule = _day.Inspect.GetValueOrDefault(Major) ?? new(90, 14, 14);
        // away: このあと車庫の外で越す夜の数。次に車庫へ戻る日までに周期を過ぎるなら、もう待てない
        // 検査の回送の本数（向きごと）。sent は、その日に送り込んだ本数
        int sendCap = FerryCount(true), returnCap = FerryCount(false), sent = 0, returned = 0;
        // 1日に使える本数（ほかの臨時列車と重なって走れない回送は数えない）
        int sendOpen = _rail.Ferries.Count(f => f.Outbound && f.Blocked.Length == 0), returnOpen = _rail.Ferries.Count(f => !f.Outbound && f.Blocked.Length == 0);
        // 送り込みを予約した編成は、予約の日に「入れなければならない」になる（その日まで重要部・全般検査には入れない）
        bool MustS(SimSet s, int day, int away = 0) => monthly != null && day + away - s.MonthlyDay >= monthly.Period
            || (s.SendDay > 0 ? day + away >= s.SendDay : !string.IsNullOrEmpty(s.Early) || s.MajorDay <= day + away + Math.Min(1, sendCap));
        var lap = new Dictionary<string, int>(); // その日、交換点で車庫に戻った編成 → 輪の日数（月検査の前倒しの幅に使う）
        bool MonthlyDueS(string id, SimSet s, int day) => monthly != null && day - s.MonthlyDay >= monthly.Period - Math.Max(monthly.Early, lap.GetValueOrDefault(id));
        bool DueS(string id, SimSet s, int day) => (s.SendDay > 0 ? day >= s.SendDay : s.MajorDay - majorRule.Early <= day) || MonthlyDueS(id, s, day);
        bool BigS(SimSet s, int day) => s.SendDay > 0 ? day >= s.SendDay : s.MajorDay - majorRule.Early <= day && s.Early != Monthly || s.Early is Major or Overhaul;
        // 検査に入場させる（入れたら表の名前）
        bool EnterSim(SimSet s, int abs, bool big, bool arrived = false)
        {
            if (big && !arrived && sendCap > 0)
            {
                // 予約の分は、日のはじめに本数へ数えてある
                if (s.SendDay > 0) s.SendDay = 0;
                else if (sent >= sendOpen) return false;
                else sent++;
                (s.OutReason, s.OutUntil) = (SendRun, abs + 1);
                return true;
            }
            if (big)
            {
                var rule = _day.Inspect.GetValueOrDefault(s.MajorKind) ?? majorRule;
                s.OutUntil = abs + Math.Max(1, rule.Out);
                s.OutReason = s.MajorKind;
                s.MonthlyDay = s.OutUntil;
                s.MajorDay = s.OutUntil + majorRule.Period;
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
        // 次の日を車庫で変えられないマス（その夜を駅・路線の外で停泊する運行、行き先の分からない特発臨）
        bool Blocks(WeekCell c) => c.Out || !c.Short && c.Unyo.Length > 0 && NightOutside(c.Unyo) || c.Unyo.Length == 0 && c.Fixed;
        bool NightOutside(string u) => _day.Cycle.TryGetValue(u, out var c) && c.Next.Length > 0 && !c.Exchange && !c.DepotNight;

        var cells = order.ToDictionary(id => id, _ => new WeekCell[7]);
        var warnings = new List<string>();
        var moves = new List<WeekMove>();
        void Move(int d, bool enter, string id, string work, bool trial = false) => moves.Add(new WeekMove(d, enter, id, info[id].Model, info[id].Cars, work, trial || !enter && work is Major or Overhaul or Repair, work is Major or Overhaul or SendRun or ReturnRun ? ShopOf(id) : Depot));
        var trialUnyos = _rail.TrialUnyos();
        var trialDone = TrialDone();
        var poolsOn = new Dictionary<string, HashSet<string>>(); // 運行 → 入っている編成の表（今日から6日後までの見込み）
        var runInfo = new Dictionary<string, (int? Need, HashSet<string> Pools, List<string> Comps)>();
        (int? Need, HashSet<string> Pools, List<string> Comps) InfoOf(string u) => runInfo.TryGetValue(u, out var r) ? r : runInfo[u] = RunComps(u);
        int CarsOf(IEnumerable<string> ids) => ids.Sum(id => info.TryGetValue(id, out var p) ? p.Cars : 0);
        WeekChange? ChangeOf(int abs, string id) => st.Week.FirstOrDefault(w => w.Day == abs && w.Set == id);

        // partial: 週予定で充てたが両数が足りず、その日は充てていない扱いの編成 → 運行（マスには運行番号を出す）
        void Snapshot(int d, Dictionary<string, List<string>> runs, Func<string, bool> isFixed, Dictionary<string, string>? special = null, Dictionary<string, string>? partial = null)
        {
            var abs = st.Day + d;
            var where = new Dictionary<string, string>();
            foreach (var (u, ids) in runs.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
            {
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
                if (s.OutUntil > abs)
                {
                    // 予約した日は、試運転の運行を出す
                    var book = st.Bookings.GetValueOrDefault(id) is { Dropped.Length: 0 } b && b.Day == abs ? "試運転" + b.Unyo : null;
                    cell = new WeekCell(book == null ? s.OutReason ?? "検査" : s.OutReason == ReturnRun ? $"{ReturnRun}・{book}" : book, "", false, false, false, true);
                }
                else if (where.TryGetValue(id, out var u))
                    cell = new WeekCell(u, u, isFixed(u), w != null && w.Unyo == u, false, false);
                else if (partial != null && partial.TryGetValue(id, out var pu)) cell = new WeekCell(pu, pu, false, true, false, false, true);
                else if (special != null && special.TryGetValue(id, out var sp)) cell = new WeekCell(sp, "", true, false, false, false);
                else cell = new WeekCell(SpareText, "", false, w != null && w.Unyo.Length == 0, false, false);
                cells[id][d] = cell;
            }
        }

        // ---- 今日: 今の実際の割り当て ----
        var swaps = Swaps();
        var moved = Moves();
        var tonight = Night().Where(kv => live.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var runs0 = tonight.ToDictionary(kv => kv.Key, kv => kv.Value.Where(p => p.Set != null).Select(p => p.Set!).ToList());
        var special0 = new Dictionary<string, string>();
        foreach (var r in st.Rinji.Where(r => r.Unyo == null))
            foreach (var id in r.Parts) special0.TryAdd(id, "特発臨");
        foreach (var id in order)
        {
            var s = Peek(id);
            if (s.OutUntil > st.Day && s.OutFrom == st.Day && s.OutReason != Trial && !IsWait(s.OutReason) && s.OutReason != Approval && s.OutReason is not (ReturnWait or SendWait)) Move(0, s.OutReason != ReturnRun, id, s.OutReason ?? "", s.OutReason == ReturnRun);
            // 返却の回送の日に試運転も充当した編成（状態は承認待ち）
            if ((s.OutReason == Approval || s.OutUntil == 0) && st.Ferries.ContainsValue(id)) Move(0, false, id, ReturnRun, true);
            if (s.BackDay == st.Day && s.BackFrom != null) Move(0, false, id, s.BackFrom, trialUnyos.Any(u => st.Today.GetValueOrDefault(u)?.Parts.Contains(id) == true));
        }
        Snapshot(0, runs0, u => NightOutside(u) || swaps.ContainsKey(u), special0);

        // ---- 次の日から ----
        var runs = runs0;
        // 手で入れた編成番号のない車両（運行 → 車両。Prev は前の日の運行）。車庫で夜を越すまで続きの運行に残り、車庫に戻ったら、その運行の組成の表から充て直す
        var loose = tonight.Where(kv => kv.Value.Any(p => p.Set == null && IsNagano(p)) && _day.Cycle.GetValueOrDefault(kv.Key) is { Next.Length: > 0 })
            .ToDictionary(kv => kv.Key, kv => (Parts: kv.Value.Where(p => p.Set == null).ToList(), Prev: ""));
        var looseOn = new Dictionary<string, (List<CarPart> Parts, string Prev)>[7];
        looseOn[0] = loose;
        // 手で決めた車両・車両部の計画・差し替えで、両数の足りない編成が入っている運行（車庫で夜を越しても、そのままつなぐ）
        var shortByHand = tonight.Where(kv => swaps.ContainsKey(kv.Key) || kv.Value.Any(p => p.Set == null) || ByHand(SourceOf(kv.Key, moved))).Select(kv => kv.Key).ToHashSet();
        bool ShortRun(string u, IEnumerable<string> ids) => InfoOf(u).Need is { } n && CarsOf(ids) < n;
        var vacantPrev = new HashSet<string>(); // 前の日に、充てる編成がなく空いたままの運行
        var shortPrev = new HashSet<string>(); // そのうち、編成が足りなくて空いたもの
        for (var d = 1; d <= 6; d++)
        {
            var abs = st.Day + d;
            var dayName = DateText(abs);
            var justBack = new HashSet<string>();
            var waiting = new List<string>(); // 休車明けの試運転を待つ編成
            var back = new List<(string Id, string Work)>();
            (sent, returned) = (sim.Values.Count(x => x.SendDay == abs), sim.Values.Count(x => x.BackRunDay == abs));
            foreach (var (id, s) in sim.Where(kv => kv.Value.OutUntil > 0).OrderBy(kv => !BookedBy(kv.Key, abs)).ThenBy(kv => kv.Key, StringComparer.Ordinal).ToList())
            {
                if (s.OutUntil > abs)
                {
                    if (s.OutReason == Rest) { s.MonthlyDay++; s.MajorDay++; }
                    // 返却の予約の日は、出場と検車区の側の試運転が済んでいるものとする
                    if (s.BackRunDay != abs) continue;
                }
                if (s.BackRunDay == abs && (IsWait(s.OutReason) || s.OutReason == ReturnWait))
                {
                    (s.OutReason, s.OutUntil, s.BackRunDay) = (ReturnRun, abs + 1, 0);
                    Move(d, false, id, ReturnRun, trial: true);
                    continue;
                }
                if (s.OutReason == SendRun || s.OutReason == SendWait && sendCap == 0)
                {
                    EnterSim(s, abs, true, arrived: true);
                    Move(d, true, id, s.OutReason!);
                    continue;
                }
                if (s.OutReason == SendWait)
                {
                    if (s.SendDay > abs) s.OutUntil = abs + 1;
                    else if (s.SendDay == abs || sent < sendOpen) { EnterSim(s, abs, true); Move(d, true, id, SendRun); }
                    else s.OutUntil = abs + 1;
                    continue;
                }
                // 返却で江ノ原に戻ったあとは、江ノ原の試運転と承認を待つ（この表の間は戻らないものとする）
                if (s.OutReason == ReturnRun || s.OutReason == ReturnWait && returnCap == 0)
                {
                    (s.OutReason, s.OutUntil) = (WaitHome, abs + 7);
                    continue;
                }
                if (s.OutReason == ReturnWait)
                {
                    if (s.BackRunDay > abs) s.OutUntil = abs + 1;
                    else if (returned < returnOpen) { returned++; (s.OutReason, s.OutUntil) = (ReturnRun, abs + 1); Move(d, false, id, ReturnRun, trial: true); }
                    else s.OutUntil = abs + 1;
                    continue;
                }
                if (s.OutReason == Rest || s.OutReason == Trial && !(d == 1 ? trialDone.Contains(id) : s.TrialRun))
                {
                    if (s.OutReason == Rest) back.Add((id, Rest));
                    (s.OutReason, s.OutUntil, s.TrialRun) = (Trial, abs + 1, false);
                    waiting.Add(id);
                    continue;
                }
                // 修繕明け・重要部検査明け・全般検査明けは、試運転の充当と承認を車両部がするまで戻らない（この表の間は戻らないものとする）
                if (IsWait(s.OutReason) || s.OutReason == Approval) { s.OutUntil = abs + 7; continue; }
                // 修繕のあいだに重要部・全般検査の日が来ていれば、続けて入場する（Advance と同じ）
                if (s.OutReason == Repair && (s.MajorDay <= abs || s.Early is Major or Overhaul))
                {
                    EnterSim(s, abs, true);
                    Move(d, true, id, s.OutReason!);
                    continue;
                }
                if (s.OutReason is Major or Overhaul or Repair)
                {
                    back.Add((id, s.OutReason));
                    (s.OutReason, s.OutUntil) = (WaitAfter(s.OutReason), abs + 7);
                    continue;
                }
                if (s.OutReason != Trial) back.Add((id, s.OutReason ?? ""));
                justBack.Add(id); s.OutUntil = 0; s.OutReason = null;
            }

            var next = new Dictionary<string, List<string>>();
            var src = ex.Src[d];
            var shortage = new HashSet<string>(); // 差し替えではなく、車庫の同じ表の編成が足りなくて空いた運行
            var used = new HashSet<string>();
            var srcPools = new Dictionary<string, List<string>>(); // 空いたときに充てる編成の表（戻った編成の表）
            var usual = new HashSet<string>(); // 分類の違う編成が抜けるので、その運行の組成の表から充て直す運行
            var byHandNext = new HashSet<string>(); // shortByHand の、その日の分
            var pin = st.WeekPlan.GetValueOrDefault(abs); // 前に決めた表（編成 → マスの字）。なければ null
            if (pin == null) ex.PinsMissing = true;
            lap.Clear();
            var looseNext = new Dictionary<string, (List<CarPart> Parts, string Prev)>();
            foreach (var (u, l) in loose)
            {
                if (!_day.Cycle.TryGetValue(u, out var c) || c.Next.Length == 0) continue;
                if (c.Exchange || c.DepotNight && (d > 1 || swaps.ContainsKey(u) || LooseOff(l.Parts, u, moved)))
                {
                    usual.Add(c.Next);
                    srcPools[c.Next] = [];
                }
                else looseNext[c.Next] = (l.Parts, u);
            }
            foreach (var (u, sets) in runs.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
            {
                if (!_day.Cycle.TryGetValue(u, out var c) || c.Next.Length == 0 || sets.Count == 0) continue;
                srcPools[c.Next] = sets.Select(id => poolOf[id]).ToList();
                if (usual.Contains(c.Next)) continue; // 編成番号のない車両と併結していた編成も、車庫に戻す
                // 手で分類の違う運行に入れた編成は、車庫で夜を越すところで予備に戻す（路線の外や駅で夜を越すうちは、そのまま次の運行へつなぐ）
                // 今日の後運用の差し替えは、差し替える前の運行で分類が合っていれば（特発臨で車両も交換したなら、そのまま）、次の日だけ差し替えた先の輪へつなぐ
                var from = d == 1 ? SourceOf(u, moved) : u;
                if ((c.Exchange || c.DepotNight) && !(from != u && swaps.ContainsKey(u)) && sets.Any(id => OffClass(id, from) || from == u && OffClass(id, c.Next)))
                {
                    usual.Add(c.Next);
                    continue;
                }
                if (c.Exchange)
                {
                    foreach (var id in sets) lap[id] = _day.RingLength.GetValueOrDefault(u, 1);
                    continue;
                }
                if (d == 1 && c.DepotNight && !swaps.ContainsKey(u) && IsFallback(SourceOf(u, moved))) continue;
                if (d == 1 && c.DepotNight && swaps.ContainsKey(u) && tonight.GetValueOrDefault(u)?.Any(p => p.Set == null) == true) continue;
                if (c.DepotNight && sets.Any(id => MustS(sim[id], abs, _day.NightsAway(c.Next)))) continue;
                if (c.DepotNight && pin != null && sets.Any(id => pin.GetValueOrDefault(id) is Monthly or Major or Overhaul or SendRun)) continue; // 前に決めた表で、車庫の編成と入れ替えて検査に入る
                if (c.DepotNight && ShortRun(u, sets) && !loose.ContainsKey(u) && !shortByHand.Contains(u) && from == u) continue; // 両数の足りない編成は、車庫で組み直す（今日の後運用の差し替えは、次の日だけつなぐ）
                if (sets.Any(id => used.Contains(id) || sim[id].OutUntil > abs))
                {
                    if (looseNext.Remove(c.Next)) usual.Add(c.Next); // 併結の相手の編成番号のない車両だけでは走らせない
                    continue;
                }
                next[c.Next] = sets.ToList();
                src[c.Next] = ("chain", u);
                if (shortByHand.Contains(u)) byHandNext.Add(c.Next);
                used.UnionWith(sets);
            }
            foreach (var (u, l) in looseNext.Where(kv => !next.ContainsKey(kv.Key))) (next[u], src[u]) = ([], ("chain", l.Prev));
            var weekVacant = new HashSet<string>();
            foreach (var u in vacantPrev) if (_day.Cycle.GetValueOrDefault(u) is { Next.Length: > 0 } pc && !next.ContainsKey(pc.Next))
            {
                // 編成が足りなくて空いた運行は、車庫で夜を越すところで組み直す
                if (shortPrev.Contains(u) && (pc.Exchange || pc.DepotNight) && InfoOf(pc.Next).Need != null)
                {
                    srcPools.TryAdd(pc.Next, []);
                    continue;
                }
                weekVacant.Add(pc.Next);
                if (shortPrev.Contains(u)) shortage.Add(pc.Next);
            }

            // 車両部の計画（明日だけ）
            if (d == 1)
                foreach (var (u, ps) in st.Plan.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
                {
                    var parts = Parse(ps);
                    var ids = (parts ?? []).Where(p => p.Set != null).Select(p => p.Set!).ToList();
                    if (parts == null || ids.Any(id => sim[id].OutUntil > abs || !string.IsNullOrEmpty(sim[id].Early) || sim[id].SendDay > 0 && abs + _day.NightsAway(u) >= sim[id].SendDay))
                    {
                        ex.BadPlan.Add((u, ps.ToList()));
                        continue;
                    }
                    foreach (var o in next.Where(kv => kv.Value.Intersect(ids).Any()).Select(kv => kv.Key).ToList()) next.Remove(o);
                    if (next.TryGetValue(u, out var was)) used.ExceptWith(was);
                    next[u] = ids;
                    src[u] = ("plan", "");
                    byHandNext.Add(u);
                    used.UnionWith(ids);
                    looseNext.Remove(u);
                    if (parts.Any(p => p.Set == null)) looseNext[u] = (parts.Where(p => p.Set == null).ToList(), "");
                    weekVacant.Remove(u);
                }

            // 週予定の差し替え。同じ日に同じ運行へ充てた編成は、その運行の組成として足していく（2+2+2 など）。
            // 最初に充てたとき、その運行に入っていた編成は車庫に戻す
            var held = new HashSet<string>();
            var weekRuns = new Dictionary<string, List<string>>();
            var lostPart = new Dictionary<string, List<string>>(); // 差し替えで編成の一部が抜けた運行 → 抜けた編成
            foreach (var w in st.Week.Where(w => w.Day == abs).ToList())
            {
                if (!sim.TryGetValue(w.Set, out var ss))
                {
                    if (d == 1) ex.BadWeek.Add((w, "編成の表にないので"));
                    continue;
                }
                var prev = cells[w.Set][d - 1];
                string? why = null;
                if (ss.OutUntil > abs) why = "検査・修繕・休車で出せないので";
                else if (ss.SendDay > 0 && w.Unyo.Length > 0 && abs + _day.NightsAway(w.Unyo) >= ss.SendDay) why = "送り込みを予約しているので";
                else if (Blocks(prev)) why = "前の夜に車庫に戻らないので";
                else if (d == 1 && st.Plan.Values.Any(v => v.Contains(w.Set))) why = "車両部の計画を先にしたので";
                else if (w.Unyo.Length > 0)
                {
                    if (!string.IsNullOrEmpty(ss.Early)) why = "検査を早めているので";
                    else if (!choices.Contains(w.Unyo)) why = $"運行{w.Unyo} は車庫で入れ替えられないので";
                    else if (d == 1 && st.Plan.ContainsKey(w.Unyo)) why = "車両部の計画を先にしたので";
                    else if (InfoOf(w.Unyo).Need is { } need && CarsOf(weekRuns.GetValueOrDefault(w.Unyo) ?? []) + CarsOf([w.Set]) > need)
                        why = $"運行{w.Unyo} の{need}両を超えるので";
                    else if (InfoOf(w.Unyo).Comps is { Count: > 0 } cs && !(weekRuns.GetValueOrDefault(w.Unyo) ?? []).Append(w.Set).Any(id => OffClass(id, w.Unyo)) && !cs.Any(c => CanGrow((weekRuns.GetValueOrDefault(w.Unyo) ?? []).Append(w.Set).Select(id => poolOf[id]), c)))
                        why = $"運行{w.Unyo} の組成（{TableOf(w.Unyo)}）にならないので";
                }
                if (why != null)
                {
                    warnings.Add($"{dayName}: {w.Set} の差し替えは使えません（{Because(why)}）");
                    if (d == 1) ex.BadWeek.Add((w, why));
                    continue;
                }
                foreach (var o in next.Where(kv => kv.Value.Contains(w.Set)).Select(kv => kv.Key).ToList())
                {
                    next[o] = next[o].Where(id => id != w.Set).ToList();
                    if (next[o].Count == 0) { next.Remove(o); weekVacant.Add(o); }
                    else if (!weekRuns.ContainsKey(o)) (lostPart.TryGetValue(o, out var lp) ? lp : lostPart[o] = []).Add(w.Set);
                }
                used.Remove(w.Set);
                if (w.Unyo.Length == 0) { held.Add(w.Set); continue; }
                if (!weekRuns.TryGetValue(w.Unyo, out var wl))
                {
                    weekRuns[w.Unyo] = wl = [];
                    if (next.TryGetValue(w.Unyo, out var was)) used.ExceptWith(was);
                    next[w.Unyo] = wl;
                    looseNext.Remove(w.Unyo);
                    lostPart.Remove(w.Unyo);
                }
                wl.Add(w.Set);
                src[w.Unyo] = ("week", "");
                used.Add(w.Set);
                weekVacant.Remove(w.Unyo);
            }
            // 一部が抜けた運行は、残りの編成も車庫に戻して空ける（両数の足りない組成では走らせない）
            foreach (var (o, gone) in lostPart.Where(kv => next.ContainsKey(kv.Key)).OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
            {
                warnings.Add($"{dayName}: 運行{o} から {string.Join("+", gone)} を抜いたので、残りの {string.Join("+", next[o])} も車庫に戻し、運行{o} は充当車両なしです（組成の残りを充て直してください）");
                used.ExceptWith(next[o]);
                next.Remove(o);
                weekVacant.Add(o);
            }
            // 週予定で充てた運行の両数を確かめる。足りなければ、その日はまだ充てていない扱い（運行は空き、編成は車庫に残す）
            var partial = new Dictionary<string, string>();
            foreach (var (u, wl) in weekRuns.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
            {
                var ri = InfoOf(u);
                var cars = CarsOf(wl);
                var text = $"{string.Join("+", wl)}（{cars}両）";
                if (ri.Need is { } need && cars < need)
                {
                    warnings.Add($"{dayName}: 運行{u} は {text} だけで、{need}両にあと{need - cars}両足りません（残りを充てるまで、この日の運行{u} は充当車両なしです）");
                    next.Remove(u);
                    used.ExceptWith(wl);
                    held.UnionWith(wl);
                    weekVacant.Add(u);
                    foreach (var id in wl) partial[id] = u;
                    if (d == 1)
                        foreach (var w in st.Week.Where(w => w.Day == abs && w.Unyo == u))
                            ex.BadWeek.Add((w, $"運行{u} の両数が{need}両に足りないので（{text}）"));
                    continue;
                }
                var comp = string.Join("+", wl.Select(id => poolOf[id]).OrderBy(p => p, StringComparer.Ordinal));
                if (ri.Comps.Count > 0 && !ri.Comps.Contains(comp) && !wl.Any(id => OffClass(id, u)))
                    warnings.Add($"{dayName}: 運行{u} の {text} は、{TableOf(u)}の組成の表にない組み合わせです");
                else if (FormationLimit(wl.Select(id => info[id]).ToList()) is { } lim)
                    warnings.Add($"{dayName}: 運行{u}: {lim}");
            }

            // 車庫にいて、検査に入れる編成（運行に入っていない・検査から戻った日でない・検査中でない）
            bool InDepot(string id) => !used.Contains(id) && !justBack.Contains(id) && sim[id].OutUntil == 0;
            var started = new Dictionary<string, int>(); // その日に入場させた本数（表ごと。重要部・全般検査は 表#major）
            var entered = ex.Enter[d];
            // 周期を過ぎる前に必ず入場する日と、重要部・全般検査か（このあとの運行の輪をたどる。days 日先まで。なければ null）
            (int Day, bool Big)? ForcedDay(string id, int days)
            {
                var u = next.FirstOrDefault(kv => kv.Value.Contains(id)).Key;
                for (var day = abs + 1; day <= abs + days; day++)
                {
                    if (u == null) { if (MustS(sim[id], day)) return (day, BigS(sim[id], day)); continue; }
                    if (!_day.Cycle.TryGetValue(u, out var c)) return null;
                    if ((c.Exchange || c.DepotNight) && MustS(sim[id], day, c.Exchange ? 0 : _day.NightsAway(c.Next))) return (day, BigS(sim[id], day));
                    u = c.Exchange ? null : c.Next;
                }
                return null;
            }
            Dictionary<string, (int Day, bool Big)?> Forced(IEnumerable<string> ids, int days) => ids.Where(x => sim[x].OutUntil == 0).ToDictionary(x => x, x => ForcedDay(x, days));
            // その日に運行へ出せる見込みか（必ず入場する検査を入れる）
            bool Free(string x, int day, Dictionary<string, (int Day, bool Big)?> forced)
            {
                var s = sim[x];
                if (s.OutUntil > 0) return !IsWait(s.OutReason) && s.OutReason != Approval && !IsFerryState(s.OutReason) && s.OutUntil + (s.OutReason is Major or Overhaul or Repair ? TrialMargin : 0) <= day;
                return forced[x] is not { } f || day < f.Day || !f.Big && day >= f.Day + Math.Max(1, monthly?.Out ?? 1);
            }
            // 期限の前に入れてよいか: 検査から戻るまでの毎日、必ず入場する編成を除いても、同じ表の編成で運行を埋められる。
            // 重要部・全般検査は長く抜けるので、期限まで7日を超えるうちは、予備が2本以上ある表では1本残す
            bool HasSpare(string id, bool big, bool reserve = true)
            {
                var days = Math.Max(1, (big ? _day.Inspect.GetValueOrDefault(sim[id].MajorKind) ?? majorRule : monthly ?? majorRule).Out) + (big ? Math.Min(1, sendCap) : 0);
                var mates = order.Where(x => x != id && poolOf[x] == poolOf[id]).ToList();
                var need = runs.Values.Sum(v => v.Count(x => poolOf[x] == poolOf[id]));
                if (reserve && big && sim[id].MajorDay > abs + 7 && mates.Count + 1 - need >= 2) need++;
                var forced = Forced(mates, days - 1);
                return Enumerable.Range(abs, days).All(day => mates.Count(x => Free(x, day, forced)) >= need);
            }
            // 月検査の期限で入場する編成は、重要部・全般検査の日も近ければまとめて済ませる。予備が足りなければ月検査だけにする
            bool AsBig(string id) => sim[id].SendDay > 0 && abs >= sim[id].SendDay || BigS(sim[id], abs) && (monthly == null || sim[id].Early is Major or Overhaul || sim[id].MajorDay <= abs + _day.LongestAway || HasSpare(id, true));
            void Enter(string id, bool big)
            {
                if (!EnterSim(sim[id], abs, big)) return;
                entered.Add((id, big));
                Move(d, true, id, sim[id].OutReason!);
                var key = sim[id].OutReason == Monthly ? poolOf[id] : poolOf[id] + "#major";
                started[key] = started.GetValueOrDefault(key) + 1;
            }
            bool PinBig(string id) => sim[id].SendDay > 0 ? abs >= sim[id].SendDay : pin!.GetValueOrDefault(id) is Major or Overhaul or SendRun && sim[id].MajorDay <= abs + PullAhead || BigS(sim[id], abs) && (sim[id].Early is Major or Overhaul || sim[id].MajorDay <= abs); // 期限の来た検査・早めた検査は、決めた表が月検査でも先にする
            // 検査の周期を過ぎたものは入場（修繕などから戻った日でも）。前に決めた表で、その日に検査に入る編成も入場
            foreach (var id in order.Where(id => !used.Contains(id) && sim[id].OutUntil == 0 && MustS(sim[id], abs)).ToList())
                Enter(id, pin != null && pin.GetValueOrDefault(id) is Monthly or Major or Overhaul or SendRun ? PinBig(id) : AsBig(id));
            if (pin != null)
                foreach (var id in order.Where(id => InDepot(id) && pin.GetValueOrDefault(id) is Monthly or Major or Overhaul or SendRun).ToList())
                    if (HasSpare(id, PinBig(id), reserve: false)) Enter(id, PinBig(id)); // 決めたあとに使える編成が減っていれば、入れずに決め直す

            // 車庫へ戻る日までに周期を過ぎる編成 id を、同じ夜に車庫にいた同じ表の編成と入れ替える。
            // 相手の運行なら周期を過ぎる前に戻れて、相手の編成も awayDays のあいだに周期を過ぎないときだけ。返すのは、代わりに出す編成
            string? SwapInDepot(string id, string pool, int awayDays)
            {
                foreach (var v in next.Keys.Where(v => src[v] is ("chain", var from) && _day.Cycle[from].DepotNight)
                    .OrderBy(v => _day.NightsAway(v)).ThenBy(v => v, Gokko.Common.Unyo.Comparer).ToList())
                {
                    if (MustS(sim[id], abs, _day.NightsAway(v))) return null; // ここから先は、もっと長く戻らない運行だけ
                    var i = next[v].FindIndex(x => poolOf[x] == pool && !MustS(sim[x], abs, awayDays));
                    if (i < 0) continue;
                    var other = next[v][i];
                    next[v][i] = id;
                    src[v] = ("depot", "");
                    return other;
                }
                return null;
            }

            // 空いた輪の運行を、戻った編成と同じ表の車庫の編成（前に決めた表でその運行に入っていたもの、なければ走行キロの少ないもの）で埋める
            // 出せる編成が限られるので、車庫へ戻るまでの日数が長い運行から先に決める
            // 送り込みを予約した編成は、予約の日までに車庫へ戻らない運行には出さない（ほかに編成がなくても出さない）
            bool Usable(string id, int away) => !used.Contains(id) && sim[id].OutUntil == 0 && !held.Contains(id) && !(sim[id].SendDay > 0 && abs + away >= sim[id].SendDay);
            bool CanFill(IEnumerable<string> pools, int away, bool inTime = false) => pools.GroupBy(p => p)
                .All(g => order.Count(id => poolOf[id] == g.Key && Usable(id, away) && !(inTime && MustS(sim[id], abs, away))) >= g.Count());
            void FillRun(string u, List<string> pools)
            {
                var got = new List<string>();
                var away = _day.NightsAway(u);
                foreach (var pool in pools)
                {
                    var pick = pin == null ? null : order.FirstOrDefault(id => pin.GetValueOrDefault(id) == u && poolOf[id] == pool && Usable(id, away) && !MustS(sim[id], abs, away));
                    // 次に車庫へ戻る日までに検査の周期を過ぎる編成は、ほかに出せる編成がないときだけ使う
                    pick ??= order.Where(id => poolOf[id] == pool && Usable(id, away)).OrderBy(id => MustS(sim[id], abs, away))
                        // どれも戻るまでに周期を過ぎるなら、期限に余裕のある編成から（過ぎる日数を小さくする）
                        .ThenByDescending(id => MustS(sim[id], abs, away) && monthly != null ? Math.Min(sim[id].MonthlyDay + monthly.Period, sim[id].MajorDay) : 0).ThenBy(id => Peek(id).Km + (DueS(id, sim[id], abs) ? 1e9 : 0)).FirstOrDefault();
                    if (pick == null) continue;
                    used.Add(pick);
                    if (MustS(sim[pick], abs, away) && SwapInDepot(pick, pool, away) is { } other) pick = other;
                    got.Add(pick);
                }
                if (got.Count > 0) { next[u] = got; src[u] = ("depot", ""); }
                if (got.Count < pools.Count) { weekVacant.Add(u); shortage.Add(u); }
            }
            var rebuild = new List<string>(); // 同じ表の編成では埋まらない運行。ほかの運行を埋めたあと、組成の表から組み直す
            foreach (var u in ringUnyos.Where(u => !next.ContainsKey(u) && !weekVacant.Contains(u)).OrderByDescending(u => _day.NightsAway(u)).ToList())
            {
                if (!srcPools.TryGetValue(u, out var need)) { weekVacant.Add(u); shortage.Add(u); continue; }
                var cars = InfoOf(u).Need;
                if (usual.Contains(u))
                {
                    // 組成の表の上から順に、車庫の編成で組めるもの
                    var comps = Comps(_tables, TableOf(u)).Where(x => x.All(_tables.Sets.ContainsKey)).ToList();
                    need = comps.FirstOrDefault(x => CanFill(x, _day.NightsAway(u))) ?? comps.FirstOrDefault() ?? need;
                }
                // 前に決めた表の編成で両数が揃うなら、その組成にする
                else if (pin != null && cars != null && order.Where(id => pin.GetValueOrDefault(id) == u && Usable(id, _day.NightsAway(u))).ToList() is var pinned && CarsOf(pinned) == cars
                    && InfoOf(u).Comps.Contains(string.Join("+", pinned.Select(id => poolOf[id]).OrderBy(p => p, StringComparer.Ordinal))))
                    need = pinned.Select(id => poolOf[id]).ToList();
                if (cars != null && (need.Sum(p => PartCars(_tables, p)) < cars || !CanFill(need, _day.NightsAway(u)))) rebuild.Add(u);
                else FillRun(u, need);
            }
            foreach (var u in rebuild)
            {
                var away = _day.NightsAway(u);
                var comps = Comps(_tables, TableOf(u), usualFirst: true).Where(x => x.All(_tables.Sets.ContainsKey)).ToList();
                if (comps.FirstOrDefault(x => CanFill(x, away, inTime: true)) is { } comp) FillRun(u, comp);
                else { weekVacant.Add(u); shortage.Add(u); } // 一部の編成だけでは走らせない
            }

            // 重要部・全般検査は長く抜けるので、期限まで待つと、同じ表の編成の検査が重なって運行を埋められなくなることがある。
            // 期限から逆に並べて、予備の本数に1本の余裕を残した本数ずつ順に入れるなら、もう1本目を始めるときか
            bool Crowded(string pool)
            {
                var sets = order.Where(id => poolOf[id] == pool).ToList();
                var cap = Math.Max(1, sets.Count - runs.Values.Sum(v => v.Count(x => poolOf[x] == pool)) - 1);
                if (sets.Count(id => sim[id].OutReason is Major or Overhaul || IsWait(sim[id].OutReason) || IsFerryState(sim[id].OutReason) || sim[id].OutReason == Approval) >= cap) return false;
                var lanes = Enumerable.Repeat(int.MaxValue, cap).ToArray(); // 枠ごとの、次の検査が始まる日
                foreach (var id in sets.Where(id => sim[id].OutUntil == 0).OrderByDescending(id => sim[id].MajorDay))
                {
                    var lane = Array.IndexOf(lanes, lanes.Max());
                    var days = (_day.Inspect.GetValueOrDefault(sim[id].MajorKind) ?? majorRule).Out + TrialMargin;
                    lanes[lane] = Math.Min(sim[id].MajorDay, lanes[lane] - days);
                }
                return lanes.Min() <= abs + _day.LongestAway;
            }
            // 期限まで待つと、ほかの編成の検査と重なって運行を埋められなくなる月検査を、先に済ませる（表ごとに1日1本）
            void PullMonthly(string pool)
            {
                if (monthly == null || started.GetValueOrDefault(pool) >= 1) return;
                var sets = order.Where(id => poolOf[id] == pool).ToList();
                var need = runs.Values.Sum(v => v.Count(x => poolOf[x] == pool));
                if (sets.Count <= need) return;
                var forced = Forced(sets, PullMonthlyAhead);
                var clash = forced.Where(kv => kv.Value is { Big: false } f && sets.Count(x => Free(x, f.Day, forced)) < need).Select(kv => kv.Value!.Value.Day).ToHashSet();
                if (clash.Count == 0) return;
                foreach (var (id, u, spare) in Tonight(pool).Where(x => forced.GetValueOrDefault(x.Id) is { Big: false } f && clash.Contains(f.Day)).OrderBy(x => forced[x.Id]!.Value.Day).ThenBy(x => x.Id, StringComparer.Ordinal).ToList())
                    if (HasSpare(id, false)) { Swap(id, u, spare); Enter(id, false); return; }
            }
            // 前の夜を車庫で越した、その表の編成（運行に入る編成は、車庫に余っている編成と入れ替えられるものだけ）
            List<(string Id, string? Unyo, string? Spare)> Tonight(string pool)
            {
                var spares = order.Where(id => poolOf[id] == pool && InDepot(id) && !held.Contains(id)).OrderBy(id => Peek(id).Km).ToList();
                var on = next.Where(kv => src[kv.Key] is ("chain", var from) && _day.Cycle[from].DepotNight)
                    .SelectMany(kv => kv.Value.Where(id => poolOf[id] == pool).Select(id => (Id: id, Unyo: (string?)kv.Key, Spare: spares.FirstOrDefault(x => !MustS(sim[x], abs, _day.NightsAway(kv.Key))))));
                return spares.Select(id => (Id: id, Unyo: (string?)null, Spare: (string?)null)).Concat(on.Where(x => x.Spare != null)).ToList();
            }
            void Swap(string id, string? u, string? spare)
            {
                if (u == null || spare == null) return;
                next[u][next[u].IndexOf(id)] = spare;
                src[u] = ("depot", "");
                used.Remove(id);
                used.Add(spare);
            }
            // 車庫で夜を越した編成のうち、期限のいちばん近い1本を重要部・全般検査に入れる。運行に入る編成なら、車庫に余っている編成と入れ替える
            void PullMajor(string pool)
            {
                if (started.GetValueOrDefault(pool + "#major") >= 1) return;
                foreach (var (id, u, spare) in Tonight(pool).Where(x => sim[x.Id].SendDay == 0 && sim[x.Id].MajorDay <= abs + PullAhead).OrderBy(x => sim[x.Id].MajorDay).ThenBy(x => x.Id, StringComparer.Ordinal).ToList())
                    if (HasSpare(id, true, reserve: false)) { Swap(id, u, spare); Enter(id, true); return; }
            }

            // 車庫に残った編成で、検査の日が来ているものも入場（表ごとに1日の上限まで）。前に決めた表がある日は、その表にないものは入れない（表は、編成の表ごとに決め直すことがある）
            var open = _tables.Sets.Keys.Where(pool => pin == null || !order.Any(id => poolOf[id] == pool && pin.ContainsKey(id))).ToHashSet();
            if (open.Count > 0)
            {
                foreach (var pool in open)
                {
                    PullMonthly(pool);
                    if (Crowded(pool)) PullMajor(pool);
                }
                var skipped = new HashSet<string>();
                foreach (var id in order.Where(id => open.Contains(poolOf[id]) && InDepot(id) && DueS(id, sim[id], abs) && BigS(sim[id], abs)).OrderBy(id => sim[id].MajorDay).ToList())
                {
                    if (started.GetValueOrDefault(poolOf[id] + "#major") >= 1 || !HasSpare(id, true)) { skipped.Add(id); continue; }
                    Enter(id, true);
                }
                foreach (var id in order.Where(id => open.Contains(poolOf[id]) && InDepot(id) && (!skipped.Contains(id) || MonthlyDueS(id, sim[id], abs)) && DueS(id, sim[id], abs)).OrderBy(id => sim[id].MonthlyDay).ToList())
                {
                    var limit = Math.Max(1, (int)Math.Ceiling(_tables.Sets[poolOf[id]].Count / 6.0));
                    if (started.GetValueOrDefault(poolOf[id]) >= limit || !HasSpare(id, false)) continue;
                    Enter(id, false);
                }
                // 検査の日が来ていない編成が車庫に余っていれば、車庫で夜を越した運行の、検査の日が来ている編成と入れ替えて入場させる（表ごとに1日1本）。
                // 期限の近い編成が重なって、運行に出す編成が足りなくなるのを防ぐ
                foreach (var pool in open)
                {
                    var spares = order.Where(id => poolOf[id] == pool && InDepot(id) && !held.Contains(id) && !DueS(id, sim[id], abs)).OrderBy(id => Peek(id).Km).ToList();
                    if (spares.Count == 0) continue;
                    var due = next.Where(kv => src[kv.Key] is ("chain", var from) && _day.Cycle[from].DepotNight)
                        .SelectMany(kv => kv.Value.Where(id => poolOf[id] == pool && DueS(id, sim[id], abs)).Select(id => (Unyo: kv.Key, Set: id)))
                        .OrderBy(x => Math.Min(sim[x.Set].MajorDay, monthly == null ? int.MaxValue : sim[x.Set].MonthlyDay + monthly.Period)).ThenBy(x => x.Set, StringComparer.Ordinal);
                    foreach (var (u, id) in due)
                    {
                        var big = BigS(sim[id], abs) && started.GetValueOrDefault(pool + "#major") == 0 && HasSpare(id, true);
                        if (!big && !(MonthlyDueS(id, sim[id], abs) && HasSpare(id, false))) continue;
                        if (spares.FirstOrDefault(x => !MustS(sim[x], abs, _day.NightsAway(u))) is not { } spare) continue;
                        next[u][next[u].IndexOf(id)] = spare;
                        src[u] = ("depot", "");
                        used.Remove(id);
                        used.Add(spare);
                        Enter(id, big);
                        break;
                    }
                }
            }

            // 出場する編成のうち、その日に試運転をするもの
            var trialSets = TrialSets(waiting, trialUnyos.Where(t => !st.Bookings.Values.Any(b => b.Dropped.Length == 0 && b.Day == abs && b.Unyo == t)).ToList());
            foreach (var id in waiting.Where(trialSets.Contains)) sim[id].TrialRun = true;
            foreach (var (id, work) in back) Move(d, false, id, work, trialSets.Contains(id));

            foreach (var u in weekVacant.OrderBy(u => u, Gokko.Common.Unyo.Comparer).Where(u => !next.ContainsKey(u) && !weekRuns.ContainsKey(u) && !lostPart.ContainsKey(u)))
                warnings.Add(shortage.Contains(u) ? $"{dayName}: 運行{u} は、車庫に同じ表の編成が足りません。その日は代わりの組成で埋めます" : $"{dayName}: 運行{u} に充てる編成がありません（充当車両なし）");
            foreach (var g in next.SelectMany(kv => kv.Value).GroupBy(id => id).Where(g => g.Count() > 1))
                warnings.Add($"{dayName}: {g.Key} を2つの運行に入れています");

            runs = next;
            shortByHand = byHandNext;
            looseOn[d] = loose = looseNext;
            ex.Runs[d] = next;
            vacantPrev = weekVacant.Where(u => !next.ContainsKey(u)).ToHashSet();
            shortPrev = shortage.Where(vacantPrev.Contains).ToHashSet();
            Snapshot(d, runs, NightOutside, partial: partial);
        }

        // 前に決めた表（ピン）と変わったマスは、注意に出す（修繕・今日の差し替えなどで、そのとおりにできなくなった所）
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
                var reason = cell.Out ? (cell.Text is Repair or Trial or Approval || IsWait(cell.Text) || IsFerryState(cell.Text) || cell.Text.Contains(Trial) ? $"{cell.Text}のため" : $"{cell.Text}に入るため")
                    : was is Monthly or Major or Overhaul or Repair or Rest or Trial or Approval || IsWait(was) || IsFerryState(was) ? "検査・修繕・休車の予定が変わったため"
                    : !string.IsNullOrEmpty(Peek(id).Early) ? "検査を早めたため" : "";
                warnings.Add($"{DateText(st.Day + d)}: {id} の予定が {(was.Length == 0 ? SpareText : was)} から {(now.Length == 0 ? SpareText : now)} に変わりました" + (reason.Length > 0 ? $"（{reason}）" : ""));
            }
        }

        // 変えてよいマス: 前の日のマスが下線でなく、検査・修繕中でもない（今のマスも検査・修繕中でない）
        var rows = new List<WeekRow>();
        foreach (var id in order)
        {
            var row = cells[id];
            for (var d = 1; d <= 6; d++)
                row[d] = row[d] with { Editable = !row[d].Out && !Blocks(row[d - 1]) };
            var only = _tables.SetTables.GetValueOrDefault(id);
            // 組成の表が読めない運行（表にない分類）は、今までどおり、同じ表の編成が入っている運行だけ
            bool Fits(string u) => (only == null || only.Contains(TableOf(u)))
                && (InfoOf(u).Pools is { Count: > 0 } ps ? ps.Contains(poolOf[id]) : poolsOn.GetValueOrDefault(u)?.Contains(poolOf[id]) == true);
            // 分類の違う運行（特急と一般の相互の充当など）も、両数を超えなければ手で充てられる
            var cross = choices.Where(u => !Fits(u) && OffClass(id, u) && (InfoOf(u).Need is not { } n || info[id].Cars <= n)).ToList();
            rows.Add(new WeekRow(id, poolOf[id], info[id].Model, info[id].Cars, row, choices.Where(u => Fits(u) || cross.Contains(u)).ToList(), cross));
        }
        var unyos = ringUnyos.Concat(cells.Values.SelectMany(c => c).Select(c => c.Unyo).Where(u => u.Length > 0)).Distinct()
            .OrderBy(u => u, Gokko.Common.Unyo.Comparer).Select(u => new WeekUnyo(u, TableOf(u), InfoOf(u).Need, choices.Contains(u), InfoOf(u).Comps,
                looseOn.Select(l => l.TryGetValue(u, out var x) ? new WeekLoose(string.Join("+", x.Parts.Select(p => p.Model)), x.Parts.Sum(p => p.Cars)) : new WeekLoose("", 0)).ToList())).ToList();
        return new WeekView(Enumerable.Range(0, 7).Select(d => DateText(st.Day + d)).ToList(), rows, warnings, choices, unyos, moves);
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
            if (day is < 1 or > 6) return "変えられるのは、明日から6日後までです";
            var id = AllSets().FirstOrDefault(p => string.Equals(p.Set, set?.Trim(), StringComparison.OrdinalIgnoreCase))?.Set;
            if (id == null) return $"「{set}」は編成の表にない編成番号です";
            var abs = st.Day + day;
            var date = DateText(abs);
            var label = $"{date}（{abs}日目）";
            var existing = st.Week.FirstOrDefault(w => w.Day == abs && w.Set == id);
            if (remove)
            {
                if (existing == null) return $"{id} の{date}の差し替えはありません";
                st.Week.Remove(existing);
                Note($"{label}: {id} の週予定の差し替えを取り消し", abs);
                st.WeekPlan.GetValueOrDefault(abs)?.Remove(id); // この編成のその日のピンは、差し替えで決め直す
                WritePins();
                return null;
            }
            var view = BuildWeek();
            var cell = view.Rows.First(r => r.Set == id).Cells[day];
            if (!cell.Editable) return $"{id} の{date}は変えられません（検査・修繕・休車中か、前の夜が停泊の運行です）";
            var u = "";
            if (!string.IsNullOrWhiteSpace(unyo))
            {
                if (Gokko.Common.Unyo.Normalize(unyo) is not { } n) return "運行番号を入れてください";
                if (!view.Choices.Contains(n)) return $"運行{n} は選べません（前の日の運行が交換点か車庫で夜を越す、輪の運行だけです）";
                if (view.Rows.First(r => r.Set == id) is var row && !row.Choices.Contains(n)) return $"運行{n} には充てられません（{id}と同じ表（{row.Pool}）の編成が入る運行だけです）";
                var others = st.Week.Where(w => w.Day == abs && w.Set != id && w.Unyo == n).Select(w => w.Set).ToList();
                var carsOf = view.Rows.ToDictionary(r => r.Set, r => r.Cars);
                var have = others.Sum(o => carsOf.GetValueOrDefault(o));
                var need = view.Unyos.FirstOrDefault(x => x.Unyo == n)?.Need;
                if (others.Count > 0 && need == null)
                    return $"運行{n} には{string.Join("+", others)}を充てています";
                if (have + carsOf[id] > need)
                    return others.Count > 0
                        ? $"運行{n} は{need}両です。もう{string.Join("+", others)}（{have}両）を充てているので、{id}（{carsOf[id]}両）は入りません"
                        : $"運行{n} は{need}両なので、{id}（{carsOf[id]}両）は入りません";
                var poolOfSet = view.Rows.ToDictionary(r => r.Set, r => r.Pool);
                if (view.Unyos.FirstOrDefault(x => x.Unyo == n)?.Comps is { Count: > 0 } comps
                    && !others.Append(id).Any(o => OffClass(o, n))
                    && !comps.Any(c => CanGrow(others.Append(id).Select(o => poolOfSet[o]), c)))
                    return $"運行{n} の組成（{string.Join("・", comps)}）にならないので、{id}（{poolOfSet[id]}）は充てられません" + (others.Count > 0 ? $"（もう{string.Join("+", others)}を充てています）" : "");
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

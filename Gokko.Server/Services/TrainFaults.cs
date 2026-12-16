using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 人の運転士の列車に起こす空調装置故障。運転士がモニターで気づき、無線で司令に報告し、司令が特発臨で車両を交換し、車両部が修繕する。
/// 故障は編成番号と編成の中の何両目かに付く（列番には付けない）。だから特発臨で車両を替えた列車には出なくなり、乗り継いだ人にはそのまま出る。
/// 記録は CarMonitors の Data（Data/CarMonitor.json）。ロックも CarMonitors のものを使う。
/// </summary>
public sealed class TrainFaults(
    CarMonitors monitors,
    CarAssign cars,
    PlayerRegistry players,
    CentralControl central,
    GameClock clock,
    CrewRoster crew,
    IncidentManager incidents,
    ILogger<TrainFaults> log) : BackgroundService
{
    public const string Kind = "空調装置故障";
    public static readonly TimeSpan ResetTime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FailedAbsent = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PlainAbsent = TimeSpan.FromMinutes(5);

    /// <summary>原因の既定（名前・重み・修繕日数）。日数は設定で変えられる。</summary>
    public static readonly (string Name, int Weight, int Days)[] Causes =
    [
        ("制御器の一時的な不具合", 50, 0), ("送風機の故障", 25, 1), ("冷媒漏れ", 18, 2), ("圧縮機の故障", 7, 4)
    ];

    private readonly Random _rng = new();
    private long _lastEval;

    // ---- 設定 ----

    public int DaysOf(string cause)
    {
        lock (monitors.Lock) return DaysOfLocked(cause);
    }

    private int DaysOfLocked(string cause) =>
        monitors.Data.RepairDays.TryGetValue(cause, out var d) ? Math.Clamp(d, 0, 60) : Causes.FirstOrDefault(c => c.Name == cause).Days;

    /// <summary>設定の変更。戻り値は断った訳（よければ null）。</summary>
    public string? Configure(bool? enabled, double? everyDays, Dictionary<string, int>? days)
    {
        lock (monitors.Lock)
        {
            if (everyDays is { } e && (double.IsNaN(e) || e < 1 || e > 30)) return "何日に1回かは 1〜30 で指定してください";
            if (days != null)
                foreach (var (name, d) in days)
                {
                    if (!Causes.Any(c => c.Name == name)) return $"原因「{name}」はありません";
                    if (d < 0 || d > 60) return "修繕日数は 0〜60 で指定してください";
                }

            var data = monitors.Data;
            if (enabled is { } en && en != data.RandomEnabled)
            {
                data.RandomEnabled = en;
                data.LotteryDay = 0; // 入れ直したら、その日のくじを引き直す
                incidents.Note($"{Kind}: ランダムを{(en ? "開始" : "停止")}");
            }

            if (everyDays is { } ed) data.EveryDays = ed;
            if (days != null) foreach (var (name, d) in days) data.RepairDays[name] = d;
            monitors.Save();
            return null;
        }
    }

    // ---- 起こす ----

    /// <summary>故障を起こす。号車・原因は省けばくじ。戻り値 true なら起きた（false なら error に訳）。</summary>
    public bool TryTrigger(string train, int? car, string? cause, string by, out string error)
    {
        error = "";
        var key = RailData.NormalizeTrain(train);
        if (!players.Snapshot().Any(p => CarMonitors.IsHumanDriver(p) && RailData.NormalizeTrain(p.TrainNumber) == key))
        { error = $"{key} は、人の運転士が運転中の列車ではありません"; return false; }
        if (monitors.LayoutOf(key) is not { } layout)
        { error = $"{key} の号車の並びがまだ分かりません（少し待ってください）"; return false; }
        var numbered = layout.Slots.Select((s, i) => (s, car: i + 1)).Where(x => x.s.Set != null).ToList();
        if (numbered.Count == 0) { error = $"{key} には編成番号のある車両がありません"; return false; }
        HashSet<string> broken; // 故障の残っている編成（修繕へ回したものも、その日のうちは残る）には重ねて起こさない
        lock (monitors.Lock) broken = monitors.Data.Faults.Select(f => f.Set).ToHashSet();
        numbered.RemoveAll(x => broken.Contains(x.s.Set!));
        if (numbered.Count == 0) { error = $"{key} の編成には、もう故障が起きています"; return false; }
        (CarMonitors.Slot s, int car) pick;
        if (car is { } c)
        {
            if (numbered.FirstOrDefault(x => x.car == c) is not { s: not null } found) { error = $"{c}号車には起こせません（編成番号がないか、その編成でもう故障が起きています）"; return false; }
            pick = found;
        }
        else pick = numbered[_rng.Next(numbered.Count)];

        lock (monitors.Lock)
        {
            var data = monitors.Data;
            if (data.Faults.Any(f => !f.Repaired)) { error = "まだ修繕へ回していない故障が残っています"; return false; }
            if (cause is { Length: > 0 } && !Causes.Any(x => x.Name == cause)) { error = $"原因「{cause}」はありません"; return false; }
            cause = cause is { Length: > 0 } ? cause : PickCause();
            var f = new FaultRec
            {
                Id = data.NextFaultId++, Train = key, Unyo = layout.Unyo ?? "", Set = pick.s.Set!, Index = pick.s.Index, Car = pick.car,
                Cause = cause, Days = DaysOfLocked(cause), Stage = FaultStage.Active, StartedGameTime = "", AbsentSinceUtc = null
            };
            f.StartedGameTime = clock.NowText ?? "";
            data.Faults.Add(f);
            monitors.Save();
            incidents.Note($"{Kind}: {key}（{f.Set} {f.Car}号車）（{by}）");
            return true;
        }
    }

    private string PickCause()
    {
        var total = Causes.Sum(c => c.Weight);
        var x = _rng.Next(total);
        foreach (var c in Causes) { x -= c.Weight; if (x < 0) return c.Name; }
        return Causes[0].Name;
    }

    /// <summary>今すぐ抽選: 条件を満たす列車から1本を選んで起こす（確率は掛けない。司令員の出勤と予備の条件は見ない）。</summary>
    public bool LotteryNow(out string error)
    {
        error = "";
        var trains = Candidates();
        if (trains.Count == 0) { error = "故障を起こせる列車がいません"; return false; }
        return TryTrigger(trains[_rng.Next(trains.Count)], null, null, "抽選", out error);
    }

    /// <summary>起こせる列車（人が運転中で編成番号のある車両がある）。</summary>
    public List<(string Train, string? Unyo, List<(int Car, string Set)> Cars)> Trains() =>
        monitors.HumanLayouts().Select(l => (l.Train, l.Unyo, l.Slots.Select((s, i) => (Car: i + 1, Set: s.Set)).Where(x => x.Set != null).Select(x => (x.Car, x.Set!)).ToList()))
            .Where(x => x.Item3.Count > 0).OrderBy(x => x.Train, StringComparer.Ordinal).ToList();

    private List<string> Candidates() => Trains().Select(t => t.Train).ToList();

    // ---- リセット ----

    /// <summary>リセット（その列車の運転士・車掌だけ）。戻り値は、空なら成功、ほかは断った訳。</summary>
    public string Reset(string connectionId, long id)
    {
        if (monitors.TrainOf(connectionId) is not { } who) return "列車に乗っていません";
        if (!who.Crew) return "乗務員だけが操作できます";
        var layout = monitors.LayoutOf(who.Train);
        lock (monitors.Lock)
        {
            var f = monitors.Data.Faults.FirstOrDefault(x => x.Id == id);
            if (f == null || layout == null || !layout.Slots.Any(s => s.Set == f.Set && s.Index == f.Index)) return "その故障はありません";
            if (f.Repaired) return "この故障は修繕へ回しました";
            if (f.Stage == FaultStage.Resetting) return "リセット中です";
            f.Stage = FaultStage.Resetting;
            f.ResetAtUtc = DateTime.UtcNow + ResetTime;
            monitors.Save();
            return "";
        }
    }

    // ---- 修繕へ ----

    /// <summary>修繕へ回す（司令用管理画面の［修繕へ］）。日数0の故障は1日として扱う。</summary>
    public string? Repair(long id)
    {
        lock (monitors.Lock)
        {
            var f = monitors.Data.Faults.FirstOrDefault(x => x.Id == id);
            if (f == null) return "その故障はありません";
            if (f.Repaired) return "もう修繕へ回しています";
            SendRepair(f, forceDay: true);
            return null;
        }
    }

    /// <summary>取り消す（修繕へは回さずに消す）。</summary>
    public string? Clear(long id)
    {
        lock (monitors.Lock)
        {
            var f = monitors.Data.Faults.FirstOrDefault(x => x.Id == id);
            if (f == null) return "その故障はありません";
            monitors.Data.Faults.Remove(f);
            monitors.Save();
            incidents.Note($"{Kind}: {f.Set} {f.Car}号車を消した");
            return null;
        }
    }

    // _lock（monitors.Lock）の中で呼ぶ。CarAssign のロックを取る（CarAssign からこちらのロックは取らないので入れ子にしてよい）
    private void SendRepair(FaultRec f, bool forceDay = false)
    {
        var days = DaysOfLocked(f.Cause);
        if (days == 0 && forceDay) days = 1;
        f.Repaired = true;
        f.Days = days;
        if (days > 0)
        {
            var err = cars.SetRepair(f.Set, days, $"{Kind} {f.Cause}");
            incidents.Note(err == null ? $"{Kind}: {f.Set} {f.Car}号車（{f.Cause}）を修繕へ（{days}日）" : $"{Kind}: {f.Set} を修繕へ回せませんでした（{err}）");
        }
        else
        {
            monitors.Data.Faults.Remove(f);
            incidents.Note($"{Kind}: {f.Set} {f.Car}号車（{f.Cause}）は、修繕が要らないので消した");
        }

        monitors.Save();
    }

    // ---- 外から見る ----

    /// <summary>車両部の画面に出すもの（復帰せず、または修繕へ回したもの。原因と日数は、修繕へ回してから）。</summary>
    public List<(string Unyo, string Set, int Car, string Cause, int? Days)> SharyoRows()
    {
        lock (monitors.Lock)
            return monitors.Data.Faults.Where(f => f.Stage == FaultStage.Failed || f.Repaired).OrderBy(f => f.Id)
                .Select(f => (f.Unyo, f.Set, f.Car, f.Repaired ? f.Cause : "", f.Repaired ? f.Days : (int?)null)).ToList();
    }

    /// <summary>司令用管理画面に出す故障の一覧。</summary>
    public List<FaultRec> List()
    {
        lock (monitors.Lock)
            return monitors.Data.Faults.Select(f => new FaultRec
            {
                Id = f.Id, Train = f.Train, Unyo = f.Unyo, Set = f.Set, Index = f.Index, Car = f.Car, Cause = f.Cause, Days = f.Days,
                Stage = f.Stage, StartedGameTime = f.StartedGameTime, Repaired = f.Repaired
            }).ToList();
    }

    // ---- 1秒ごと ----

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { Step(); }
            catch (Exception ex) { log.LogError(ex, "空調装置故障の処理でエラー"); }
        }
    }

    private void Step()
    {
        var day = cars.CurrentDay();
        var running = monitors.HumanLayouts().SelectMany(l => l.Slots.Where(s => s.Set != null)).Select(s => (s.Set!, s.Index)).ToHashSet();
        var now = DateTime.UtcNow;
        bool newDay;
        lock (monitors.Lock)
        {
            var data = monitors.Data;
            newDay = data.LastDay != 0 && data.LastDay != day;
            if (newDay)
            {
                // d: 日が変わった。修繕へ回していないものは回し、故障は消す（その日すでに充てられている運行はそのまま）
                if (data.Faults.Count > 0) incidents.Note($"{Kind}: 日が変わったので故障を消した");
                foreach (var f in data.Faults.ToList())
                {
                    if (!f.Repaired) SendRepair(f);
                    data.Faults.Remove(f);
                }
            }

            if (data.LastDay != day) { data.LastDay = day; monitors.Save(); }

            foreach (var f in data.Faults.ToList())
            {
                if (f.Stage == FaultStage.Resetting && f.ResetAtUtc is { } at && at <= now)
                {
                    f.ResetAtUtc = null;
                    if (!f.Repaired && DaysOfLocked(f.Cause) == 0)
                    {
                        data.Faults.Remove(f);
                        incidents.Note($"{Kind}: {f.Set} {f.Car}号車はリセットで復帰した");
                    }
                    else
                    {
                        f.Stage = FaultStage.Failed;
                        incidents.Note($"{Kind}: {f.Set} {f.Car}号車はリセットしても復帰しなかった");
                    }

                    monitors.Save();
                    continue;
                }

                if (f.Repaired) continue;
                if (running.Contains((f.Set, f.Index))) { f.AbsentSinceUtc = null; continue; }
                f.AbsentSinceUtc ??= now;
                var limit = f.Stage == FaultStage.Failed ? FailedAbsent : PlainAbsent; // b: Failed ののち2分、c: 何もしないまま5分
                if (now - f.AbsentSinceUtc >= limit) SendRepair(f);
            }
        }

        if (newDay) monitors.OnNewDay();
        Lottery(day);
    }

    // ---- ランダム ----

    private void Lottery(int day)
    {
        MonitorData data = monitors.Data;
        bool enabled;
        lock (monitors.Lock) enabled = data.RandomEnabled;
        if (!enabled) { _lastEval = 0; return; }
        var nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastEval != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_lastEval, nowTs) < TimeSpan.FromSeconds(5)) return;
        var minutes = _lastEval == 0 ? 0 : Math.Min(1.0, System.Diagnostics.Stopwatch.GetElapsedTime(_lastEval, nowTs).TotalMinutes);
        _lastEval = nowTs;

        lock (monitors.Lock)
        {
            if (data.LotteryDay != day)
            {
                data.LotteryDay = day;
                data.LotteryToday = _rng.NextDouble() < 1.0 / Math.Max(1, data.EveryDays);
                data.LotteryTargetMinutes = 10 + _rng.NextDouble() * 50;
                data.LotteryAccumMinutes = 0;
                data.LotteryDone = false;
                monitors.Save();
            }

            if (!data.LotteryToday || data.LotteryDone) return;
        }

        if (!central.DiaMode || !crew.DispatcherOnDuty()) return;
        var ready = EligibleCars();
        if (ready.Count == 0) return;
        bool reached;
        lock (monitors.Lock)
        {
            data.LotteryAccumMinutes += minutes;
            reached = data.LotteryAccumMinutes >= data.LotteryTargetMinutes;
        }

        if (!reached) return;
        var (train, car) = ready[_rng.Next(ready.Count)];
        if (TryTrigger(train, car, null, "ランダム", out _))
            lock (monitors.Lock) { data.LotteryDone = true; monitors.Save(); }
    }

    /// <summary>くじの条件を満たす車両（列車と号車）: 人の運転士の列車・編成番号あり・同じ分類で車庫にいて使える編成が1つ以上ある。</summary>
    private List<(string Train, int Car)> EligibleCars()
    {
        var trains = Trains();
        HashSet<string> broken;
        lock (monitors.Lock) broken = monitors.Data.Faults.Select(f => f.Set).ToHashSet();
        if (trains.Count == 0) return [];
        var sets = cars.Days().Sets;
        var poolOf = sets.ToDictionary(s => s.Set, s => s.Pool);
        bool Spare(string pool) => sets.Any(s => s.Pool == pool && !s.Out && s.Where == CarAssign.Depot);
        return trains.SelectMany(t => t.Cars.Where(c => !broken.Contains(c.Set) && poolOf.TryGetValue(c.Set, out var pool) && Spare(pool)).Select(c => (t.Train, c.Car))).ToList();
    }
}

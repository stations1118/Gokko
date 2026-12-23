namespace Gokko.Server.Services;

/// <summary>
/// 休車と、休車明けの試運転・列車検査・検査の予定の振り直し。
/// ・休車: 決めた日数だけ運用に入れない。休車だった日数だけ、月検査・重要部検査・全般検査の期限が延びる（日が進むたびに1日ずつ延ばすので、途中で切り上げても実際の日数になる）。列車検査は延びない
/// ・休車明け: 「試運転」の状態にして、試運転の列車（運行390〜394）に1本ずつ入れる。司令が試運転を取りやめたら、次の日にもう一度入れる。走った次の日から運用に戻す
/// ・列車検査: 車庫で夜を越した編成のうち、次に車庫へ戻る日までに周期を過ぎるものに行う。運用からは抜けない
/// </summary>
public sealed partial class CarAssign
{
    private readonly TimeProvider _time;
    private const string Rest = "休車";
    private const string Trial = "試運転";
    /// <summary>検査の予定の版。周期を大きく変えて全編成の予定を振り直すときに上げる（1 = 列車検査10日・月検査30日・重要部検査90日・全般検査180日）。</summary>
    private const int CurrentInspect = 1;
    /// <summary>検査の予定を振り直す前の CarDays.json の控え。</summary>
    public const string DaysBackupFile = "CarDays.before-inspect-reset.json";
    public const int MaxRestDays = 365;
    /// <summary>走行キロの上限の手前で検査に入れる幅（車庫へ戻るまでに走る分）。</summary>
    private const double KmMargin = 6_000;

    /// <summary>何日目か → 実際の日付（今日を日本時間の今日とする）。</summary>
    private string DateText(int day)
    {
        var date = _time.GetUtcNow().UtcDateTime.AddHours(9).Date.AddDays(day - _state!.Day);
        return $"{date.Month}月{date.Day}日";
    }

    /// <summary>今日から days 日後の日付（○月○日）。</summary>
    public string DateAfter(int days)
    {
        lock (_lock) { Refresh(); return DateText(_state!.Day + days); }
    }

    /// <summary>
    /// 休車にする（days は次の日からの日数。休車中なら、今日から数え直す）。0 なら切り上げて、次の日に試運転をする（休車にした当日なら取り消す）。
    /// 今日走っている運行はそのまま。返すのは、だめなときの理由（よければ null）。
    /// </summary>
    public string? SetRest(string? set, int days)
    {
        lock (_lock)
        {
            Refresh();
            var st = _state!;
            var id = AllSets().FirstOrDefault(p => string.Equals(p.Set, set?.Trim(), StringComparison.OrdinalIgnoreCase))?.Set;
            if (id == null) return $"「{set}」は編成の表にない編成番号です";
            var s = S(id);
            if (s.OutReason == Trial && s.OutUntil > 0) return $"{id} は休車明けの試運転待ちです";
            if (days <= 0)
            {
                if (s.OutUntil == 0 || s.OutReason != Rest) return $"{id} は休車中ではありません";
                if (s.OutFrom == st.Day)
                {
                    s.OutUntil = 0; s.OutReason = null;
                    Note($"{id} の休車を取り消し");
                }
                else
                {
                    s.OutUntil = st.Day + 1;
                    Note($"{id} の休車を切り上げ（次の日に試運転）");
                }
            }
            else
            {
                if (days > MaxRestDays) return $"休車の日数は 1〜{MaxRestDays} で入れてください";
                if (s.OutUntil > 0 && s.OutReason != Rest) return $"{id} は{s.OutReason}中です";
                if (s.OutUntil == 0) s.OutFrom = st.Day;
                s.OutUntil = st.Day + days + 1;
                s.OutReason = Rest;
                Note($"{id} を休車（{days}日）");
            }
            foreach (var pin in st.WeekPlan.Values) pin.Remove(id); // この編成の週予定は決め直す
            WritePins();
            return null;
        }
    }

    /// <summary>休車明けの編成が、試運転の列車に入っているか。</summary>
    private bool OnTrial(CarAssignment a)
    {
        lock (_lock)
            return _state != null && a.Parts.Count > 0 && _rail.TrialUnyos().Contains(a.Unyo)
                && a.Parts.All(p => p.Set != null && _state.Sets.GetValueOrDefault(p.Set) is { OutUntil: > 0, OutReason: Trial });
    }

    /// <summary>今日、試運転の列車で走る編成（司令が取りやめた列車のものは入らない。_lock の中で）。</summary>
    private HashSet<string> TrialDone()
    {
        var on = _pendingTrials ?? _rail.TrialsOn;
        var eff = Effective();
        return _rail.TrialUnyos().Where(on.Contains).SelectMany(u => eff.GetValueOrDefault(u) ?? []).Where(p => p.Set != null).Select(p => p.Set!).ToHashSet();
    }

    /// <summary>試運転をする編成: 休車明けの編成（運行の数まで）と、運行が空いていれば重要部・全般検査明けの1本（試運転に入れる編成だけ）。</summary>
    private List<string> TrialSets(IEnumerable<string> waiting, IEnumerable<string> inspected, IReadOnlyList<string> trialUnyos)
    {
        var list = waiting.OrderBy(id => id, StringComparer.Ordinal).Take(trialUnyos.Count).ToList();
        if (list.Count == trialUnyos.Count) return list;
        var table = TableOf(trialUnyos[0]);
        if (inspected.OrderBy(id => id, StringComparer.Ordinal).FirstOrDefault(id => !_tables.SetTables.TryGetValue(id, out var only) || only.Contains(table)) is { } one) list.Add(one);
        return list;
    }

    /// <summary>前の重要部・全般検査からの走行キロが上限に近づいた編成は、日数を待たずに検査の日にする（_lock の中で）。</summary>
    private void MajorByKm(int day)
    {
        if (_day.Inspect.GetValueOrDefault(Major) is not { Km: > 0 } rule) return;
        foreach (var (id, s) in _state!.Sets.Where(kv => kv.Value.OutUntil == 0 && kv.Value.MajorDay > day && kv.Value.Km - kv.Value.MajorKm >= rule.Km - KmMargin))
        {
            s.MajorDay = day;
            Note($"{day}日目: {id} は走行キロが上限に近いので、{s.MajorKind}の日を早める", day);
        }
    }

    /// <summary>車庫で夜を越した編成の列車検査（日が進んだあとに1回。_lock の中で）。</summary>
    private void InspectDaily()
    {
        var st = _state!;
        if (_dailyDay != st.Day) return;
        _dailyDay = 0;
        if (_day.Inspect.GetValueOrDefault(Daily) is not { } rule) return;
        var runs = new Dictionary<string, string>();
        foreach (var (u, run) in st.Today)
            foreach (var id in run.Parts) runs.TryAdd(id, u);
        foreach (var (id, s) in st.Sets.Where(kv => !_outside.Contains(kv.Key) && (kv.Value.OutUntil == 0 || kv.Value.OutReason == Trial)))
            if (st.Day + _day.NightsAway(runs.GetValueOrDefault(id)) - s.DailyDay >= rule.Period) s.DailyDay = st.Day;
    }

    /// <summary>編成を足す（1日目・新しい編成）。走行キロと検査の予定は、同じ表の編成の間で均等に散らす。</summary>
    private void AddSets(IEnumerable<string> ids, Random random)
    {
        var st = _state!;
        var add = ids.ToHashSet();
        var monthly = _day.Inspect.GetValueOrDefault(Monthly)?.Period ?? 30;
        var major = _day.Inspect.GetValueOrDefault(Major)?.Period ?? 90;
        var daily = _day.Inspect.GetValueOrDefault(Daily)?.Period ?? 10;
        var away = _day.LongestAway; // 今 外にいる編成が車庫へ戻るまでに、周期を過ぎないようにする
        foreach (var pool in _tables.Sets.Values)
        {
            var sets = pool.Where(p => p.Set != null && add.Contains(p.Set)).Select(p => p.Set!).OrderBy(_ => random.Next()).ToList();
            var months = Enumerable.Range(0, sets.Count).OrderBy(_ => random.Next()).ToList();
            int Spread(int i, int width) => (int)((i + random.NextDouble()) * Math.Max(1, width) / sets.Count);
            for (var i = 0; i < sets.Count; i++)
            {
                var left = Math.Min(major, away + Spread(i, major - away + 1));
                var km = Math.Round(random.Next(0, 200_000) / 10.0) * 10;
                st.Sets[sets[i]] = new SetState
                {
                    Km = km,
                    MajorKm = Math.Max(0, km - (major - left) * 300), // 1日におよそ300km走ったことにする
                    DailyDay = st.Day - random.Next(Math.Max(1, daily - away + 1)),
                    MonthlyDay = st.Day - Spread(months[i], monthly - away + 1),
                    MajorDay = st.Day + left,
                    MajorKind = i % 2 == 0 ? Major : Overhaul,
                };
            }
        }
    }

    /// <summary>前の周期で決めた記録を読んだとき: 全編成の走行キロと検査の予定を振り直す。何日目か・今日の割り当て・手で決めたもの・検査中と修繕中は残す（_lock の中で）。</summary>
    private void ResetInspections()
    {
        var st = _state!;
        try { File.Copy(Path.Combine(_dataDir, DaysFile), Path.Combine(_dataDir, DaysBackupFile), overwrite: false); }
        catch (Exception ex) { _log?.LogWarning(ex, "車両の割り当て: 検査の予定を振り直す前の控えを作れませんでした"); }
        var was = st.Sets;
        st.Sets = new();
        AddSets(AllSets().Select(p => p.Set!), Random.Shared);
        foreach (var (id, o) in was.Where(kv => kv.Value.OutUntil > 0))
        {
            if (!st.Sets.TryGetValue(id, out var s)) continue;
            (s.OutUntil, s.OutReason) = (o.OutUntil, o.OutReason);
            if (o.OutReason is not (Monthly or Major or Overhaul)) continue;
            s.MonthlyDay = s.DailyDay = st.Day;
            if (o.OutReason == Monthly) continue;
            s.MajorDay = st.Day + (_day.Inspect.GetValueOrDefault(Major)?.Period ?? 90);
            s.MajorKm = s.Km;
            s.MajorKind = o.MajorKind;
        }
        st.WeekPlan.Clear(); // 前の周期で決めた週予定は使わない
        st.InspectVersion = CurrentInspect;
        Note("全編成の走行キロと検査の予定を振り直した");
    }
}

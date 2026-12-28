namespace Gokko.Server.Services;

/// <summary>
/// 重要部検査・全般検査の回送。運転課の用途「検査の回送」のグループ（承認済み）に、車両部が編成を充てる（RailData.Ferries）。
/// ・送り込み: 入場の日は回送で送り込み（その日はほかの運用に入れない）、翌日に入場する。検査の日数は入場した日から数える
/// ・返却: 承認のあと「返却待ち」になり、返却の回送に充てた翌日から運用に入れる
/// ・空きの回送がなければ次の日に回す。待っている編成は、日の変わり目に空いている回送へ自動で充てる
/// ・その向きの回送が1本もなければ、回送なしで入場・復帰する
/// </summary>
public sealed partial class CarAssign
{
    private const string SendWait = "送り込み待ち";
    private const string SendRun = "送り込み";
    private const string ReturnWait = "返却待ち";
    private const string ReturnRun = "返却";

    private static bool IsFerryState(string? reason) => reason is SendWait or SendRun or ReturnWait or ReturnRun;
    private int FerryCount(bool outbound) => _rail.Ferries.Count(f => f.Outbound == outbound);

    /// <summary>回送を取りやめたとき（消す列車の列番）。自動運転の列車に伝える。</summary>
    public event Action<IReadOnlyCollection<string>>? FerryCanceled;

    private bool Departed(RailData.Ferry f) => _clock.Now is { } now && now >= f.Dep;

    // 今この回送に充てられない理由（充てられるなら null。_lock の中で）
    private string? Unusable(RailData.Ferry f)
    {
        if (f.Blocked.Length > 0) return f.Blocked;
        if (Departed(f)) return "発車の時刻を過ぎています";
        if (_state!.TrialsOn.Concat(_pendingTrials ?? _rail.TrialsOn).FirstOrDefault(t => _rail.DepotClash(f.Unyo, t)) is { } t)
            return $"試運転の運行{t} と{RailData.FerryDepotStop}で重なります";
        return _state.Ferries.Keys.FirstOrDefault(o => o != f.Unyo && _rail.DepotClash(f.Unyo, o)) is { } other ? $"回送の運行{other} と{RailData.FerryDepotStop}で重なります" : null;
    }

    /// <summary>この試運転と車庫で重なる、今日編成を充てた回送の運行番号（なければ null）。</summary>
    public string? FerryClashing(string trial)
    {
        lock (_lock)
        {
            Refresh();
            return _state!.Ferries.Keys.FirstOrDefault(f => _rail.DepotClash(trial, f));
        }
    }

    // 回送に充てる（_lock の中で）
    private void StartFerry(string id, SetState s, RailData.Ferry f, int day)
    {
        (s.OutReason, s.OutUntil, s.OutFrom) = (f.Outbound ? SendRun : ReturnRun, day + 1, day);
        _state!.Ferries[f.Unyo] = id;
        Note($"{day}日目: {id} を{(f.Outbound ? SendRun : ReturnRun)}の回送（運行{f.Unyo}）に充当", day);
    }

    // 空いている回送に自動で充てる
    private bool AutoFerry(string id, SetState s, bool outbound, int day)
    {
        // 予約した日より前には充てない。予約した日は予約の運行に充てる（使えなければ、予約を外して空いている回送へ）
        if (ActiveFerryBooking(id) is { } b && b.Outbound == outbound)
        {
            if (b.Day > day) return false;
            var booked = _rail.Ferries.FirstOrDefault(f => f.Unyo == b.Unyo && f.Outbound == outbound);
            var why = booked == null ? $"運行{b.Unyo} の回送がなくなったため" : _state!.Ferries.ContainsKey(b.Unyo) ? $"運行{b.Unyo} は使われているため" : Unusable(booked);
            if (why == null) { StartFerry(id, s, booked!, day); _state!.FerryBookings.Remove(id); return true; }
            DropFerry(id, b, why);
        }
        var f = _rail.Ferries.FirstOrDefault(f => f.Outbound == outbound && !_state!.Ferries.ContainsKey(f.Unyo) && !Reserved(f.Unyo, day, id) && Unusable(f) == null);
        if (f == null) return false;
        StartFerry(id, s, f, day);
        return true;
    }

    /// <summary>今日、回送なしで待っている編成として送り込みに充てられるか（車庫にいて、重要部・全般検査の前倒しの幅に入っている）。</summary>
    private bool CanSend(string id)
    {
        var st = _state!;
        var s = S(id);
        return FerryCount(true) > 0 && s.OutUntil == 0 && (s.MajorDay - MajorEarly <= st.Day && s.Early != Monthly || s.Early is Major or Overhaul)
            && !Effective().Values.Any(v => v.Any(p => p.Set == id)) && !st.Rinji.Any(r => r.Parts.Contains(id));
    }

    /// <summary>
    /// 編成を回送に充てる（unyo が空なら取り消して、送り込み待ち・返却待ちに戻す）。返すのは、だめなときの理由（よければ null）。
    /// </summary>
    public string? SetFerry(string? set, string? unyo)
    {
        List<string> gone = [];
        string? err;
        lock (_lock)
        {
            err = SetFerryCore(set, unyo, gone);
            if (err == null) { SyncFerries(); Save(); }
        }
        if (gone.Count > 0) FerryCanceled?.Invoke(gone);
        FlushTrials();
        return err;
    }

    private string? SetFerryCore(string? set, string? unyo, List<string> gone)
    {
        Refresh();
        EnsureExtra();
        var st = _state!;
        if (FindSet(set) is not { } id) return $"「{set}」は編成の表にない編成番号です";
        var s = S(id);
        var old = st.Ferries.FirstOrDefault(kv => kv.Value == id).Key;
        var was = old == null ? null : _rail.Ferries.FirstOrDefault(f => f.Unyo == old);
        if (string.IsNullOrWhiteSpace(unyo))
        {
            if (old == null) return $"{id} は回送に充てていません";
            if (was != null && Departed(was)) return $"運行{old} は発車の時刻を過ぎています";
            TakeOffFerry(old, gone);
            RepinSets([id]);
            return null;
        }
        bool outbound;
        if (s.OutReason is SendWait or SendRun) outbound = true;
        else if (s.OutReason is ReturnWait or ReturnRun) outbound = false;
        else if (CanSend(id)) outbound = true;
        else return $"{id} は、送り込み・返却を待っていません";
        var u = Gokko.Common.Unyo.Normalize(unyo) ?? unyo.Trim();
        if (_rail.Ferries.FirstOrDefault(f => f.Unyo == u) is not { } ferry || ferry.Outbound != outbound) return $"運行{unyo} は{(outbound ? SendRun : ReturnRun)}の回送ではありません";
        if (old == u) return null;
        if (st.Ferries.TryGetValue(u, out var other)) return $"運行{u} は {other} が使っています";
        if (Unusable(ferry) is { } why) return $"運行{u}: {why}";
        if (old != null)
        {
            if (was != null && Departed(was)) return $"運行{old} は発車の時刻を過ぎています";
            st.Ferries.Remove(old);
            if (was != null) gone.AddRange(was.Numbers);
        }
        StartFerry(id, s, ferry, st.Day);
        st.FerryBookings.Remove(id); // 今日充てたら、先の日の予約は要らない
        RepinSets([id]);
        return null;
    }

    private void TakeOffFerry(string unyo, List<string> gone)
    {
        var st = _state!;
        if (!st.Ferries.TryGetValue(unyo, out var id)) return;
        var s = S(id);
        // 返却の回送の日に試運転も充当していれば、先に試運転を外す（予約の扱いにして、理由を残す）
        if (s.OutReason == Approval && s.TrialDay == st.Day && s.TrialUnyo is { } trial && _manual.GetValueOrDefault(trial)?.Parts.Any(p => p.Set == id) == true
            && !(_clock.Now is { } now && _rail.TrialDeparture(trial) is { } dep && now >= dep))
        {
            var rest = string.Join("+", Tokens(_manual[trial].Parts.Where(p => p.Set != id)));
            if (SetManualCore(trial, rest, st.ManualBy.GetValueOrDefault(trial) ?? ByRollingStock) == null)
            {
                SyncTrials(); // 回送に充てたままなので、回送中に戻る
                Drop(id, st.Day, trial, "返却の回送を取りやめたため");
            }
        }
        st.Ferries.Remove(unyo);
        if (_rail.Ferries.FirstOrDefault(f => f.Unyo == unyo) is { } f) gone.AddRange(f.Numbers);
        // 承認して運用に戻したあとの編成は、状態を変えない
        if (s.OutReason is SendRun or ReturnRun) (s.OutReason, s.OutUntil) = (s.OutReason == ReturnRun ? ReturnWait : SendWait, st.Day + 1);
        Note($"{id} の回送（運行{unyo}）を取りやめ（{s.OutReason ?? "運用"}）");
    }

    /// <summary>回送の運休（発車したあとでもよい）。編成は送り込み待ち・返却待ちに戻る。返すのは、だめなときの理由（よければ null）。</summary>
    public string? CancelFerry(string? unyo)
    {
        List<string> gone = [];
        lock (_lock)
        {
            Refresh();
            var st = _state!;
            if (unyo == null || !st.Ferries.TryGetValue(unyo, out var id)) return $"運行{unyo} に充てた編成はありません";
            TakeOffFerry(unyo, gone);
            RepinSets([id]);
            SyncFerries();
            Save();
        }
        if (gone.Count > 0) FerryCanceled?.Invoke(gone);
        FlushTrials();
        return null;
    }

    private void SyncFerries() => _rail.SetFerriesOn(_state!.Ferries.Keys);

    /// <summary>回送1本。Set は充てた編成、Blocked は選べない理由。</summary>
    public sealed record FerryRow(string Unyo, bool Outbound, string Dep, IReadOnlyList<string> Numbers, string Set, string Blocked);
    /// <summary>送り込み・返却の編成1本。State は待ち・回送中、Unyo は充てた運行番号。</summary>
    public sealed record FerrySet(string Set, string Model, int Cars, bool Outbound, string State, string Unyo, string Shop);

    public (IReadOnlyList<FerryRow> Runs, IReadOnlyList<FerrySet> Sets) FerryView()
    {
        lock (_lock)
        {
            Refresh();
            var st = _state!;
            var runs = _rail.Ferries.Select(f => new FerryRow(f.Unyo, f.Outbound, f.Dep.ToString(@"hh\:mm"), f.Numbers, st.Ferries.GetValueOrDefault(f.Unyo) ?? "",
                Unusable(f) ?? "")).ToList();
            var sets = new List<FerrySet>();
            foreach (var p in AllSets().Where(p => p.Set != null))
            {
                var s = S(p.Set!);
                var waiting = IsFerryState(s.OutReason) && s.OutUntil > st.Day;
                if (!waiting && !CanSend(p.Set!)) continue;
                var outbound = !waiting || s.OutReason is SendWait or SendRun;
                sets.Add(new FerrySet(p.Set!, p.Model, p.Cars, outbound, waiting ? s.OutReason! : SendWait,
                    st.Ferries.FirstOrDefault(kv => kv.Value == p.Set).Key ?? "", ShopOf(p.Set!)));
            }
            return (runs, sets.OrderBy(x => !x.Outbound).ThenBy(x => S(x.Set).MajorDay).ThenBy(x => x.Set, StringComparer.Ordinal).ToList());
        }
    }
}

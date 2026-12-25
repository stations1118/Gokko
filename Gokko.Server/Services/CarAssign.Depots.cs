namespace Gokko.Server.Services;

/// <summary>
/// 編成の所属と、修繕明け・重要部検査明け・全般検査明けの試運転・承認。
/// ・所属と「重検・全検の入場先」は Data/CarSets.csv。列車検査・月検査はどの車庫でもでき、重要部検査・全般検査は新長野検車区か南吉岡検車区だけでできる
/// ・重要部検査・全般検査を出場した編成は「試運転待ち」になる。車両部が試運転の運行に充当する（線区の外の検車区では［試運転］）と「承認待ち」になり、承認すると運用に戻る。どちらも、操作があるまで日が進んでも待ち続ける
/// ・列車検査・月検査と、休車明けの試運転（CarAssign.Rest.cs）は、承認なしで運用に戻る
/// </summary>
public sealed partial class CarAssign
{
    private const string WaitRepair = "修繕明け試運転待ち";
    private const string WaitMajor = "重検明け試運転待ち";
    private const string WaitOverhaul = "全検明け試運転待ち";
    private const string WaitHome = "江ノ原試運転待ち";
    private const string Approval = "試運転実施済み承認待ち";
    /// <summary>重要部検査・全般検査ができる所。</summary>
    private static readonly string[] Shops = ["新長野検車区", "南吉岡検車区"];
    /// <summary>重要部・全般検査を出場してから運用に戻るまでに見込む日数（入場してよいかを決めるときに使う）。
    /// 出場元の試運転、返却の回送、江ノ原の試運転、承認の4日。少なく見込むと、重要部・全般検査が重なって月検査の予備がなくなる。</summary>
    private const int TrialMargin = 4;

    private static bool IsWait(string? reason) => reason is WaitRepair or WaitMajor or WaitOverhaul or WaitHome;
    private static string WaitAfter(string? work) => work == Repair ? WaitRepair : work == Overhaul ? WaitOverhaul : WaitMajor;
    /// <summary>「月検査中」「重検明け試運転待ち」。</summary>
    private static string StateText(string? reason) => IsWait(reason) || reason == Approval || IsFerryState(reason) ? reason! : reason + "中";
    private string HomeOf(string id) => _tables.Depots.TryGetValue(id, out var d) ? d.Home : Depot;
    private string ShopOf(string id) => _tables.Depots.TryGetValue(id, out var d) ? d.Shop : Shops[0];

    /// <summary>
    /// 検査・作業をした所が線区の外なら、その検車区の名前（線区内の試運転の運行は使わず、検車区の側で試運転をする）。江ノ原検車区なら ""。
    /// 重要部検査・全般検査は入場先、修繕・休車・月検査は江ノ原検車区。作業の場所が変わったら、ここを直す。
    /// </summary>
    private string TrialAt(string id, SetState s)
    {
        if (s.Returned || s.OutReason == WaitHome) return ""; // 返却のあとの試運転は、線区内の運行
        var work = s.OutReason switch { WaitRepair => Repair, WaitMajor => Major, WaitOverhaul => Overhaul, _ => s.BackFrom };
        var place = work is Major or Overhaul ? ShopOf(id) : Depot;
        return place == Depot ? "" : place;
    }

    /// <summary>
    /// 修繕明け・重要部検査明け・全般検査明けの編成を、今日の試運転の運行に充当する（unyo が空なら、充当を取り消して試運転待ちに戻す）。
    /// 線区の外の検車区で検査した編成は、unyo に「試運転」を渡すと、検車区の側で試運転をしたものとして承認待ちにする。
    /// 返すのは、だめなときの理由（よければ null）。
    /// </summary>
    public string? SetTrial(string? set, string? unyo)
    {
        string? err;
        List<string> gone = [];
        lock (_lock) err = SetTrialCore(set, unyo, gone);
        if (gone.Count > 0) FerryCanceled?.Invoke(gone);
        FlushTrials();
        return err;
    }

    private string? SetTrialCore(string? set, string? unyo, List<string> gone)
    {
        Refresh();
        EnsureExtra();
        var st = _state!;
        if (FindSet(set) is not { } id) return $"「{set}」は編成の表にない編成番号です";
        var s = S(id);
        if (string.IsNullOrWhiteSpace(unyo))
        {
            // 検車区の側の試運転の取り消し（返却の回送が発車する前まで）
            if (s.OutReason is ReturnWait or ReturnRun)
            {
                var run = st.Ferries.FirstOrDefault(kv => kv.Value == id).Key;
                if (run != null && _rail.Ferries.FirstOrDefault(f => f.Unyo == run) is { } f)
                {
                    if (Departed(f)) return $"運行{run} は発車の時刻を過ぎています";
                    gone.AddRange(f.Numbers);
                }
                if (run != null) st.Ferries.Remove(run);
                st.Bookings.Remove(id);
                (s.OutReason, s.OutUntil) = (WaitAfter(s.BackFrom), st.Day + 1);
                Note($"{id} の試運転を取り消し（{s.OutReason}）");
                SyncFerries();
                RepinSets([id]);
                Save();
                return null;
            }
            if (s.OutReason != Approval) return $"{id} は承認待ちではありません";
            if (s.TrialDay == st.Day && s.TrialUnyo is { } was && _manual.GetValueOrDefault(was)?.Parts.Any(p => p.Set == id) == true)
            {
                // 併結の相手がいれば、相手は残す
                var rest = string.Join("+", Tokens(_manual[was].Parts.Where(p => p.Set != id)));
                if (SetManualCore(was, rest, ByRollingStock) is { } err) return err;
                SyncTrials();
                return null;
            }
            BackToWait(id, s);
            RepinSets([id]);
            return null;
        }
        if (!IsWait(s.OutReason)) return $"{id} は試運転待ちではありません";
        if (TrialAt(id, s) is { Length: > 0 } away)
        {
            if (unyo.Trim() != Trial) return $"{id} は{away}で試運転をします（試運転の運行には入れられません）";
            (s.OutReason, s.OutUntil, s.TrialUnyo, s.TrialDay) = (ReturnWait, st.Day + 1, null, 0);
            Note($"{id} が{away}で試運転（{ReturnWait}）");
            RepinSets([id]);
            Save();
            return null;
        }
        if (Gokko.Common.Unyo.Normalize(unyo) is not { } u || !_rail.TrialUnyos().Contains(u)) return $"運行{unyo} は試運転の運行ではありません";
        if (st.Ferries.Keys.FirstOrDefault(f => _rail.DepotClash(u, f)) is { } ferry) return $"運行{u} は、回送の運行{ferry} と車庫で重なります";
        if (Effective().GetValueOrDefault(u) is { Count: > 0 } on) return $"運行{u} は {string.Join("+", Tokens(on))} が使っています";
        if (SetManualCore(u, id, ByRollingStock) is { } bad) return bad;
        SyncTrials();
        return null;
    }

    /// <summary>試運転が済んだ編成を承認して、運用に戻す。返すのは、だめなときの理由（よければ null）。</summary>
    public string? ApproveTrial(string? set)
    {
        lock (_lock)
        {
            Refresh();
            var st = _state!;
            if (FindSet(set) is not { } id) return $"「{set}」は編成の表にない編成番号です";
            var s = S(id);
            if (s.OutReason != Approval) return $"{id} は承認待ちではありません";
            if (FerryOf(id) is { } back && _clock.Now is { } now && _rail.DepotArrival(back.Unyo) is { } arr && now < arr)
                return $"返却の回送が{RailData.FerryDepotStop}に着くまで承認できません";
            s.Returned = false;
            (s.OutUntil, s.OutReason) = (0, null); // 今日の試運転の運行は、運用制限の注意を出さないために残す
            Note($"{id} の試運転を承認し、運用に戻す");
            // 使える編成が増えるので、同じ表の編成の週予定を、明日の分を残して決め直す（検査が重なる日を避けやすくなる）
            var mates = _tables.Sets.Values.First(l => l.Any(p => p.Set == id)).Select(p => p.Set!).ToList();
            foreach (var pin in st.WeekPlan.Where(kv => kv.Key > st.Day + 1).Select(kv => kv.Value))
                foreach (var m in mates) pin.Remove(m);
            RepinSets([id]);
            return null;
        }
    }

    private string? FindSet(string? set) => AllSets().FirstOrDefault(p => string.Equals(p.Set, set?.Trim(), StringComparison.OrdinalIgnoreCase))?.Set;

    private void BackToWait(string id, SetState s)
    {
        // 返却の回送の日に充当した試運転を取り消したら、回送中に戻す
        var onFerry = FerryOf(id) != null;
        if (onFerry) s.Returned = false;
        (s.OutReason, s.TrialUnyo, s.TrialDay) = (onFerry ? ReturnRun : s.Returned ? WaitHome : WaitAfter(s.BackFrom), null, 0);
        Note($"{id} の試運転の充当を取り消し（{s.OutReason}）");
    }

    /// <summary>これらの編成の週予定を決め直して、記録する。</summary>
    private void RepinSets(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            foreach (var pin in _state!.WeekPlan.Values) pin.Remove(id);
        WritePins();
    }

    /// <summary>手で決めたあとに、試運転の運行に入った検査明けの編成を承認待ちに、外れた編成を試運転待ちにする（_lock の中で。このあと FlushTrials を呼ぶ）。</summary>
    private void SyncTrials()
    {
        var st = _state!;
        var eff = Effective();
        var on = (_pendingTrials ?? _rail.TrialsOn).ToHashSet(); // 日が進んだ直後は、まだ伝えていない今日の試運転
        var changed = new List<string>();
        foreach (var (id, s) in st.Sets.Where(kv => kv.Value.OutReason == Approval && kv.Value.TrialDay == st.Day && kv.Value.TrialUnyo != null)) // 検車区の側の試運転は、運行を持たない
        {
            var u = s.TrialUnyo ?? "";
            if (eff.GetValueOrDefault(u)?.Any(p => p.Set == id) == true) continue;
            if (eff.GetValueOrDefault(u) is not { Count: > 0 }) on.Remove(u); // 走る編成がなくなった試運転は走らせない
            BackToWait(id, s);
            changed.Add(id);
        }
        foreach (var u in _rail.TrialUnyos())
            foreach (var id in (eff.GetValueOrDefault(u) ?? []).Where(p => p.Set != null && IsWait(S(p.Set).OutReason) && TrialAt(p.Set, S(p.Set)).Length == 0).Select(p => p.Set!))
            {
                var s = S(id);
                (s.OutReason, s.TrialUnyo, s.TrialDay) = (Approval, u, st.Day);
                st.Bookings.Remove(id);
                on.Add(u);
                Note($"{id} を試運転（運行{u}）に充当（承認待ち）");
                changed.Add(id);
            }
        if (changed.Count == 0) return;
        st.TrialsOn = on.OrderBy(u => u, Gokko.Common.Unyo.Comparer).ToList();
        _pendingTrials = st.TrialsOn.ToList();
        RepinSets(changed);
    }

    /// <summary>形式ごとの配属の本数。Numbered は編成番号のある編成だけの本数。</summary>
    public sealed record DepotRow(string Model, int Enohara, int ShinNagano, int MinamiYoshioka);

    /// <summary>
    /// 形式ごとの配属。編成番号のない車両（ルーレットの表の [4300形 4両] など）は、江ノ原検車区の本数の1.5倍（端数は切り上げ）を新長野検車区、2倍を南吉岡検車区に置く。
    /// 本数だけの表で、運用や検査には使わない。
    /// </summary>
    public IReadOnlyList<DepotRow> DepotFleet()
    {
        lock (_lock)
        {
            Refresh();
            var bare = Literals().Select(p => p.Model).ToHashSet();
            return AllSets().GroupBy(p => p.Model).Select(g =>
            {
                int At(string depot) => g.Count(p => HomeOf(p.Set!) == depot);
                var n = At(Depot);
                var extra = bare.Contains(g.Key) ? n : 0;
                return new DepotRow(g.Key, n, At(Shops[0]) + (extra * 3 + 1) / 2, At(Shops[1]) + extra * 2);
            }).ToList();
        }
    }
}

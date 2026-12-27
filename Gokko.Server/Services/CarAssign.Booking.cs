namespace Gokko.Server.Services;

/// <summary>
/// 江ノ原の試運転（線区内の試運転の運行）の予約。返却待ち・返却・江ノ原試運転待ち・修繕明け試運転待ちの編成に、日付と運行を前もって決めておく。
/// ・予約した日になったら（当日の予約ならすぐ）運行に充当して承認待ちにする。承認は手で行う
/// ・返却の回送の日は、1本の編成が回送と試運転の2つの運行に入る。回送が車庫に着いて30分以上あとに発車する試運転だけを選べる（どちらもダイヤの時刻で見る）
/// ・回送の運休・取りやめ・翌日回しで間に合わなくなった予約は外して、理由を残す
/// </summary>
public sealed partial class CarAssign
{
    /// <summary>返却の回送が着いてから、試運転が発車するまでに空ける時間。</summary>
    private static readonly TimeSpan BookGap = TimeSpan.FromMinutes(30);
    /// <summary>何日先まで予約できるか。</summary>
    private const int BookDays = 14;

    internal sealed class TrialBooking
    {
        public int Day { get; set; }
        public string Unyo { get; set; } = "";
        /// <summary>予約を外した理由（外していなければ ""）。</summary>
        public string Dropped { get; set; } = "";
    }

    /// <summary>その日までの試運転を予約しているか。回送の自動充当は、この編成を先にする。</summary>
    private bool BookedBy(string id, int day) => _state!.Bookings.GetValueOrDefault(id) is { Dropped.Length: 0 } b && b.Day <= day
        || ActiveFerryBooking(id) is { } f && f.Day <= day;

    private bool CanBook(string id, SetState s) => s.OutReason is ReturnWait or ReturnRun || IsWait(s.OutReason) && TrialAt(id, s).Length == 0 || ReturnBookDay(id) > 0;

    // 予約できる最初の日。返却の回送が決まっていなければ、次の日から
    private int FirstBookDay(string id, SetState s) => ReturnBookDay(id) is > 0 and var back ? Math.Max(back, _state!.Day) : s.OutReason == ReturnWait ? _state!.Day + 1 : _state!.Day;

    // 予約できる最後の日。返却が先の日なら、その日から数える
    private int LastBookDay(string id, SetState s) => Math.Max(_state!.Day, ReturnBookDay(id)) + BookDays - 1;

    private RailData.Ferry? FerryOf(string id)
    {
        var u = _state!.Ferries.FirstOrDefault(kv => kv.Value == id).Key;
        return u == null ? null : _rail.Ferries.FirstOrDefault(f => f.Unyo == u);
    }

    // その日のその運行が、返却の回送に対して早すぎないか（早すぎれば理由）
    private string? TooEarly(string id, SetState s, int day, string unyo)
    {
        List<RailData.Ferry> back = [];
        if (ActiveFerryBooking(id) is { Outbound: false } booked)
        {
            if (day < booked.Day) return $"返却を予約した{DateText(booked.Day)}より前の試運転は予約できません";
            if (day == booked.Day && _rail.Ferries.FirstOrDefault(f => f.Unyo == booked.Unyo) is { } f) back.Add(f);
        }
        else if (s.OutReason == ReturnRun && day == _state!.Day) { if (FerryOf(id) is { } mine) back.Add(mine); }
        else if (s.OutReason == ReturnWait && day == _state!.Day + 1) back.AddRange(_rail.Ferries.Where(f => !f.Outbound && f.Blocked.Length == 0));
        if (back.Count == 0 || _rail.TrialDeparture(unyo) is not { } dep) return null;
        return back.Any(f => _rail.DepotArrival(f.Unyo) is not { } arr || dep - arr >= BookGap) ? null
            : $"運行{unyo} は、返却の回送が{RailData.FerryDepotStop}に着いてから{BookGap.TotalMinutes:0}分たたないうちに発車します";
    }

    /// <summary>試運転を予約・変更する（unyo が空なら予約を取り消す）。day は何日目か。返すのは、だめなときの理由（よければ null）。</summary>
    public string? BookTrial(string? set, int day, string? unyo)
    {
        string? err;
        lock (_lock) err = BookTrialCore(set, day, unyo);
        FlushTrials();
        return err;
    }

    private string? BookTrialCore(string? set, int day, string? unyo)
    {
        Refresh();
        EnsureExtra();
        var st = _state!;
        if (FindSet(set) is not { } id) return $"「{set}」は編成の表にない編成番号です";
        var s = S(id);
        if (string.IsNullOrWhiteSpace(unyo))
        {
            if (!st.Bookings.Remove(id)) return $"{id} の予約はありません";
            Note($"{id} の試運転の予約を取り消し");
            RepinSets([id]);
            Save();
            return null;
        }
        if (!CanBook(id, s)) return $"{id} は試運転を予約できません";
        if (day < FirstBookDay(id, s) || day > LastBookDay(id, s)) return $"{id} はその日の試運転を予約できません";
        if (Gokko.Common.Unyo.Normalize(unyo) is not { } u || !_rail.TrialUnyos().Contains(u)) return $"運行{unyo} は試運転の運行ではありません";
        if (st.Bookings.FirstOrDefault(kv => kv.Key != id && kv.Value.Dropped.Length == 0 && kv.Value.Day == day && kv.Value.Unyo == u).Key is { } other)
            return $"{DateText(day)}の運行{u} は {other} が予約しています";
        if (TooEarly(id, s, day, u) is { } early) return early;
        if (st.FerryBookings.Values.Any(f => f.Dropped.Length == 0 && f.Day == day && _rail.DepotClash(u, f.Unyo)))
            return $"{DateText(day)}の運行{u} は、予約した回送と{RailData.FerryDepotStop}で重なります";
        if (day == st.Day)
        {
            if (_clock.Now is { } now && _rail.TrialDeparture(u) is { } dep && now >= dep) return $"運行{u} は発車の時刻を過ぎています";
            return ApplyBooking(id, u);
        }
        st.Bookings[id] = new TrialBooking { Day = day, Unyo = u };
        Note($"{id} の試運転を予約（{DateText(day)} 運行{u}）");
        RepinSets([id]);
        Save();
        return null;
    }

    // 予約の編成を、今日の試運転の運行に充当する（_lock の中。このあと FlushTrials を呼ぶ）
    private string? ApplyBooking(string id, string u)
    {
        var st = _state!;
        var s = S(id);
        if (st.Ferries.Keys.FirstOrDefault(f => _rail.DepotClash(u, f)) is { } ferry) return $"運行{u} は、回送の運行{ferry} と車庫で重なります";
        if (Effective().GetValueOrDefault(u) is { Count: > 0 } on && !on.Any(p => p.Set == id)) return $"運行{u} は {string.Join("+", Tokens(on))} が使っています";
        var (reason, returned) = (s.OutReason, s.Returned);
        // 返却の回送の日は、江ノ原に戻ったものとして充当する
        if (reason == ReturnRun) (s.OutReason, s.Returned) = (WaitHome, true);
        if (SetManualCore(u, id, ByRollingStock) is { } bad) { (s.OutReason, s.Returned) = (reason, returned); return bad; }
        SyncTrials();
        return null;
    }

    /// <summary>日が変わったあと: 今日の予約を充当し、間に合わない予約は外す（_lock の中で、Build のあと）。</summary>
    private void ApplyBookings()
    {
        var st = _state!;
        ApplyFerryBookings();
        foreach (var id in st.Bookings.Where(kv => !CanBook(kv.Key, S(kv.Key)) && (kv.Value.Dropped.Length == 0 || kv.Value.Day + DroppedKeep < st.Day)).Select(kv => kv.Key).ToList()) st.Bookings.Remove(id);
        foreach (var (id, b) in st.Bookings.Where(kv => kv.Value.Dropped.Length == 0).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList())
        {
            var s = S(id);
            if (b.Day > st.Day) continue;
            var why = b.Day < st.Day ? "予約の日を過ぎたため"
                : s.OutReason == ReturnWait ? "返却の回送が決まっていないため"
                : TooEarly(id, s, st.Day, b.Unyo) ?? ApplyBooking(id, b.Unyo);
            if (why != null) Drop(id, b.Day, b.Unyo, why);
        }
        Save();
    }

    private void Drop(string id, int day, string unyo, string why)
    {
        _state!.Bookings[id] = new TrialBooking { Day = day, Unyo = unyo, Dropped = why };
        Note($"{id} の試運転の予約（{DateText(day)} 運行{unyo}）を外す: {why}");
    }

    /// <summary>予約できる日（Day は何日目か）。</summary>
    public sealed record BookDay(int Day, string Text);
    /// <summary>試運転の運行と、車庫を発車する時刻。</summary>
    public sealed record BookRun(string Unyo, string Dep);
    /// <summary>予約できる編成（か、予約を外した編成）1本。From は予約できる最初の日、FirstRuns はその日に選べる運行。Day は予約した日（なければ 0）。</summary>
    public sealed record BookSet(string Set, string Model, int Cars, string State, int Day, string Date, string Unyo, string Dropped, int From, IReadOnlyList<string> FirstRuns, int Last);

    public (IReadOnlyList<BookDay> Days, IReadOnlyList<BookRun> Runs, IReadOnlyList<BookSet> Sets) BookingView()
    {
        lock (_lock)
        {
            Refresh();
            var st = _state!;
            var runs = _rail.TrialUnyos().Select(u => new BookRun(u, _rail.TrialDeparture(u)?.ToString(@"hh\:mm") ?? "")).ToList();
            var sets = new List<BookSet>();
            foreach (var p in AllSets().Where(p => p.Set != null))
            {
                var id = p.Set!;
                var s = S(id);
                var b = st.Bookings.GetValueOrDefault(id);
                if (!CanBook(id, s))
                {
                    if (b is { Dropped.Length: > 0 }) // 予約できなくなった編成も、外した理由は出す
                        sets.Add(new BookSet(id, p.Model, p.Cars, s.OutReason != null && s.OutUntil > 0 ? StateText(s.OutReason) : "運用", 0, "", "",
                            $"{DateText(b.Day)} 運行{b.Unyo} の予約を外しました: {b.Dropped}", 1, [], 0));
                    continue;
                }
                var from = FirstBookDay(id, s);
                var first = runs.Where(r => TooEarly(id, s, from, r.Unyo) == null
                    && (from != st.Day || _clock.Now is not { } now || _rail.TrialDeparture(r.Unyo) is not { } dep || now < dep)).Select(r => r.Unyo).ToList();
                var booked = b is { Dropped.Length: 0 };
                sets.Add(new BookSet(id, p.Model, p.Cars, StateText(s.OutReason), booked ? b!.Day : 0, booked ? DateText(b!.Day) : "", booked ? b!.Unyo : "",
                    b is { Dropped.Length: > 0 } ? $"{DateText(b.Day)} 運行{b.Unyo} の予約を外しました: {b.Dropped}" : "", from, first, LastBookDay(id, s)));
            }
            var days = Enumerable.Range(st.Day, ListDays).Select(d => new BookDay(d, DateText(d))).ToList();
            // 予約した編成を日付・発車時刻の順に並べ、予約のない編成はそのあとに編成番号の順で並べる
            string Dep(BookSet x) => runs.FirstOrDefault(r => r.Unyo == x.Unyo)?.Dep ?? "";
            return (days, runs, sets.OrderBy(x => x.Day == 0).ThenBy(x => x.Day).ThenBy(Dep, StringComparer.Ordinal)
                .ThenBy(x => x.Set, StringComparer.Ordinal).ToList());
        }
    }
}

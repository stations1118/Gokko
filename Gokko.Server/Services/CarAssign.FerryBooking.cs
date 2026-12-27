namespace Gokko.Server.Services;

/// <summary>
/// 検査の回送（送り込み・返却）の予約。編成ごとに日付と回送の運行を前もって決めておく。
/// ・予約した日になったら（当日の予約ならすぐ）回送に充てる。予約日より前には、自動で回送に充てない。予約のある運行は、ほかの編成に自動で充てない
/// ・送り込みは、送り込み待ちと、重要部・全般検査が近い編成。予約日の前日までは運用に入り、予約日は送り込みだけに使う。検査の期限を過ぎる日は選べない
/// ・返却は、返却待ちの編成と、線区の外で検査中・試運転待ちの編成（出場と検車区の側の試運転の見込みより後の日）
/// ・成り立たなくなった予約は外して、理由を残す（そのあとは今までどおり自動で充てる）
/// </summary>
public sealed partial class CarAssign
{
    internal sealed class FerryBooking
    {
        public int Day { get; set; }
        public string Unyo { get; set; } = "";
        public bool Outbound { get; set; }
        /// <summary>予約を外した理由（外していなければ ""）。</summary>
        public string Dropped { get; set; } = "";
    }

    /// <summary>画面の日付の一覧の日数（返却は出場の見込みから BookDays 日分なので、全般検査の入場中でも足りる長さ）。</summary>
    private const int ListDays = 60;
    /// <summary>外した予約の理由を残しておく日数。</summary>
    private const int DroppedKeep = 7;

    private static string FerryName(bool outbound) => outbound ? SendRun : ReturnRun;

    private FerryBooking? ActiveFerryBooking(string id) => _state!.FerryBookings.GetValueOrDefault(id) is { Dropped.Length: 0 } b ? b : null;

    /// <summary>送り込みを予約した日（なければ 0）。</summary>
    private int SendBookDay(string id) => ActiveFerryBooking(id) is { Outbound: true } b ? b.Day : 0;

    /// <summary>返却を予約した日（なければ 0）。</summary>
    private int ReturnBookDay(string id) => ActiveFerryBooking(id) is { Outbound: false } b ? b.Day : 0;

    /// <summary>その日の回送を、ほかの編成が予約しているか。</summary>
    private bool Reserved(string unyo, int day, string id) =>
        _state!.FerryBookings.Any(kv => kv.Key != id && kv.Value.Dropped.Length == 0 && kv.Value.Day == day && (kv.Value.Unyo == unyo || _rail.DepotClash(unyo, kv.Value.Unyo)));

    // 返却を予約できる最初の日（出場して検車区の側の試運転が済む見込みの、次の日）。予約できない編成は null
    private int? FirstReturnDay(string id, SetState s)
    {
        var st = _state!;
        if (FerryCount(false) == 0 || ShopOf(id) == Depot) return null;
        var rule = _day.Inspect.GetValueOrDefault(s.MajorKind) ?? _day.Inspect.GetValueOrDefault(Major) ?? new(90, 14, 14);
        return s.OutReason switch
        {
            ReturnWait => st.Day,
            Major or Overhaul when s.OutUntil > st.Day => s.OutUntil + 1,
            SendRun => st.Day + 1 + Math.Max(1, rule.Out) + 1,
            _ when IsWait(s.OutReason) && TrialAt(id, s).Length > 0 => st.Day + 1,
            _ => null,
        };
    }

    // 送り込みを予約できる日の幅。予約できない編成は null
    private (int From, int Last)? SendDays(string id, SetState s)
    {
        var st = _state!;
        if (FerryCount(true) == 0) return null;
        var limit = s.MajorDay - 1; // 翌日に入場するので、期限の前の日まで
        if (s.OutReason == SendWait && s.OutUntil > st.Day) return (st.Day, Math.Max(limit, st.Day + 1));
        if (s.OutReason is Repair or Rest || s.OutUntil > st.Day && s.OutReason != Monthly) return null; // 休車・修繕は、終わったあとに試運転がある
        var early = s.Early is Major or Overhaul;
        var from = Math.Max(early ? st.Day : s.MajorDay - MajorEarly, s.OutUntil > st.Day ? s.OutUntil : st.Day);
        if (from == st.Day && !CanSend(id)) from++;
        return from <= limit && from < st.Day + BookDays ? (from, limit) : null;
    }

    /// <summary>回送を予約・変更する（unyo が空なら予約を取り消す）。day は何日目か。返すのは、だめなときの理由（よければ null）。</summary>
    public string? BookFerry(string? set, int day, string? unyo)
    {
        List<string> gone = [];
        string? err;
        lock (_lock)
        {
            err = BookFerryCore(set, day, unyo, gone);
            if (err == null) { SyncFerries(); Save(); }
        }
        if (gone.Count > 0) FerryCanceled?.Invoke(gone);
        FlushTrials();
        return err;
    }

    private string? BookFerryCore(string? set, int day, string? unyo, List<string> gone)
    {
        Refresh();
        EnsureExtra();
        var st = _state!;
        if (FindSet(set) is not { } id) return $"「{set}」は編成の表にない編成番号です";
        var s = S(id);
        if (string.IsNullOrWhiteSpace(unyo))
        {
            if (!st.FerryBookings.Remove(id, out var had)) return $"{id} の予約はありません";
            Note($"{id} の{FerryName(had.Outbound)}の予約を取り消し");
            RecheckTrial(id, $"{FerryName(had.Outbound)}の予約を取り消したため");
            RepinSets([id]);
            return null;
        }
        var u = Gokko.Common.Unyo.Normalize(unyo) ?? unyo.Trim();
        if (_rail.Ferries.FirstOrDefault(f => f.Unyo == u) is not { } ferry) return $"運行{unyo} は検査の回送ではありません";
        var outbound = ferry.Outbound;
        var range = outbound ? SendDays(id, s) is { } o ? (o.From, Last: Math.Min(o.Last, st.Day + BookDays - 1)) : ((int From, int Last)?)null
            : FirstReturnDay(id, s) is { } r ? (r, r + BookDays - 1) : null;
        if (range is not { } days) return $"{id} は{FerryName(outbound)}を予約できません";
        if (day < days.From || day > days.Last) return $"{id} はその日の{FerryName(outbound)}を予約できません";
        if (day == st.Day)
        {
            var had = st.FerryBookings.GetValueOrDefault(id);
            if (SetFerryCore(id, u, gone) is { } bad) { if (had != null) st.FerryBookings[id] = had; return bad; }
            RecheckTrial(id, "返却の回送を変えたため");
            return null;
        }
        if (Reserved(u, day, id)) return $"{DateText(day)}の運行{u} は、ほかの編成が予約しているか、予約した回送と{RailData.FerryDepotStop}で重なります";
        if (st.Bookings.Values.Any(b => b.Dropped.Length == 0 && b.Day == day && _rail.DepotClash(b.Unyo, u)))
            return $"{DateText(day)}の運行{u} は、予約した試運転と{RailData.FerryDepotStop}で重なります";
        var before = st.FerryBookings.GetValueOrDefault(id);
        st.FerryBookings[id] = new FerryBooking { Day = day, Unyo = u, Outbound = outbound };
        // 週予定の範囲の日は、その日に送り込めるかを週予定で確かめる（泊まりの運用などで車庫に戻らない日は断る）
        if (outbound && day - st.Day <= 6 && !BuildWeek().Rows.Any(r => r.Set == id && r.Cells[day - st.Day].Text.Contains(SendRun)))
        {
            if (before != null) st.FerryBookings[id] = before;
            else st.FerryBookings.Remove(id);
            return $"{id} は、{DateText(day)}は運用や検査の都合で送り込めません";
        }
        Note($"{id} の{FerryName(outbound)}を予約（{DateText(day)} 運行{u}）");
        RecheckTrial(id, "返却の予約を変えたため");
        RepinSets([id]);
        return null;
    }

    // 返却の予約を変えた・外したあと、合わなくなった試運転の予約を外す
    private void RecheckTrial(string id, string why)
    {
        if (_state!.Bookings.GetValueOrDefault(id) is not { Dropped.Length: 0 } b) return;
        var s = S(id);
        if (!CanBook(id, s) || TooEarly(id, s, b.Day, b.Unyo) != null) Drop(id, b.Day, b.Unyo, why);
    }

    private void DropFerry(string id, FerryBooking b, string why)
    {
        _state!.FerryBookings[id] = new FerryBooking { Day = b.Day, Unyo = b.Unyo, Outbound = b.Outbound, Dropped = why };
        foreach (var pin in _state.WeekPlan.Values) pin.Remove(id); // 予約の「送り込み」などが週予定に残らないようにする（記録は呼び出し元）
        Note($"{id} の{FerryName(b.Outbound)}の予約（{DateText(b.Day)} 運行{b.Unyo}）を外す: {why}");
        RecheckTrial(id, $"{FerryName(b.Outbound)}の予約を外したため");
    }

    // 編成の表から消えた編成の予約（回送・試運転）は消す
    private bool RemoveUnknownBookings()
    {
        var st = _state!;
        var known = AllSets().Select(p => p.Set!).ToHashSet();
        var gone = st.FerryBookings.Keys.Concat(st.Bookings.Keys).Where(id => !known.Contains(id)).Distinct().ToList();
        foreach (var id in gone) { st.FerryBookings.Remove(id); st.Bookings.Remove(id); }
        return gone.Count > 0;
    }

    /// <summary>成り立たなくなった先の日の予約を外す（_lock の中で。今日の分は、充てるとき（ApplyFerryBookings）に見る）。</summary>
    private void CheckFerryBookings()
    {
        var st = _state!;
        if (st.FerryBookings.Count == 0) return;
        var changed = RemoveUnknownBookings();
        foreach (var (id, b) in st.FerryBookings.Where(kv => kv.Value.Dropped.Length == 0 && kv.Value.Day > st.Day).ToList())
        {
            var s = S(id);
            string? why = null;
            if (!_rail.Ferries.Any(f => f.Unyo == b.Unyo && f.Outbound == b.Outbound)) why = $"運行{b.Unyo} の回送がなくなったため";
            else if (b.Outbound)
            {
                if (s.OutReason == SendRun || s.OutReason is Major or Overhaul) { st.FerryBookings.Remove(id); changed = true; continue; }
                if (IsWait(s.OutReason) || s.OutReason is Approval or Repair or Rest || s.OutReason != SendWait && s.OutUntil > b.Day) why = $"{StateText(s.OutReason!)}のため";
                else if (s.OutReason != SendWait && b.Day > s.MajorDay - 1) why = "検査の期限を過ぎるため";
            }
            else
            {
                if (s.OutReason == ReturnRun) { st.FerryBookings.Remove(id); changed = true; continue; }
                if (FirstReturnDay(id, s) is not { } from) why = "返却を待つ編成でなくなったため";
                else if (b.Day < from) why = "出場が予約の日に間に合わないため";
            }
            if (why == null) continue;
            DropFerry(id, b, why);
            changed = true;
        }
        if (changed) { RepinSets([]); Save(); }
    }

    /// <summary>日が変わったあと: 今日の予約を回送に充てる。充てられない予約は外す（_lock の中で、Build のあと）。</summary>
    private void ApplyFerryBookings()
    {
        var st = _state!;
        RemoveUnknownBookings();
        foreach (var id in st.FerryBookings.Where(kv => kv.Value.Dropped.Length > 0 && kv.Value.Day + DroppedKeep < st.Day).Select(kv => kv.Key).ToList())
            st.FerryBookings.Remove(id);
        foreach (var (id, b) in st.FerryBookings.Where(kv => kv.Value.Dropped.Length == 0 && kv.Value.Day <= st.Day).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList())
        {
            if (st.Ferries.GetValueOrDefault(b.Unyo) == id) { st.FerryBookings.Remove(id); continue; } // 日の切り替えで充てた
            var s = S(id);
            var ready = b.Outbound ? s.OutReason == SendWait || CanSend(id) : s.OutReason == ReturnWait;
            var why = b.Day < st.Day ? "予約の日を過ぎたため"
                : !ready ? (b.Outbound ? "車庫から出せないため" : "返却の準備ができていないため")
                : SetFerryCore(id, b.Unyo, []);
            if (why != null) DropFerry(id, b, why);
        }
        SyncFerries();
        Save();
    }

    /// <summary>回送を予約できる編成（か、予約を外した編成）1本。From〜Last が予約できる日（From が Last より後なら予約できない）。Day は予約した日（なければ 0）。</summary>
    public sealed record FerryBookSet(string Set, string Model, int Cars, string State, bool Outbound, int Day, string Date, string Unyo, string Dropped, int From, int Last);
    /// <summary>回送の運行と、発車の時刻。</summary>
    public sealed record FerryBookRun(string Unyo, bool Outbound, string Dep);

    public (IReadOnlyList<BookDay> Days, IReadOnlyList<FerryBookRun> Runs, IReadOnlyList<FerryBookSet> Sets) FerryBookingView()
    {
        lock (_lock)
        {
            Refresh();
            var st = _state!;
            var runs = _rail.Ferries.Select(f => new FerryBookRun(f.Unyo, f.Outbound, f.Dep.ToString(@"hh\:mm"))).ToList();
            var sets = new List<FerryBookSet>();
            foreach (var p in AllSets().Where(p => p.Set != null))
            {
                var id = p.Set!;
                var s = S(id);
                var b = st.FerryBookings.GetValueOrDefault(id);
                var send = SendDays(id, s);
                var back = FirstReturnDay(id, s);
                if (b == null && send == null && back == null) continue;
                var booked = b is { Dropped.Length: 0 };
                // 返却は先に決めるので、送り込みより先に見る（検査中の編成は送り込みを予約できない）
                var outbound = booked ? b!.Outbound : back == null && (send != null || b!.Outbound);
                var (from, last) = outbound ? send is { } o ? (o.From, Math.Min(o.Last, st.Day + BookDays - 1)) : (1, 0) : back is { } r ? (r, r + BookDays - 1) : (1, 0);
                var state = s.OutReason != null && s.OutUntil > 0 ? StateText(s.OutReason) : "運用";
                sets.Add(new FerryBookSet(id, p.Model, p.Cars, state, outbound, booked ? b!.Day : 0, booked ? DateText(b!.Day) : "", booked ? b!.Unyo : "",
                    b is { Dropped.Length: > 0 } ? $"{DateText(b.Day)} 運行{b.Unyo} の予約を外しました: {b.Dropped}" : "", from, last));
            }
            var days = Enumerable.Range(st.Day, ListDays).Select(d => new BookDay(d, DateText(d))).ToList();
            // 予約した編成を日付・発車時刻の順に並べ、予約のない編成はそのあとに送り込み・返却の順で並べる
            string Dep(FerryBookSet x) => runs.FirstOrDefault(r => r.Unyo == x.Unyo)?.Dep ?? "";
            return (days, runs, sets.OrderBy(x => x.Day == 0).ThenBy(x => x.Day).ThenBy(Dep, StringComparer.Ordinal)
                .ThenBy(x => !x.Outbound).ThenBy(x => x.Set, StringComparer.Ordinal).ToList());
        }
    }
}

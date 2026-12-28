namespace Gokko.Server.Services;

/// <summary>
/// 車両部の画面（sharyo.html）で使う、車両の割り当ての操作。
/// ・検査を手で早める: 次にその編成が車庫で夜を越すときに入場させる（輪の途中なら、車庫に戻る夜まで待つ）
/// ・次の日の計画: 車庫で夜を越す運行（交換点の運行と、夜に車庫へ戻る運行）の次の日に、どの編成を出すかを決める。
///   車庫に余っている編成を、交換点でない日に輪へ入れられる。輪から来るはずだった編成は車庫に残る
/// ・手で決める（今日の差し替え）は SetManual。特発臨に充てた編成は SetRinji（CarAssign.Rinji.cs）
/// </summary>
public sealed partial class CarAssign
{
    public const string ByDispatcher = "司令";
    public const string ByRollingStock = "車両部";

    /// <summary>早められる検査。</summary>
    public static readonly string[] EarlyKinds = [Monthly, Major, Overhaul];

    /// <summary>検査を手で早める（kind が空なら取り消す）。返すのは、だめなときの理由（よければ null）。</summary>
    public string? SetEarly(string? set, string? kind)
    {
        lock (_lock)
        {
            Refresh();
            var id = AllSets().FirstOrDefault(p => string.Equals(p.Set, set?.Trim(), StringComparison.OrdinalIgnoreCase))?.Set;
            if (id == null) return $"「{set}」は編成の表にない編成番号です";
            var s = S(id);
            if (string.IsNullOrWhiteSpace(kind))
            {
                if (string.IsNullOrEmpty(s.Early)) return $"{id} は検査を早めていません";
                Note($"{id} の{s.Early}を早めるのを取り消し");
                s.Early = null;
            }
            else
            {
                kind = kind.Trim();
                if (!EarlyKinds.Contains(kind)) return $"「{kind}」は早められる検査ではありません（{string.Join("・", EarlyKinds)}）";
                if (kind != Monthly && kind != s.MajorKind) return $"{id} の次の大きな検査は{s.MajorKind}です";
                if (s.OutUntil > 0) return $"{id} は{StateText(s.OutReason)}です";
                s.Early = kind;
                if (kind != Monthly && ActiveFerryBooking(id) is { Outbound: true } booked) DropFerry(id, booked, "検査を早めたため");
                foreach (var (u, sets) in _state!.Plan.Where(kv => kv.Value.Contains(id)).ToList()) _state.Plan.Remove(u);
                Note($"{id} の{kind}を早める（次に車庫で夜を越すときに入場）");
            }
            Save();
            return null;
        }
    }

    /// <summary>次の日の1運行の見込み。</summary>
    public sealed record TomorrowRow(string Unyo, string From, string Carry, bool CanPlan, string Plan, string Why, string Week = "");

    /// <summary>
    /// 次の日の見込み（輪のある運行ごと）: どの運行から来るか・輪のとおりなら来る編成・計画を決められるか・決めた計画。
    /// 計画を決められるのは、前の日の運行が車庫で夜を越すとき（交換点・夜に車庫へ戻る運行）だけ。
    /// </summary>
    public IReadOnlyList<TomorrowRow> Tomorrow()
    {
        lock (_lock)
        {
            Refresh();
            EnsureExtra();
            var st = _state!;
            var eff = Night();
            var rows = new List<TomorrowRow>();
            foreach (var c in _day.Cycle.Values.Where(c => c.Next.Length > 0).OrderBy(c => c.Next, Gokko.Common.Unyo.Comparer))
            {
                var parts = eff.GetValueOrDefault(c.Unyo) ?? [];
                var sets = string.Join("+", parts.Select(p => p.Set ?? p.Model));
                var carry = c.Exchange ? "車庫から（交換点）" : sets.Length == 0 ? "－" : sets;
                var can = c.Exchange || c.DepotNight;
                rows.Add(new TomorrowRow(c.Next, "運行" + c.Unyo, carry, can,
                    st.Plan.TryGetValue(c.Next, out var pl) ? string.Join("+", (Parse(pl) ?? []).Select(p => p.Set ?? p.Model)) : "",
                    can ? "" : "前の日の運行が車庫で夜を越さないので、車庫で入れ替えられません",
                    string.Join("+", st.Week.Where(w => w.Day == st.Day + 1 && w.Unyo == c.Next).Select(w => w.Set))));
            }
            return rows;
        }
    }

    /// <summary>
    /// 次の日の計画を決める（text が空なら取り消す）。text は「4321F」「4506F+4310F」のように編成番号を + でつなぐ（編成番号のない長野車は「4300形」のように形式で書く）。
    /// 返すのは、だめなときの理由（よければ null）。
    /// </summary>
    public string? SetPlan(string? unyo, string? text)
    {
        if (Gokko.Common.Unyo.Normalize(unyo) is not { } u) return "運行番号を入れてください";
        lock (_lock)
        {
            Refresh();
            EnsureExtra();
            var st = _state!;
            if (string.IsNullOrWhiteSpace(text))
            {
                if (!st.Plan.Remove(u)) return $"運行{u} の計画はありません";
                Note($"運行{u} の次の日の計画を取り消し");
                Save();
                return null;
            }
            var prev = _day.Cycle.Values.FirstOrDefault(c => c.Next == u);
            if (prev == null) return $"運行{u} は輪にない運行番号です（計画を決められるのは、輪のある運行だけです）";
            if (!prev.Exchange && !prev.DepotNight) return $"運行{u} の前の日の運行{prev.Unyo} は車庫で夜を越さないので、車庫で入れ替えられません";
            var byId = AllSets().Where(p => p.Set != null).ToDictionary(p => p.Set!, StringComparer.OrdinalIgnoreCase);
            var ids = new List<string>();
            var parts = new List<CarPart>();
            foreach (var raw in text.Normalize(System.Text.NormalizationForm.FormKC).Split('+'))
            {
                var item = System.Text.RegularExpressions.Regex.Replace(raw.Trim(), @"\(\d+\)$", "").Trim();
                if (item.Length == 0) continue;
                if (byId.TryGetValue(item, out var p)) ids.Add(p.Set!);
                else if (Literals().FirstOrDefault(l => l.Model == item) is not { } lit) return $"「{item}」は編成の表にない編成番号です";
                else if (IsNagano(lit)) p = lit;
                else return $"{TableOf(u)} の運行に {item} は入れられません";
                parts.Add(p);
            }
            if (parts.Count == 0) return "編成番号を入れてください";
            if (ids.Distinct().Count() != ids.Count) return "同じ編成を2回入れています";
            var eff = Night();
            foreach (var id in ids)
            {
                var s = S(id);
                if (s.OutUntil > 0 && s.OutReason is Rest or Trial) return $"{id} は、休車明けの試運転が済むまで運用に入れられません";
                if (s.OutUntil > 0 && (s.OutReason is Repair or Major or Overhaul or Approval || IsWait(s.OutReason) || IsFerryState(s.OutReason))) return $"{id} は{StateText(s.OutReason)}です。終わったあと、試運転と承認が済むまで運用に入れられません";
                if (s.OutUntil > st.Day + 1) return $"{id} は{s.OutReason}中です（{DateText(s.OutUntil - 1)}まで）";
                if (!string.IsNullOrEmpty(s.Early)) return $"{id} は{s.Early}を早めています（次の夜に入場します）";
                if (SendBookDay(id) is > 0 and var booked && st.Day + 1 + _day.NightsAway(u) >= booked) return $"{id} は{DateText(booked)}の送り込みを予約しています";
                // 今夜 車庫にいる編成だけ（今日走っていない・今日の運行が車庫で夜を越す）
                foreach (var o in eff.Where(kv => kv.Value.Any(p => p.Set == id)).Select(kv => kv.Key))
                    if (_day.Cycle.GetValueOrDefault(o) is { } oc && oc.Next.Length > 0 && !oc.Exchange && !oc.DepotNight)
                        return $"{id} は運行{o} で走っていて、今夜は車庫に戻りません";
                if (st.Plan.FirstOrDefault(kv => kv.Key != u && kv.Value.Contains(id)).Key is { } other)
                    return $"{id} は運行{other} の計画に入れています";
            }
            st.Plan[u] = Tokens(parts);
            Note($"運行{u} の次の日の計画: {string.Join("+", parts.Select(p => p.Set ?? p.Model))}");
            Save();
            return null;
        }
    }
}

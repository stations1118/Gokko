using System.Text;

namespace Gokko.Server.Services;

/// <summary>
/// 出庫の特発臨に充てた編成。
/// ・特発臨は運行番号を持たないので、編成を特発臨に持たせる。後運用をたどって所定の列車につながったら、その運行は、そこから先を特発臨の編成で走る
///   （1460 を新野崎で打ち切り、江原検から 回1561 を出して 1561 につなぐと、運行60 は 1561 から新しい編成になる）
/// ・それより前の列車と、車庫へ戻す特発臨（回1460 など、元の列車から立てたもの）は、朝からの編成のまま
/// ・次の日へは、夜に走っている編成（特発臨の編成）を輪へつなぐ。入れ替えて外した編成は車庫に戻る
/// ・ロープレ時刻を設定すると特発臨が消えるので、次の日にしたあとで消す。サーバーの再起動では残す（CarDays.json）
/// </summary>
public sealed partial class CarAssign
{
    /// <summary>出庫の特発臨と充てた編成。Trains は、特発臨から後運用をたどった列番（特発臨が先頭）。Unyo・From は、つながった所定の運行と、そこで最初に走る列番。</summary>
    public sealed class RinjiCars
    {
        public string Number { get; set; } = "";
        /// <summary>出庫した車庫（前の版の記録では空）。</summary>
        public string Depot { get; set; } = "";
        public List<string> Parts { get; set; } = new();
        public List<string> Trains { get; set; } = new();
        public string? Unyo { get; set; }
        public string? From { get; set; }
    }

    private readonly HashSet<string> _rinjiSeen = new();  // この起動で受け取った特発臨（取り消されたら外す。再起動の前のものは外さない）
    private readonly HashSet<string> _rinjiEnded = new(); // 前の日に使い終わった特発臨（［次の日へ］のあとも一覧に残っているもの）

    /// <summary>特発臨を立てた・取り消した・後運用を差し替えたとき: 出庫の特発臨の一覧を受け取る。</summary>
    public void SyncRinji(IReadOnlyList<RinjiCars> live)
    {
        lock (_lock)
        {
            Refresh();
            var st = _state!;
            _rinjiEnded.IntersectWith(live.Select(r => r.Number)); // 取り消したあと、次の日に同じ列番で立て直したものは新しい特発臨
            live = live.Where(r => !_rinjiEnded.Contains(r.Number)).ToList();
            static string Key(IEnumerable<RinjiCars> l) => string.Join("/", l.Select(r => $"{r.Number}:{string.Join("+", r.Parts)}:{r.Unyo}:{r.From}:{string.Join(",", r.Trains)}"));
            var before = Key(st.Rinji);
            st.Rinji.RemoveAll(r => _rinjiSeen.Contains(r.Number) || live.Any(l => l.Number == r.Number));
            st.Rinji.AddRange(live);
            _rinjiSeen.UnionWith(live.Select(r => r.Number));
            if (Key(st.Rinji) != before) Save();
        }
    }

    /// <summary>特発臨をすべて消したとき（ロープレ時刻の設定）。次の日にするなら、先に次の日へつないでから消す。</summary>
    public void ClearRinji()
    {
        lock (_lock)
        {
            Refresh();
            _rinjiSeen.Clear();
            _rinjiEnded.Clear();
            // ロープレ時刻の設定は、後運用の差し替えも消す。解除では残す（このあと翌朝の時刻を設定すると、次の日へのつなぎに使う）
            var turns = _clock.Now != null && _state!.Turns.Count > 0;
            if (_clock.Now != null) { _turnSeen.Clear(); _turnEnded.Clear(); }
            if (_state!.Rinji.Count == 0 && !turns) return;
            _state.Rinji.Clear();
            if (turns) _state.Turns.Clear();
            Save();
        }
    }

    // 次の日にした・1日目からやり直した: その日の特発臨は使い終わった（_lock の中で）
    private void EndRinji(DayState st)
    {
        _rinjiEnded.UnionWith(st.Rinji.Select(r => r.Number).Where(_rinjiSeen.Contains));
        st.Rinji.Clear();
        EndTurns(st);
    }

    /// <summary>長野区（新長野公園の近くの車庫。線区の外）。出庫の特発臨には、長野区の車両（表「長般-6」に書いた車両）を充てる。</summary>
    public const string NaganoDepot = "長野区";
    private const string NaganoTable = "長般-6";

    /// <summary>長野区から出せる車両: 編成番号のあるもの（表「長野6連」など）の分類と、編成番号のないもの（両数・形式の順）。</summary>
    public (IReadOnlyList<string> Pools, IReadOnlyList<CarPart> Literals) NaganoCars()
    {
        lock (_lock)
        {
            Refresh();
            var names = NaganoNames();
            return (names.Where(_tables.Sets.ContainsKey).ToList(), Literals().Where(p => names.Contains($"[{p.Model} {p.Cars}両]")).ToList());
        }
    }

    // 長野車の分類（表「長般-6」）からたどれる表と [形式 N両]
    private HashSet<string> NaganoNames()
    {
        var names = new HashSet<string>();
        void Walk(string table)
        {
            if (!_tables.Rules.TryGetValue(table, out var list)) return;
            foreach (var x in list.SelectMany(o => o.Body.Split('+')).Select(x => x.Trim()))
                if (names.Add(x)) Walk(x);
        }
        Walk(NaganoTable);
        return names;
    }

    /// <summary>
    /// 出庫の特発臨に充てた編成を、車両部か司令（by）が変える。両数は変えられない（ダイヤの両数・併結の相手が決まっているため）。text は「4506F+4310F」。
    /// apply は、特発臨の側（TokuhatsuRinji）の編成を変える（サーバーの再起動で特発臨の一覧がなくなっていれば、ここの記録だけを変える）。
    /// 返すのは、だめなときの理由（よければ null）。
    /// </summary>
    public string? SetRinji(string? number, string? text, Action<string, List<string>> apply, string by = ByRollingStock)
    {
        var n = RailData.NormalizeTrain(number);
        List<string> parts;
        lock (_lock)
        {
            Refresh();
            if (_state!.Rinji.FirstOrDefault(r => r.Number == n) is not { } r) return $"{n} は、編成を充てた特発臨ではありません";
            var (checkedParts, cars, bad) = CheckRinji(r.Depot, (text ?? "").Split('+'), r);
            if (checkedParts == null) return bad;
            if (Parse(r.Parts)?.Sum(p => p.Cars) is { } was && was != cars) return $"特発臨 {n} は{was}両です（{string.Join("+", checkedParts)} は{cars}両）";
            r.Parts = parts = checkedParts;
            Note($"特発臨 {n} の編成を {string.Join("+", parts)} にする（{by}）");
            Save();
        }
        apply(n, parts);
        return null;
    }

    /// <summary>特発臨の側の編成も合わせて変える。</summary>
    public string? SetRinji(string? number, string? text, TokuhatsuRinji rinji, string by) =>
        SetRinji(number, text, (n, sets) => { rinji.ChangeSets(n, sets); SyncRinji(rinji.DepotCars()); }, by);

    /// <summary>
    /// 特発臨 number を走る車両の決め方: 編成を充てた出庫の特発臨（そこからつながった列車も）なら Rinji にその列番、元の列車から立てた特発臨なら Unyo に元の運行。
    /// source は元の運行（TokuhatsuRinji.SourceUnyo）。両数だけで立てた出庫・解放は、充てた編成がないので null。
    /// </summary>
    public (string? Rinji, string? Unyo, bool Nagano, IReadOnlyList<string> Parts)? RinjiSource(string number, string? source)
    {
        lock (_lock)
        {
            Refresh();
            if (_state!.Rinji.FirstOrDefault(r => r.Trains.Contains(number)) is { } r) return (r.Number, null, r.Depot == NaganoDepot, Names(Parse(r.Parts) ?? []));
            return Gokko.Common.Unyo.Normalize(source) is { } u ? (null, u, false, Names(Of(u)?.Parts ?? [])) : null;
        }
        static IReadOnlyList<string> Names(IReadOnlyList<CarPart> parts) => parts.Select(p => p.Set ?? p.Model).ToList();
    }

    /// <summary>司令が、特発臨を走る車両を変える（変えるものは RinjiSource）。返すのは、変えたもの（「特発臨 9688」「運行60」）か、だめなときの理由。</summary>
    public (string? Changed, string? Error) SetRinjiCars(string? number, string? text, TokuhatsuRinji rinji)
    {
        var n = RailData.NormalizeTrain(number);
        if (string.IsNullOrWhiteSpace(text)) return (null, "充当する編成を選んでください");
        if (!rinji.Numbers().Contains(n) || RinjiSource(n, rinji.SourceUnyo(n)) is not { } s) return (null, $"{n} は、編成を変えられる特発臨ではありません");
        var error = s.Rinji != null ? SetRinji(s.Rinji, text, rinji, ByDispatcher) : SetManual(s.Unyo, text, ByDispatcher);
        return error != null ? (null, error) : (s.Rinji != null ? RinjiPrefix + s.Rinji : "運行" + s.Unyo, null);
    }

    /// <summary>編成を充てた出庫の特発臨（列番・つながった運行・充てた車両。画面の入力の枠に入れる値）。</summary>
    public IReadOnlyList<(string Number, string? Unyo, string? From, bool Nagano, IReadOnlyList<string> Parts)> RinjiView()
    {
        lock (_lock)
        {
            Refresh();
            return _state!.Rinji.Select(r => (r.Number, r.Unyo != null && r.From != null ? RinjiUnyo(r) : null, r.From, r.Depot == NaganoDepot,
                (IReadOnlyList<string>)(Parse(r.Parts) ?? []).Select(p => p.Set ?? p.Model).ToList())).ToList();
        }
    }

    /// <summary>特発臨に充てる編成を確かめる（depot は出庫する車庫。「4321F」「4506F」「4310F」。編成番号のない車両は形式）。走行中・検査中・ほかの特発臨の編成は断る。change は、充てた編成を変える特発臨（今の編成は残せる）。</summary>
    public (List<string>? Parts, int Cars, string? Error) CheckRinji(string depot, IReadOnlyList<string> items, RinjiCars? change = null)
    {
        lock (_lock)
        {
            Refresh();
            EnsureExtra();
            var sets = AllSets().ToDictionary(p => p.Set!, StringComparer.OrdinalIgnoreCase);
            var nagano = depot == NaganoDepot;
            var (pools, literals) = nagano ? NaganoCars() : ([], Literals());
            var own = pools.SelectMany(t => _tables.Sets[t]).Select(p => p.Set!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var parts = new List<CarPart>();
            foreach (var raw in items)
            {
                var item = (raw ?? "").Normalize(NormalizationForm.FormKC).Trim();
                if (item.Length == 0) continue;
                if (nagano && sets.ContainsKey(item) && !own.Contains(item)) return (null, 0, $"{item} は{Depot}の編成なので、{NaganoDepot}からは出せません（{NaganoDepot}の車両を選んでください）");
                if (sets.TryGetValue(item, out var p)) parts.Add(p);
                else if (literals.FirstOrDefault(l => l.Model == item) is { } lit) parts.Add(lit);
                else if (nagano) return (null, 0, $"「{item}」は{NaganoDepot}の車両にありません");
                else return (null, 0, $"「{item}」は編成の表にない編成番号です");
            }
            if (parts.Count == 0) return (null, 0, "充当する編成を選んでください");
            var ids = parts.Where(p => p.Set != null).Select(p => p.Set!).ToList();
            if (ids.Distinct().Count() != ids.Count) return (null, 0, "同じ編成を2回入れています");
            var used = UsedBy();
            foreach (var id in ids.Where(id => change?.Parts.Contains(id) != true))
            {
                if (OutText(id) is { } o) return (null, 0, $"{id} は{o}です");
                if (used.TryGetValue(id, out var by)) return (null, 0, by.StartsWith(RinjiPrefix) ? $"{id} は{by} に充てています" : $"{id} は運行{by} で走行中です");
            }
            return (Tokens(parts), parts.Sum(p => p.Cars), null);
        }
    }

    private const string RinjiPrefix = "特発臨 ";

    // 使っている編成 → 運行番号か「特発臨 列番」（_lock の中で）
    private Dictionary<string, string> UsedBy()
    {
        var used = new Dictionary<string, string>();
        var live = LiveUnyos();
        foreach (var a in _byUnyo.Keys.Union(_manual.Keys).Where(live.Contains).Select(u => _manual.GetValueOrDefault(u) ?? _byUnyo[u]).OrderBy(a => a.Unyo, Gokko.Common.Unyo.Comparer))
            foreach (var p in a.Parts.Where(p => p.Set != null))
                used.TryAdd(p.Set!, a.Unyo);
        foreach (var r in _state!.Rinji)
            foreach (var id in r.Parts) used.TryAdd(id, RinjiPrefix + r.Number);
        return used;
    }

    // 特発臨で入れ替えた運行番号（後運用を差し替えた先の列車につながったら、その運行番号）
    private string RinjiUnyo(RinjiCars r) => _state!.Turns.GetValueOrDefault(r.From!, r.Unyo!);

    // 運行番号 → その日の終わりにその番号で走っている特発臨の編成（同じ運行を2回入れ替えたら、あとの列車のもの。_lock の中で）
    private Dictionary<string, RinjiCars> SwapsByUnyo() => _state!.Rinji.Where(r => r.Unyo != null && r.From != null)
        .GroupBy(RinjiUnyo).ToDictionary(g => g.Key, g => g.OrderBy(r => DepOf(r.From!)).Last());

    // 同じものを、編成が夜を越す運行で引く
    private Dictionary<string, RinjiCars> Swaps() => Moved(SwapsByUnyo(), Moves());

    // 列車の発車時刻（分。0時すぎは前の日の続きなので後ろに並べる）
    private int DepOf(string number)
    {
        var d = _rail.BaseDia.GetValueOrDefault(number) ?? _rail.DiaOf(number);
        var first = d?.Stops.FirstOrDefault();
        if (!TimeSpan.TryParse(first?.Dep ?? first?.Arr, out var t)) return 0;
        return (int)t.TotalMinutes + (t.TotalHours < 3 ? 1440 : 0);
    }

    /// <summary>
    /// その日の終わりの、運行ごとの車両（次の日へつなぐもの）。特発臨で入れ替えた運行は、入れ替えたあとの編成。
    /// 後運用を差し替えた運行は、行き先の運行に付け替える。
    /// </summary>
    private Dictionary<string, List<CarPart>> Night()
    {
        var d = Effective();
        foreach (var (u, r) in SwapsByUnyo())
            if (d.ContainsKey(u) && Parse(r.Parts) is { Count: > 0 } parts) d[u] = parts;
        return Moved(d, Moves());
    }

    // その日に走ったキロを、編成に足す。運行のキロは所定の列車の本数で分け、列車ごとに、その日その列車を走った編成に足す（_lock の中で）
    private void AddKm()
    {
        var turns = _state!.Turns;
        var swaps = _state.Rinji.Where(r => r.Unyo != null && r.From != null).GroupBy(RinjiUnyo)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => DepOf(r.From!)).ToList());
        var trains = _rail.BaseDia.Values.Where(t => t.Unyo != null).ToList();
        var count = trains.GroupBy(t => t.Unyo!).ToDictionary(g => g.Key, g => g.Count());
        var runs = trains.Select(t => (Unyo: turns.GetValueOrDefault(t.Number, t.Unyo!), Dep: DepOf(t.Number),
            Km: (_day.Cycle.GetValueOrDefault(t.Unyo!)?.Km ?? 0) / count[t.Unyo!])).ToLookup(x => x.Unyo);
        foreach (var (u, first) in Effective())
        {
            // 所定の列車がない運行（臨時列車など）は、輪の表のキロをそのまま足す
            var whole = count.ContainsKey(u) ? 0 : _day.Cycle.GetValueOrDefault(u)?.Km ?? 0;
            var legs = new List<(List<CarPart> Parts, int From)> { (first, int.MinValue) };
            foreach (var r in swaps.GetValueOrDefault(u) ?? [])
                if (Parse(r.Parts) is { Count: > 0 } p) legs.Add((p, DepOf(r.From!)));
            for (var i = 0; i < legs.Count; i++)
            {
                var to = i + 1 < legs.Count ? legs[i + 1].From : int.MaxValue;
                var km = (i == 0 ? whole : 0) + runs[u].Where(x => x.Dep >= legs[i].From && x.Dep < to).Sum(x => x.Km);
                if (km <= 0) continue;
                foreach (var p in legs[i].Parts.Where(p => p.Set != null)) S(p.Set!).Km += km;
            }
        }
    }

    /// <summary>列車に充てている車両: 出庫の特発臨と、その後運用の列車なら特発臨の編成、ほかは運行番号の割り当て。</summary>
    public CarAssignment? OfTrain(string? number, string? unyo)
    {
        var n = RailData.NormalizeTrain(number);
        lock (_lock)
        {
            Refresh();
            if (n.Length > 0 && _state!.Rinji.FirstOrDefault(r => r.Trains.Contains(n)) is { } r && Parse(r.Parts) is { Count: > 0 } parts)
                return new CarAssignment(r.Unyo ?? "", "特発臨", RinjiPrefix + r.Number, parts);
        }
        return Of(unyo);
    }

    /// <summary>同じ運番でも別の編成か（片方だけが、出庫の特発臨の編成で走る列車）。車両を交換した運行で、前の列車がまだ残っていても次を始められるように。</summary>
    public bool DifferentCars(string a, string b)
    {
        lock (_lock)
        {
            if (_state == null || _state.Rinji.Count == 0) return false;
            string? Of(string n) => _state.Rinji.FirstOrDefault(r => r.Trains.Contains(RailData.NormalizeTrain(n)))?.Number;
            return Of(a) != Of(b);
        }
    }

    // 特発臨で入れ替えた運行に、入れ替えたあとの編成の文を付ける（_lock の中で）
    private CarAssignment WithLater(CarAssignment a)
    {
        var later = _state!.Rinji.Where(r => r.Unyo != null && r.From != null && RinjiUnyo(r) == a.Unyo).OrderBy(r => DepOf(r.From!))
            .Select(r => (r, Parts: Parse(r.Parts))).Where(x => x.Parts is { Count: > 0 })
            .Select(x => $"{x.r.From} から {new CarAssignment("", "", "", x.Parts!).Text}").ToList();
        return later.Count == 0 ? a : a with { Later = string.Join("、", later) };
    }
}

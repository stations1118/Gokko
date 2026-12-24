namespace Gokko.Server.Services;

/// <summary>
/// 後運用の差し替え（TurnChanges）で、編成の行き先が変わった分。
/// ・差し替えたあとの列車は、つないだ列車の運行番号（UnyoOf）で、その編成が走る
/// ・運行の最後の列車を持っていった運行番号の編成が、その運行の終わりの場所で夜を越し、次の日はそこから輪へつなぐ
/// ・差し替えはメモリにしかないので、運行番号が変わった列車を CarDays.json に残す（再起動しても、次の日にするまで使う）
/// </summary>
public sealed partial class CarAssign
{
    private readonly HashSet<string> _turnSeen = new(); // この起動で差し替わった列車（取り消されたら外す。再起動の前のものは外さない）
    private Dictionary<string, string> _turnEnded = new(); // 前の日に使い終わった差し替え（［次の日へ］のあとも TurnChanges に残っているもの）

    /// <summary>後運用を差し替えた・取り消したとき: 運行番号が変わった列車を受け取る。</summary>
    public void SyncTurns()
    {
        lock (_lock)
        {
            Refresh();
            var st = _state!;
            // 使い終わったあとに取り消した・入れ直した差し替えは、また受け取る
            foreach (var (train, u) in _turnEnded.ToList())
                if (_rail.BaseDia.GetValueOrDefault(train) is not { } e || _rail.Turns.UnyoOf(e) != u) _turnEnded.Remove(train);
            var live = new Dictionary<string, string>();
            foreach (var d in _rail.BaseDia.Values)
                if (d.Unyo != null && _rail.Turns.UnyoOf(d) is { } u && u != d.Unyo && _turnEnded.GetValueOrDefault(d.Number) != u)
                    live[d.Number] = u;
            // 再起動の前の記録は残す。ただし、同じ運行番号を新しい差し替えで使うなら、古いほうは捨てる（2本の列車の連なりが同じ番号にならないように）
            var next = st.Turns.Where(kv => !_turnSeen.Contains(kv.Key) && !live.ContainsValue(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var (train, u) in live) next[train] = u;
            _turnSeen.UnionWith(live.Keys);
            if (next.Count == st.Turns.Count && !next.Except(st.Turns).Any()) return;
            st.Turns = next;
            Save();
        }
    }

    // 次の日にした・1日目からやり直した: その日の差し替えは使い終わった（_lock の中で）
    private void EndTurns(DayState st)
    {
        foreach (var (train, u) in st.Turns) _turnEnded[train] = u;
        st.Turns.Clear();
    }

    /// <summary>
    /// 行き先が変わる運行 → 編成が夜を越すことになる運行（どちらも運行番号。変わらない運行は入らない）。_lock の中で。
    /// 運行の最後の列車の運行番号が変わっていれば、その番号の編成が行く。車庫から出る列車へつないだだけのときは、
    /// 同じ番号が2つの運行の最後に残るので、つないだ先へ行き、行き先の空いた運行へは残った編成を回す。
    /// </summary>
    private Dictionary<string, string> Moves()
    {
        var turns = _state!.Turns;
        if (turns.Count == 0) return [];
        var ends = _rail.BaseDia.Values.Where(d => d.Unyo != null).GroupBy(d => d.Unyo!)
            .Select(g => (Unyo: g.Key, Label: turns.GetValueOrDefault(g.MaxBy(d => DepOf(d.Number))!.Number, g.Key)))
            .OrderBy(x => x.Unyo, Gokko.Common.Unyo.Comparer).ToList();
        var to = new Dictionary<string, string>();
        var taken = new HashSet<string>();
        foreach (var (v, u) in ends.Where(x => x.Label != x.Unyo))
            if (!to.ContainsKey(u) && taken.Add(v)) to[u] = v;
        foreach (var (v, u) in ends.Where(x => x.Label == x.Unyo))
            if (!to.ContainsKey(u) && taken.Add(v)) to[u] = v;
        var free = ends.Select(x => x.Unyo).Where(v => !taken.Contains(v)).ToList();
        foreach (var (u, v) in ends.Select(x => x.Unyo).Where(u => !to.ContainsKey(u)).ToList().Zip(free)) to[u] = v;
        return to.Where(kv => kv.Key != kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    // その行き先へ行く編成が、今走っている運行番号
    private static string SourceOf(string unyo, Dictionary<string, string> moves) => moves.FirstOrDefault(kv => kv.Value == unyo).Key ?? unyo;

    // 運行ごとの表を、行き先の運行番号に付け替える
    private static Dictionary<string, T> Moved<T>(Dictionary<string, T> byUnyo, Dictionary<string, string> moves)
    {
        if (moves.Count == 0) return byUnyo;
        var d = byUnyo.Where(kv => !moves.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (u, v) in moves)
            if (byUnyo.TryGetValue(u, out var x)) d[v] = x;
        return d;
    }

    // 差し替えで行き先が変わる運行に、「どの列車から どの運行へ」の文を付ける（_lock の中で）
    private CarAssignment WithTurn(CarAssignment a, Dictionary<string, string> moves)
    {
        if (!moves.TryGetValue(a.Unyo, out var v)) return a;
        var first = _state!.Turns.Where(kv => kv.Value == a.Unyo && _rail.BaseDia.GetValueOrDefault(kv.Key)?.Unyo == v)
            .Select(kv => kv.Key).OrderBy(DepOf).FirstOrDefault();
        return a with { Turn = first == null ? $"運行{v}" : $"{first} から 運行{v}" };
    }
}

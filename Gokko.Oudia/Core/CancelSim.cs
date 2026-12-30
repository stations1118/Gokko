namespace Gokko.Oudia;

/// <summary>
/// グループの運休で、サーバーが運休にする所定の列車を先に求める（サーバーの TempTrains.CancelPlan と同じ決まり。Gokko.Tests で突き合わせる）。
/// 全区間・途中から先の運休は、運行番号でつながる後の列車も運休になる。差し替えると、差し替えた列車とその後の列車は走る。
/// </summary>
public sealed class CancelSim(BaseDia dia)
{
    /// <summary>列番 → 運休の種類（全・先・まで・差替）と、つながって運休になった元の列車。</summary>
    public Dictionary<string, (string Kind, string? By, string? To)> Map { get; } = new();

    public void Add(string number, string kind, string? at)
    {
        Put(number, kind, null, null);
        if (kind == "まで") return;
        foreach (var f in Followers(number, kind == "先" ? at : null)) Put(f, "全", number, null);
    }

    /// <summary>number に、駅 at から from の車両を回す。from が所定の列車なら end はその終点か。</summary>
    public void Swap(string number, string from, string at, bool fromBase, bool end)
    {
        if (fromBase)
        {
            if (!end) Map[from] = ("先", null, number);
            foreach (var f in Followers(from, end ? null : at).Where(f => f != number)) Put(f, "全", from, number);
        }
        Map[number] = ("差替", null, null);
        foreach (var f in Followers(number, null))
            if (Map.TryGetValue(f, out var c) && c.By != null && c.To == null) Map.Remove(f);
    }

    private void Put(string n, string kind, string? by, string? to)
    {
        if (!Map.TryGetValue(n, out var have) || kind == "全" && have.Kind != "全" || have.By != null && by == null && have.Kind != "全") Map[n] = (kind, by, to);
    }

    public List<string> Followers(string number, string? after)
    {
        var seen = new HashSet<string> { number };
        var queue = new Queue<BaseTrain>([dia.ByNumber[number]]);
        var result = new List<BaseTrain>();
        void Push(string n)
        {
            if (!dia.ByNumber.TryGetValue(n, out var d) || !seen.Add(n)) return;
            result.Add(d);
            queue.Enqueue(d);
        }
        while (queue.Count > 0)
        {
            var d = queue.Dequeue();
            Push(d.NextNumber);
            if (d.TurnKind == "折返") Push(d.TurnNumber);
            if (dia.ByNumber.TryGetValue("解" + d.Number, out var part))
            {
                var ids = d.Stops.Select(s => s.St).ToList();
                if (d.Number != number || after == null || ids.IndexOf(part.Stops[0].St) > ids.IndexOf(after)) Push(part.Number);
            }
            if (d.Unyo.Length > 0 && d.Start is { } t0)
                foreach (var o in dia.Trains.Where(o => o.Unyo == d.Unyo && o.Start > t0)) Push(o.Number);
        }
        return result.OrderBy(d => d.Start ?? 0).Select(d => d.Number).ToList();
    }
}

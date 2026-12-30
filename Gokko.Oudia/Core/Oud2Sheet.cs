using System.Text.RegularExpressions;

namespace Gokko.Oudia;

/// <summary>1駅の欄。Kind は 1 停車・2 通過。</summary>
public sealed record Cell(int Kind, int? Arr, int? Dep, StationTrack Track);

/// <summary>駅作業の1つ。Type は 0 入換・1 増結・2 解結・3 出区／入区・4 路線外・5 前後の列車に接続。</summary>
public sealed class Op
{
    public int Type;
    public StationTrack? Track;
    public int? Time;
    /// <summary>入換が終わる時刻。</summary>
    public int? Until;
    public string Number = "";
    /// <summary>増結車が来るまで・切り離した車両のあとの駅作業。</summary>
    public List<Op> Nested = new();
}

public sealed class Row
{
    public string Number = "", Kind = "", Note = "";
    public bool Down;
    /// <summary>駅（所定の駅の並びの番号） → 欄。</summary>
    public SortedDictionary<int, Cell> Cells = new();
    public List<Op> Before = new(), After = new();
    /// <summary>始発・終着でない駅も含めた、増結・解結のある駅作業。</summary>
    public List<(int Station, Op Op)> Couplings = new();
    /// <summary>備考の指定（「運行:24S」など）。</summary>
    public Dictionary<string, string> Orders = new();

    public IEnumerable<int> Route => Down ? Cells.Keys : Cells.Keys.Reverse();
    public int First => Route.First();
    public int Last => Route.Last();
    public int? StartTime => Cells[First] is var c ? c.Dep ?? c.Arr : null;
    public int? EndTime => Cells[Last] is var c ? c.Arr ?? c.Dep : null;
}

/// <summary>.oud2 の1つのダイヤを、所定の駅の並びに合わせて読んだもの。</summary>
public sealed class Oud2Sheet
{
    public List<Row> Rows { get; } = new();
    /// <summary>読み飛ばしたもの。</summary>
    public List<string> Problems { get; } = new();
    /// <summary>読めない列車。消した列車（運休）と取り違えないように、直すまで変換しない。</summary>
    public List<string> Errors { get; } = new();
    public string? Hash { get; private set; }

    public static readonly string[] OrderKeys = ["運行", "両数", "行先", "前運用", "後運用", "車両", "運休"];

    public static List<string> DiaNames(Oud2Node root) => root.First("Rosen")!.All("Dia").Select((d, i) => d.Get("DiaName") ?? $"ダイヤ{i + 1}").ToList();

    public static Oud2Sheet Read(Oud2Node root, BaseDia dia, int diaIndex = 0)
    {
        var sheet = new Oud2Sheet();
        var rosen = root.First("Rosen")!;
        if (Regex.Match(rosen.Get("Comment") ?? "", Regex.Escape(Oud2Export.HashMark) + @"\s*([0-9a-f]{12})") is { Success: true } hm) sheet.Hash = hm.Groups[1].Value;

        // 駅は名前で合わせる（駅を追加していても、所定の駅の欄だけを読む）
        var ekis = rosen.All("Eki").ToList();
        var map = ekis.Select(e => dia.Stations.FindIndex(s => s.Name == e.Get("Ekimei"))).ToArray();
        var missing = dia.Stations.Where((_, i) => !map.Contains(i)).Select(s => s.Name).ToList();
        if (missing.Count > 0) throw new FormatException($"駅が足りません（{string.Join("・", missing.Take(5))}）。運転課ダイヤ変換で書き出した所定ダイヤを編集したファイルを選んでください");
        if (map.Where(i => i >= 0).Zip(map.Where(i => i >= 0).Skip(1), (x, y) => y - x).Any(d => d != 1)) throw new FormatException("駅の並びが所定ダイヤと違います");

        // 番線も名前で合わせる
        var tracks = new List<StationTrack?>[ekis.Count];
        for (var i = 0; i < ekis.Count; i++)
        {
            var known = map[i] >= 0 ? dia.Stations[map[i]].Tracks : new List<StationTrack>();
            tracks[i] = (ekis[i].First("EkiTrack2Cont")?.All("EkiTrack2") ?? []).Select(t => StationTrack.Of(t.Get("TrackName") ?? "", known)).ToList();
        }
        var kinds = rosen.All("Ressyasyubetsu").Select(k => k.Get("Syubetsumei") ?? "").ToList();
        var dias = rosen.All("Dia").ToList();
        if (diaIndex < 0 || diaIndex >= dias.Count) throw new FormatException("ダイヤがありません");

        foreach (var (section, down) in new[] { ("Kudari", true), ("Nobori", false) })
            foreach (var r in dias[diaIndex].First(section)?.All("Ressya") ?? [])
            {
                if (r.Props.All(p => p.Key is "Houkou" or "Syubetsu")) continue; // 空の列
                var name = TrainNo.Normalize(r.Get("Ressyabangou"));
                try { if (sheet.ReadRow(r, name, down, ekis, map, tracks, kinds, dia) is { } row) sheet.Rows.Add(row); }
                catch (FormatException e) { sheet.Errors.Add($"{(name.Length > 0 ? name : "列番のない列車")}: {e.Message}"); }
            }
        return sheet;
    }

    private Row? ReadRow(Oud2Node r, string number, bool down, List<Oud2Node> ekis, int[] map, List<StationTrack?>[] tracks, List<string> kinds, BaseDia dia)
    {
        var n = ekis.Count;
        var row = new Row { Number = number, Down = down, Note = r.Get("Bikou") ?? "" };
        if (int.TryParse(r.Get("Syubetsu") ?? "0", out var k) && k >= 0 && k < kinds.Count) row.Kind = kinds[k];
        int Eki(int pos) => pos >= 0 && pos < n ? down ? pos : n - 1 - pos : throw new FormatException("駅の数が合いません");
        StationTrack Track(int pos, string? index)
        {
            var e = Eki(pos);
            var i = index is { Length: > 0 } ? int.TryParse(index, out var x) ? x : throw new FormatException("番線を読めません")
                : int.TryParse(ekis[e].Get(down ? "DownMain" : "UpMain"), out var m) ? m : 0;
            if (i < 0 || i >= tracks[e].Count) throw new FormatException("番線を読めません");
            return tracks[e][i] ?? throw new FormatException($"{ekis[e].Get("Ekimei")}の番線の名前を読めません（「1番線」のように付けてください）");
        }

        var cells = (r.Get("EkiJikoku") ?? "").Split(',');
        if (cells.Length > n) throw new FormatException("駅の数が合いません");
        for (var p = 0; p < cells.Length; p++)
        {
            if (cells[p].Length == 0) continue;
            var m = Regex.Match(cells[p], @"^([0-3])?(?:;(\d*)(?:(/)(\d*))?)?(?:\$(\d+)?)?");
            if (m.Length != cells[p].Length && cells[p][m.Length] != ';' && cells[p][m.Length] != '$') throw new FormatException($"{ekis[Eki(p)].Get("Ekimei")}の欄「{cells[p]}」を読めません");
            if (m.Groups[1].Value is not ("1" or "2")) continue;
            var slash = m.Groups[3].Success;
            var arr = slash ? DayTime.FromOudia(m.Groups[2].Value) : null;
            var dep = DayTime.FromOudia(slash ? m.Groups[4].Value : m.Groups[2].Value);
            if (map[Eki(p)] is var st && st < 0) { if (arr != null || dep != null) Problems.Add($"{number}: 所定ダイヤにない駅「{ekis[Eki(p)].Get("Ekimei")}」は読み飛ばしました"); continue; }
            row.Cells[st] = new Cell(m.Groups[1].Value == "1" ? 1 : 2, arr, dep, Track(p, m.Groups[5].Value));
        }
        if (row.Cells.Count == 0)
        {
            if (number.Length > 0) Problems.Add($"{number}: 駅の時刻がないので読み飛ばしました");
            return null;
        }
        if (number.Length == 0) throw new FormatException($"{dia.Stations[row.First].Name} {DayTime.Short(row.StartTime is { } t0 ? DayTime.Text(t0) : null)}発の列車に列番を付けてください");

        var raw = r.Props.Where(p => p.Key.StartsWith("Operation", StringComparison.Ordinal)).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First().Value);
        foreach (var (key, value) in raw)
        {
            if (Regex.Match(key, @"^Operation(\d{1,4})([AB])$") is not { Success: true } m) continue;
            var pos = int.Parse(m.Groups[1].Value);
            if (map[Eki(pos)] is var st && st < 0) continue;
            var ops = ParseOps(value, i => Track(pos, i));
            for (var i = 0; i < ops.Count; i++)
                if (raw.TryGetValue($"{key}.{i}{(ops[i].Type == 1 ? "B" : "A")}", out var nest) && ops[i].Type is 1 or 2) ops[i].Nested = ParseOps(nest, x => Track(pos, x));
            if (st == row.First && m.Groups[2].Value == "B") row.Before = ops;
            if (st == row.Last && m.Groups[2].Value == "A") row.After = ops;
            if (row.Cells.ContainsKey(st)) foreach (var o in ops.Where(o => o.Type is 1 or 2)) row.Couplings.Add((st, o));
        }
        if (row.Before.Concat(row.After).Any(o => o.Type is 4 or > 5)) Problems.Add($"{number}: 路線外の駅作業には対応していないので、読み飛ばしました");

        foreach (Match m in Regex.Matches(row.Note, @"(?<key>[^\s、,:：]+)[:：](?<value>[^\s、,]*)"))
        {
            var key = m.Groups["key"].Value;
            if (OrderKeys.Contains(key)) row.Orders[key] = m.Groups["value"].Value.Trim();
            else Problems.Add($"{number}: 備考の「{m.Value}」は対応していない指定です");
        }
        return row;
    }

    private static List<Op> ParseOps(string value, Func<string, StationTrack> track)
    {
        var list = new List<Op>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var s = part.IndexOf('/');
            if (s <= 0 || !int.TryParse(part[..s], out var type)) throw new FormatException("駅作業を読めません");
            var f = part[(s + 1)..].Split('$');
            string F(int i) => i < f.Length ? f[i] : "";
            static string Head(string x) => x.Split('/')[0];
            static string Tail(string x) => x.Contains('/') ? x[(x.IndexOf('/') + 1)..] : "";
            list.Add(type switch
            {
                0 => new Op { Type = 0, Track = track(F(0)), Time = DayTime.FromOudia(Head(F(1))), Until = DayTime.FromOudia(Tail(F(1))) },
                1 => new Op { Type = 1, Time = DayTime.FromOudia(Head(F(1))) },
                2 => new Op { Type = 2, Time = DayTime.FromOudia(Tail(F(1))) },
                3 => new Op { Type = 3, Time = DayTime.FromOudia(Head(F(0))), Number = Tail(F(1)) },
                5 => new Op { Type = 5, Time = DayTime.FromOudia(Head(F(0))), Number = F(1) },
                _ => new Op { Type = type }
            });
        }
        return list;
    }
}

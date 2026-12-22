namespace Gokko.Client;

/// <summary>パンタグラフの印。At は "left"・"right"・"both"・"center"。Diamond なら菱形、そうでなければシングルアーム。</summary>
internal readonly record struct PantoMark(string At, bool Diamond);

/// <summary>
/// パンタグラフの位置の一覧（埋め込みの Data/Pantograph.csv。形式と両数で引く）。
/// 号車は1号車からの順で渡す。編成番号（Set）が同じ連続した号車を1編成とし、編成番号がなければ列車全体を1編成とする。
/// </summary>
internal static class Pantograph
{
    private sealed record Row(bool Diamond, string[] Cars);

    private static readonly Lazy<Dictionary<(string Model, int Cars), Row>> Table = new(Load);

    private static Dictionary<(string, int), Row> Load()
    {
        var table = new Dictionary<(string, int), Row>();
        using var stream = typeof(Pantograph).Assembly.GetManifestResourceStream("Pantograph.csv");
        if (stream == null) return table;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var f = line.Split(',');
            if (f.Length < 3 || line.StartsWith('#') || !int.TryParse(f[2], out var n)) continue; // 説明と列名の行
            var cars = Enumerable.Range(0, n).Select(i => 3 + i < f.Length ? f[3 + i].Trim() : "").ToArray();
            table[(Normalize(f[0]), n)] = new Row(f[1].Trim() == "菱", cars);
        }

        return table;
    }

    private static string Normalize(string? model) => (model ?? "").Trim().Replace("形", "").Replace("系", "");

    /// <summary>
    /// 一覧の形式名。完全に一致するものがなければ、接尾辞の付いた形式（3300V など）とみて、先頭が一致する最も長いものを使う。
    /// 4000R に接尾辞が付いても 4000 にはならない。桁の多い別の形式（33001 など）とは一致させない。なければ、渡された形式名のまま。
    /// </summary>
    private static string ListedModel(string? carModel, int cars)
    {
        var model = Normalize(carModel);
        if (Table.Value.ContainsKey((model, cars))) return model;
        return Table.Value.Keys
            .Where(k => k.Cars == cars && model.Length > k.Model.Length && model.StartsWith(k.Model, StringComparison.Ordinal) && !char.IsDigit(model[k.Model.Length]))
            .Select(k => k.Model).MaxBy(m => m.Length) ?? model;
    }

    /// <summary>
    /// 号車ごとの印（描かない号車は null）。HasPantograph が false の号車には描かない。
    /// 一覧で引けない、または一覧のその号車が空欄なら、中央に描く。
    /// </summary>
    public static PantoMark?[] Marks(IReadOnlyList<(string? Set, string? Model, bool HasPantograph)> cars)
    {
        var marks = new PantoMark?[cars.Count];
        for (var start = 0; start < cars.Count;)
        {
            var end = start + 1;
            while (end < cars.Count && cars[end].Set == cars[start].Set) end++;
            var model = ListedModel(cars[start].Model, end - start);
            var same = Enumerable.Range(start, end - start).All(i => ListedModel(cars[i].Model, end - start) == model);
            var row = same ? Table.Value.GetValueOrDefault((model, end - start)) : null;
            for (var i = start; i < end; i++)
            {
                if (!cars[i].HasPantograph) continue;
                var at = row?.Cars[i - start] switch { "左" => "left", "右" => "right", "左右" => "both", _ => "center" };
                marks[i] = new PantoMark(at, row?.Diamond == true);
            }

            start = end;
        }

        return marks;
    }
}

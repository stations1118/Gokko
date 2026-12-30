namespace Gokko.Server.Services;

/// <summary>
/// お客様向けの列車走行位置に出す編成。車両運用の割り当てから作り、編成番号は出さない。
/// Cars は車両ごとの形式名（割り当ての順）、Formation は簡易表記（「5500形+5300形」。同じ形式が続くところは1回だけ）。
/// 割り当てがなければ、Cars は空で Formation は null。
/// </summary>
public sealed record PassengerCars(string[] Cars, string? Formation)
{
    public static PassengerCars Of(CarAssignment? assign)
    {
        if (assign is not { Parts.Count: > 0 }) return new([], null);
        var parts = assign.Parts.Select(p => (Name: Name(p.Model), p.Cars)).ToList();
        var cars = parts.SelectMany(p => Enumerable.Repeat(p.Name, p.Cars)).ToArray();
        return new(cars, string.Join("+", parts.Where((p, i) => i == 0 || p.Name != parts[i - 1].Name).Select(p => p.Name)));
    }

    /// <summary>車両運用の表の形式（「4000R形」「4500」「地下鉄車両」）の、お客様向けの名前。</summary>
    public static string Name(string model) => model.TrimEnd('形') switch
    {
        "3300V" => "3300形",
        "4000R" => "4000形(更新車)",
        "4000" => "4000形(未更新車)",
        "50000" => "50000形(VSL)",
        var m when m.EndsWith("車両") => m,
        var m => m + "形",
    };
}

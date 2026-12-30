using System.Text.Json;
using System.Text.RegularExpressions;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>お客様向けの列車走行位置の編成（PassengerCars）。車両運用の表にある形式をすべて確かめる。--data で見る。</summary>
public static class PassengerCarsCheck
{
    private static readonly Dictionary<string, string> Names = new()
    {
        ["3000形"] = "3000形", ["3020形"] = "3020形", ["3300形"] = "3300形", ["3300V"] = "3300形",
        ["4000R形"] = "4000形(更新車)", ["4000形"] = "4000形(未更新車)", ["50000形"] = "50000形(VSL)",
        ["4300形"] = "4300形", ["4321形"] = "4321形", ["4500形"] = "4500形", ["4600形"] = "4600形", ["4800形"] = "4800形",
        ["5300形"] = "5300形", ["5320形"] = "5320形", ["5500形"] = "5500形", ["5600形"] = "5600形",
        ["地下鉄車両"] = "地下鉄車両",
    };

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }

        foreach (var (model, name) in Names) Need(PassengerCars.Name(model) == name, $"{model} が {PassengerCars.Name(model)} になる");

        // 表に形式が増えたら、ここで気付く（CarSets.csv の「形式」と、CarRules.csv の「[形式 N両]」）
        var data = Path.Combine(root, "Gokko.Server", "Data");
        var models = File.ReadAllLines(Path.Combine(data, CarAssign.SetsFile)).Skip(1).Select(l => l.Split(','))
            .Where(c => c.Length > 2 && c[2].Length > 0).Select(c => c[2])
            .Concat(Regex.Matches(File.ReadAllText(Path.Combine(data, CarAssign.RulesFile)), @"\[([^\[\] ]+) \d+両\]").Select(m => m.Groups[1].Value));
        foreach (var m in models.Distinct()) Need(Names.ContainsKey(m), $"表の形式 {m} の、お客様向けの名前を確かめていない");

        static PassengerCars Of(params CarPart[] parts) => PassengerCars.Of(new CarAssignment("1", "", "", parts));
        var same = Of(new("5501F", "5500形", 2), new("5502F", "5500形", 4));
        Need(same.Formation == "5500形" && same.Cars.Length == 6, $"同じ形式の2+4: {same.Formation}");
        var mixed = Of(new("5501F", "5500形", 2), new("5301F", "5300形", 4));
        Need(mixed.Formation == "5500形+5300形" && mixed.Cars.SequenceEqual(["5500形", "5500形", "5300形", "5300形", "5300形", "5300形"]), $"違う形式の2+4: {mixed.Formation}");

        foreach (var none in new[] { PassengerCars.Of(null), Of() })
            Need(none.Cars.Length == 0 && none.Formation == null, "割り当てがないのに編成が出る");

        var json = JsonSerializer.Serialize(Of(new CarPart("4003F(R)", "4000R形", 6)));
        Need(!json.Contains("4003F"), $"返事に編成番号が出る: {json}");

        Console.WriteLine($"お客様向けの編成: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }
}

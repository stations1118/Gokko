using System.Text.Json;
using System.Text.RegularExpressions;
using Gokko.Server;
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

        Coupling(data, Need);

        Console.WriteLine($"お客様向けの編成: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    /// <summary>増結車の付く区間と、付いた編成（実データのダイヤ）。</summary>
    private static void Coupling(string dir, Action<bool, string> need)
    {
        var rail = RailData.Load(dir, GameData.Load(dir).Line);
        void Is(string train, string? expected)
        {
            var c = PassengerCars.CouplingOf(rail, train);
            var got = c == null ? null : $"{c.PartnerTrain}/{c.PartnerUnyo} {c.ParentTrain} {c.AfterStation ?? "-"} {c.BeforeStation ?? "-"}";
            need(got == expected, $"{train} の連結: {got ?? "なし"}（{expected ?? "なし"} のはず）");
        }
        const string Daidoji = "TH65", Up = "連777/30 777 ", Down = "連875C/32 875C ";
        Is("777", $"{Up}{Daidoji} -");
        foreach (var t in new[] { "876C", "回1076", "1876", "1977B" }) Is(t, $"{Up}- -");
        Is("2076C", $"{Up}- {Daidoji}");
        Is("875C", $"{Down}{Daidoji} -");
        Is("874", $"{Down}- {Daidoji}");
        foreach (var t in new[] { "676", "2177", "975", "1074", "連777", "ない列車" }) Is(t, null);

        var own = new CarAssignment("76", "", "", [new("5301F", "5300形", 4)]);
        var add = new CarAssignment("30", "", "", [new("5501F", "5500形", 2)]);
        var both = PassengerCars.Of(add, own);
        need(both.Cars.Length == 6 && both.Formation == "5500形+5300形", $"増結した編成: {both.Formation} {both.Cars.Length}両");
        need(!JsonSerializer.Serialize(both).Contains("501F"), "増結した編成の返事に編成番号が出る");
        need(PassengerCars.Of(null, own).Cars.Length == 4, "増結車の割り当てがないときは自分だけ");
        need(PassengerCars.Of(add, null).Cars.Length == 0, "自分の割り当てがないのに編成が出る");

        var join = PassengerCars.CouplingOf(rail, "777")!;
        need(!PassengerCars.IsCoupled(join, false, false, false, false), "連結する駅の手前で、付いたことになる");
        need(!PassengerCars.IsCoupled(join, true, true, false, false), "増結車がまだいるのに、付いたことになる");
        need(PassengerCars.IsCoupled(join, true, false, false, false), "連結した後に付かない");
        var split = PassengerCars.CouplingOf(rail, "874")!;
        need(PassengerCars.IsCoupled(split, false, false, false, false), "解結する駅の手前で付いていない");
        need(!PassengerCars.IsCoupled(split, false, false, true, false), "解結する駅に着いた後も付いている");
        need(!PassengerCars.IsCoupled(split, false, false, false, true), "解結した車両がいるのに付いている");
    }
}

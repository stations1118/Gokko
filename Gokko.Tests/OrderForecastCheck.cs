using Gokko.Server.Services;
using World = Gokko.Tests.PendingOrderCheck.World;

namespace Gokko.Tests;

/// <summary>
/// 高見沢〜日野森の走行順を並べ替えたとき、見込みの線と運転が、入れた順のとおりになること。
/// サーバーは起動せず、取れた進路のとおりに列車を進めて確かめる（数秒）。--data で見る。
///
/// 走行順が運転順序の計画に入っていなかったので、計画では 2014A が前の 2096 を追い越さないままになり、走行順の待ちと食い違って、
/// 見込みの線が約15分後へずれていた（西赤山から先の自動の順も変わり、2014A が西赤山で約9分余分に待っていた）。
/// </summary>
public static class OrderForecastCheck
{
    private static readonly string[] Stations = ["TH66S", "TH65", "TH64", "TH63", "TH62", "TH61", "TH59", "TH58", "TH57"];
    private static readonly string[] Head = ["2014A", "1869D", "1907A", "2096"];

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        Parallel.ForEach(new Action<World, Action<bool, string>>[] { Moved, Confirmed }, check =>
        {
            try { PendingOrderCheck.With(root, w => check(w, (ok, what) => { lock (bad) Need(ok, what); }), new TimeSpan(20, 22, 0)); }
            catch (Exception e) { lock (bad) bad.Add(e.ToString()); }
        });
        Console.WriteLine($"走行順を並べ替えたあとの見込みと運転: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    /// <summary>2014A → 1869D → 1907A → 2096 に並べ替える。見込みは入れた順で詰まって並び、運転もその順で走り切る。</summary>
    private static void Moved(World w, Action<bool, string> need)
    {
        Setup(w);
        need(w.Before("TH62", "TH61", "2096", "2014A"), $"前提: 並べ替える前は 2096 が 2014A より先（{w.Text("TH62", "TH61")}）");
        need(Enter(w) is null, "2014A → 1869D → 1907A → 2096 の並びは、警告なしで入る");
        w.Ticks(1);

        var (first, second, third, last) = (w.Forecast("2014A", "TH61"), w.Forecast("1869D", "TH61"), w.Forecast("1907A", "TH61"), w.Forecast("2096", "TH62"));
        need(first.Arr < At(20, 35), $"2014A の日野森着の見込みが後ろへ飛ばない（{first.Arr}）");
        need(first.Arr < second.Dep && second.Dep < At(20, 36), $"1869D は 2014A が着いたら日野森を出る見込み（{second.Dep}）");
        need(third.Arr < At(20, 37), $"1907A の日野森着の見込みが後ろへ飛ばない（{third.Arr}）");
        need(last.Dep > second.Dep && last.Dep < At(20, 42), $"2096 は、下りの2本のあとに高見沢を出る見込み（{last.Dep}）");

        var log = w.Run(At(20, 55), Stations);
        TimeSpan Leave(string train, string station) => log.GetValueOrDefault((train, station)).Dep ?? TimeSpan.MaxValue;
        TimeSpan[] enter = [Leave("2014A", "TH62"), Leave("1869D", "TH61"), Leave("1907A", "TH61"), Leave("2096", "TH62")];
        need(enter.SequenceEqual(enter.Order()) && enter[3] < At(20, 42), $"入れた順で高見沢〜日野森に入る（{string.Join(" → ", enter)}）");
        need(Leave("2014A", "TH59") < At(20, 37), $"2014A は西赤山で余分に待たない（発 {Leave("2014A", "TH59")}）");
    }

    /// <summary>互いに待つ並びは、確かめるまで入れずに、どの列車がどこで待つかを返す。確かめたら入る。</summary>
    private static void Confirmed(World w, Action<bool, string> need)
    {
        Setup(w);
        Enter(w);
        w.Ticks(1);
        var order = w.Order("TH63", "TH62");
        order.Remove("1907A");
        order.Insert(order.IndexOf("2014A"), "1907A");
        need(w.Enter("TH63", "TH62", order) is { } no && no.Contains("1907A は 高見沢〜日野森 の走行順で 2014A") && no.Contains("2014A は 水越〜高見沢 の走行順で 1907A"),
            "互いに待つ並びは、待つ列車と区間を警告する");
        need(w.Before("TH63", "TH62", "2014A", "1907A"), $"確かめるまでは入らない（{w.Text("TH63", "TH62")}）");
        need(w.Enter("TH63", "TH62", order, confirmed: true) is null, "確かめたら入る");
        w.Ticks(1);
        need(w.Before("TH63", "TH62", "1907A", "2014A"), $"確かめて入れた並びになる（{w.Text("TH63", "TH62")}）");
        var hino = w.Forecast("1907A", "TH61");
        need(hino.Arr < At(20, 36) && hino.Dep > At(20, 39), $"通過する日野森で待つ 1907A の線は、着いてから待つ（{hino.Arr}〜{hino.Dep}）");
    }

    private static TimeSpan At(int h, int m) => new(h, m, 0);

    private static string? Enter(World w) => w.Enter("TH62", "TH61", [.. Head, .. w.Order("TH62", "TH61").Except(Head)]);

    /// <summary>20:22 から 20:25:50 まで走らせ、2014A が 2096 の後ろから藤江に着くところまで進める。</summary>
    private static void Setup(World w)
    {
        w.Track("2014A", "TH63", 1); w.Track("2099C", "TH62", 2); w.Track("1869D", "TH64", 2); w.Track("2016A", "TH64", 1); w.Track("2082C", "TH63", 1);
        foreach (var t in new[] { "2096", "1972", "2099C", "1869D" }) w.Spawn(t, w.Circuit(t, t switch { "2096" => "TH65", "1869D" => "TH58", _ => "TH61" }));
        w.Spawn("2014A", "上り156T");
        w.StationOrder("TH65", Dir.Up, "2096", "2014A");
        w.StationOrder("TH63", Dir.Up, "2096", "2014A", "2016A", "2082C");
        w.OpenAt("1869D", "TH61", new TimeSpan(20, 33, 46));
        w.Run(new TimeSpan(20, 25, 50), Stations);
    }
}

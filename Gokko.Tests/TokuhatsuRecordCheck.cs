using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 特発動作記録に、きっかけ（手動なら社員番号・ランダム）と、復帰させた側（列車・司令・管理・自動）が残ること。
/// サーバーは起動せず、特発の作動と復帰だけを呼ぶ。社員番号は試験用の 10271820。
/// </summary>
public static class TokuhatsuRecordCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try { Check(root, Need); }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"特発動作記録: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Check(string root, Action<bool, string> need)
    {
        var data = GameData.Load(Path.Combine(root, "Gokko.Server", "Data"));
        var incidents = new IncidentManager(data, new GameClock(), new RandomOptions(), NullLogger<IncidentManager>.Instance);
        var crossing = data.Crossings[0];

        // 画面の一覧は、赤山町の方が上、館浜の方が下
        var order = string.Join(" ", data.CrossingsInLineOrder().Select(c => c.Replace("踏切", "")));
        need(order == "高見沢2号 高見沢1号 高見沢渡り 水越渡り 藤江2号 藤江1号 大道寺1号 江ノ原1号 新井川2号 新井川1号 新井川渡り 羽衣橋1号 浜園2号 浜園1号 津崎1号 "
            + "虹ケ浜2号 虹ケ浜1号 虹ケ浜渡り 海岸公園1号 河原崎4号 河原崎3号 河原崎2号 河原崎1号 駒野4号 駒野3号 駒野2号 駒野1号 館浜1号", $"踏切の並び: {order}");
        const string id = "10271820";

        TokuhatsuRecord Once(string source, string? starter, string by, string? releaser)
        {
            need(incidents.TryTrigger(crossing, "試験", source, out var error, starter), $"作動できる: {error}");
            need(incidents.Records()[0].ReleasedUtc == null, "作動中は、復帰が空");
            incidents.Release([crossing], by, releaser);
            return incidents.Records()[0];
        }

        var r = Once("ランダム", null, "列番 1284C", null);
        need(r is { Trigger: "ランダム", ReleasedBy: "列車（列番 1284C）", ReleasedUtc: not null }, $"ランダム → 列車: {r}");
        r = Once("司令用管理画面", id, "司令用管理画面", id);
        need(r.Trigger.Contains($"社員番号 {id}") && r.ReleasedBy == $"司令（社員番号 {id}）", $"司令員の手動 → 司令: {r}");
        r = Once("司令用管理画面", null, "司令用管理画面", null);
        need(r.Trigger.Contains("合言葉") && r.ReleasedBy!.Contains("合言葉"), $"合言葉の手動 → 合言葉: {r}");
        r = Once("管理画面", null, "自動復帰", null);
        need(r.Trigger.Contains("管理キー") && r.ReleasedBy == "自動復帰", $"管理画面 → 自動復帰: {r}");
        need(incidents.Records().Count == 4, "1回の作動が1件");
        // 社員番号は、記録の外（特発の一覧・画面の「記録」）には出さない
        need(incidents.RecentLog().All(l => !l.Message.Contains(id)), "画面の「記録」に社員番号を出さない");
    }
}

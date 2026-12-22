using System.Text.Json;
using Gokko.Client;

namespace Gokko.Tests;

/// <summary>
/// 車両モニターの端末の操作を、PC 側で判定する決まり（MonitorControl.cs）。--data で見る。
///  ・操作できる端末は1台。参加で取得し、移し、切れて10秒で空け、PC から止められる
///  ・処理済みの連番と、届くまでに時間がかかった操作は実行しない
///  ・許可リストの外、型や範囲の合わない引数、押せない状態、確認のあとで列番が変わった操作は断る
/// </summary>
public static class MonitorControlCheck
{
    public static int Run()
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        try
        {
            Operation(Need);
            Commands(Need);
        }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"車両モニターの端末の操作: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Operation(Action<bool, string> need)
    {
        var c = new MonitorControl();
        c.Devices([("a", true)], 0);
        need(c.IsOperator("a"), "最初に参加した端末が操作権を持たない");
        c.Devices([("a", true), ("b", true)], 100);
        need(c.IsOperator("a") && !c.IsOperator("b"), "2台目が参加して操作権が移った");
        need(c.Take("b") && c.IsOperator("b") && !c.IsOperator("a"), "［操作を取る］で移らない");

        // 切れても10秒は残す
        c.Devices([("a", true), ("b", false)], 1000);
        need(!c.Tick(1000 + MonitorControl.HoldMs - 1) && c.Operator == "b", "10秒たつ前に操作権が空いた");
        c.Devices([("a", true), ("b", true)], 5000);
        need(!c.Tick(20000) && c.IsOperator("b"), "戻った端末の操作権が空いた");
        c.Devices([("a", true), ("b", false)], 30000);
        c.Devices([("a", true), ("b", false)], 35000); // 一覧がもう一度届いても、数え直さない
        need(c.Tick(30000 + MonitorControl.HoldMs) && c.Operator == null, "切れて10秒たっても空かない");
        c.Devices([("a", true), ("b", false)], 50000);
        need(c.Operator == null, "参加していた端末が、一覧の更新だけで操作権を持った");
        c.Devices([("a", true), ("b", true)], 51000);
        need(c.IsOperator("b"), "操作中の端末がないときに参加した端末が、操作権を持たない");

        // 外した端末
        c.Devices([("a", true)], 52000);
        need(c.Operator == null, "外した端末に操作権が残る");

        // PC から止める
        c.Take("a");
        c.Stop(true);
        need(!c.IsOperator("a") && !c.Take("a"), "止めているのに操作できる");
        c.Devices([("a", true), ("d", true)], 53000);
        need(!c.IsOperator("d"), "止めている間に参加した端末が操作できる");
        c.Stop(false);
        need(c.IsOperator("a"), "許可しても戻らない");

        // 連番
        need(c.Accept("a", "s1", 1) && c.Accept("a", "s1", 2), "新しい番号を捨てた");
        need(!c.Accept("a", "s1", 2) && !c.Accept("a", "s1", 1), "処理済みの番号を受けた");
        need(c.Accept("d", "s1", 1), "ほかの端末の番号と混ざる");
        need(c.Accept("a", "s2", 1), "参加し直した端末の番号を捨てた");

        // 経過時間（サーバーの時刻だけで測る）
        need(MonitorControl.Fresh(10_000, 11_500, 100), "新しい操作を断った");
        need(!MonitorControl.Fresh(10_000, 12_100, 0), "2秒を超えた操作を受けた");
        need(!MonitorControl.Fresh(10_000, 11_500, 600), "問い合わせの往復を足すと2秒を超える操作を受けた");
        need(!MonitorControl.Fresh(20_000, 10_000, 0), "先の時刻の操作を受けた");
    }

    private static void Commands(Action<bool, string> need)
    {
        var train = "1001A";
        var keys = new Dictionary<string, MonitorKeyState>
        {
            ["depart"] = new(true, true), ["shunt"] = new(true, true, false, "shunt"), ["restore"] = new(true, true, false, "restore"),
            ["keep"] = new(true, true, false, "keep"), ["permit"] = new(true, true), ["auto"] = new(false, false),
            ["shuntCancel"] = new(false, false, false, "cancel"), ["ignoreAppear"] = new(true, false, false, "ignore")
        };
        var now = new MonitorConditions(6, true, false, true, key => keys[key] with { Seen = train + keys[key].Seen });
        string? Check(string name, string json, bool isOperator = true, MonitorConditions? at = null)
        {
            using var doc = JsonDocument.Parse(json);
            return MonitorCommands.Check(name, doc.RootElement, isOperator, at ?? now);
        }
        void Allowed(string name, string json) => need(Check(name, json) == null, $"受けるはずの操作を断った: {name} {json}（{Check(name, json)}）");
        void Denied(string name, string json) => need(Check(name, json) != null, $"断るはずの操作を受けた: {name} {json}");

        foreach (var name in new[] { "door", "hold", "connect", "screenSet", "keyCapture", "keyClear", "buzzer", "volume", "go", "mode",
                     "pairNew", "pairAnswer", "pairRemove", "pairStop", "menuItem", "overlay", "drag", "resize", "" })
            Denied(name, "{}");

        Allowed("acTarget", """{"individual":true}""");
        Denied("acTarget", """{"individual":"yes"}""");
        Allowed("acCar", """{"car":5}""");
        Denied("acCar", """{"car":6}""");
        Denied("acCar", """{"car":-1}""");
        Denied("acCar", """{"car":1.5}""");
        Allowed("acOp", """{"action":"Mode","mode":"Vent"}""");
        Allowed("acOp", """{"action":"Fan"}""");
        Denied("acOp", """{"action":"Mode","mode":"Boost"}""");
        Denied("acOp", """{"action":"Mode","mode":"9"}""");
        Denied("acOp", """{"action":"Explode"}""");
        Denied("acOp", """{"action":"Up"}"""); // 温度補正ができる号車がない
        Allowed("trainKey", """{"key":"1"}""");
        Allowed("trainKey", """{"key":"A"}""");
        Denied("trainKey", """{"key":"12"}""");
        Denied("trainKey", """{"key":"z"}""");
        Allowed("trainPrefix", """{"key":"回"}""");
        Denied("trainPrefix", """{"key":"1"}""");
        Allowed("trainSet", "{}");
        Denied("dispCell", """{"value":"ない値","dest":false}""");
        Denied("dispCell", """{"value":"ない値","dest":true}""");
        Allowed("track", """{"station":"S1","track":"1番線"}""");
        Denied("track", """{"station":"S1"}""");
        Allowed("depart", "{}");
        Allowed("routeToggle", """{"key":"permit","on":true}""");
        Denied("routeToggle", """{"key":"permit","on":false}"""); // いまの値と同じ
        Denied("routeToggle", """{"key":"auto","on":true}""");    // 出ていないキー
        Denied("routeToggle", """{"key":"mode","on":true}""");
        Denied("shuntCancel", """{"seen":"1001Acancel"}""");       // 出ていないキー
        Denied("ignoreAppear", """{"seen":"1001Aignore"}""");      // 押せないキー

        // 確認の画面が出ている間に、列番が変わった
        foreach (var (name, json) in new[] { ("shunt", """{"seen":"1001Ashunt"}"""), ("restore", """{"seen":"1001Arestore"}"""),
                     ("routeToggle", """{"key":"keep","on":true,"seen":"1001Akeep"}""") })
        {
            train = "1001A";
            Allowed(name, json);
            train = "1003A";
            Denied(name, json);
        }

        train = "1001A";
        Denied("shunt", "{}"); // 確認した値がない

        // 操作権がない
        foreach (var (name, json) in new[] { ("depart", "{}"), ("trainSet", "{}"), ("trainKey", """{"key":"1"}"""), ("acOp", """{"action":"Fan"}"""),
                     ("dispGo", "{}"), ("restore", """{"seen":"1001Arestore"}""") })
            need(Check(name, json, isOperator: false) != null, $"操作権がない端末の操作を受けた: {name}");

        // 役やモードで使えないとき
        var off = now with { Ac = false, Display = false };
        need(Check("acOp", """{"action":"Fan"}""", at: off) != null && Check("dispGo", "{}", at: off) != null, "使えない役の空調・行先を受けた");
    }
}

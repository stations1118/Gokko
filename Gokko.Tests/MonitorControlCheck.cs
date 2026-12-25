using System.Text.Json;
using Gokko.Client;
using Gokko.Common;

namespace Gokko.Tests;

/// <summary>
/// 車両モニターの端末の操作を、PC 側で判定する決まり（MonitorControl.cs）。--data で見る。
///  ・操作できる端末は1台。参加で取得し、移し、切れて10秒で空け、PC から止められる
///  ・処理済みの連番と、届くまでに時間がかかった操作は実行しない（サーバーの時刻との差は PC があらかじめ持つ）
///  ・新しいモニターを使わない PC はつながない。状態の送り直しには下限の間隔があり、大きすぎる状態は送らない
///  ・許可リストの外、型や範囲の合わない引数、押せない状態、確認のあとで列番が変わった操作は断る
///  ・閉・開は左右のある名前だけ。走行中の開は断る
///  ・押している間のキーは操作元ごとに持つ。「切」が先に届いた押下は受けず、再送が途切れたら1秒以内に離す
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
            Doors(Need);
            Holds(Need);
            Clock(Need);
            Link(Need);
            States(Need);
            Position(Need);
        }
        catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"車両モニターの端末の操作: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Position(Action<bool, string> need)
    {
        foreach (var (text, down, want) in new (string, bool?, string)[]
                 {
                     ("藤江〜大道寺", false, "大道寺〜藤江"), ("藤江〜大道寺", true, "藤江〜大道寺"), ("藤江〜大道寺", null, "藤江〜大道寺"),
                     ("大道寺", false, "大道寺"), ("藤江・藤江〜大道寺", false, "大道寺〜藤江・藤江")
                 })
            need(PositionText.InTravelOrder(text, down) == want, $"現在地「{text}」（下り {down}）の並びが {want} にならない");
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

        // 画面設定: 端末から変えられる項目だけ。操作権がなければ変えられない
        var screen = now with { ScreenItem = index => index == 0 };
        need(Check("screenSet", """{"index":0,"on":true}""", at: screen) == null, "端末から変えられる画面設定を断った");
        need(Check("screenSet", """{"index":0,"on":true}""", isOperator: false, at: screen) != null, "操作権がない端末の画面設定を受けた");
        foreach (var json in new[] { """{"index":1,"on":true}""", """{"index":-1,"on":true}""", """{"index":0}""", """{"on":true}""", """{"index":0,"on":1}""" })
            need(Check("screenSet", json, at: screen) != null, $"断るはずの画面設定を受けた: {json}");

        // 特発は、止まっていると分かっているときだけ
        need(IncidentRule.Stopped(true, true, 0.1, 0) && IncidentRule.Stopped(true, true, 0.1, 0.4f), "止まっているのに特発を出さない");
        need(!IncidentRule.Stopped(true, true, 0.1, 0.5f) && !IncidentRule.Stopped(true, true, 0.1, -1), "動いているのに特発を出す");
        need(!IncidentRule.Stopped(false, true, 0.1, 0) && !IncidentRule.Stopped(true, false, 0.1, 0) && !IncidentRule.Stopped(true, true, 3, 0),
            "速度が分からないのに特発を出す");

        // 役やモードで使えないとき
        var off = now with { Ac = false, Display = false };
        need(Check("acOp", """{"action":"Fan"}""", at: off) != null && Check("dispGo", "{}", at: off) != null, "使えない役の空調・行先を受けた");
    }

    private static void Doors(Action<bool, string> need)
    {
        var stopped = new MonitorConditions(6, false, false, false, _ => default, Door: true);
        string? Check(string name, string json, MonitorConditions? at = null, bool isOperator = true)
        {
            using var doc = JsonDocument.Parse(json);
            return MonitorCommands.Check(name, doc.RootElement, isOperator, at ?? stopped);
        }

        foreach (var name in new[] { "DoorOpnLeft", "DoorClsLeft", "DoorOpnRight", "DoorClsRight" })
            need(Check("door", $$"""{"name":"{{name}}"}""") == null, $"受けるはずの閉・開を断った: {name}");
        foreach (var name in new[] { "DoorOpn", "DoorCls", "Buzzer", "LeftOpen", "ReOpenSW", "" })
            need(Check("door", $$"""{"name":"{{name}}"}""") != null, $"左右のない名前・許可リストの外の名前を受けた: {name}");
        need(Check("door", "{}") != null, "名前のない閉・開を受けた");

        var moving = stopped with { Moving = true };
        need(Check("door", """{"name":"DoorOpnLeft"}""", moving) != null && Check("door", """{"name":"DoorOpnRight"}""", moving) != null, "走行中の開を受けた");
        need(Check("door", """{"name":"DoorClsLeft"}""", moving) == null, "走行中の閉を断った");

        const string hold = """{"name":"Buzzer","press":1,"repeat":false}""";
        need(Check("hold", hold) == null, "受けるはずの押下を断った");
        foreach (var json in new[] { """{"name":"DoorOpnLeft","press":1,"repeat":false}""", """{"name":"Buzzer","repeat":false}""",
                     """{"name":"Buzzer","press":0,"repeat":false}""", """{"name":"Buzzer","press":1}""" })
            need(Check("hold", json) != null, $"断るはずの押下を受けた: {json}");
        need(Check("hold", hold, stopped with { Door = false }) != null && Check("door", """{"name":"DoorClsLeft"}""", stopped with { Door = false }) != null,
            "ドアを扱えないときに受けた");
        need(Check("hold", hold, isOperator: false) != null && Check("door", """{"name":"DoorClsLeft"}""", isOperator: false) != null,
            "操作権がない端末のドア操作を受けた");

    }

    private static void Holds(Action<bool, string> need)
    {
        var log = new List<string>();
        var on = new HashSet<string>();
        var held = new HeldKeys((name, value) =>
        {
            log.Add($"{name}{(value ? "+" : "-")}");
            if (value) on.Add(name); else on.Remove(name);
        });
        string a = HeldKeys.Device("a"), b = HeldKeys.Device("b");

        // 「切」が「入」より先に処理された
        held.Release(a, "Buzzer", "s", 1);
        need(!held.Press(a, "Buzzer", 0, "s", 1) && log.Count == 0, "「切」が先に届いた押下を実行した");
        need(held.Press(a, "Buzzer", 0, "s", 2), "次の押下を受けない");
        need(held.Press(a, "Joukou", 0, "s", 1), "ほかのキーの番号と混ざる");
        held.ReleaseWhere(_ => true);
        need(held.Press(a, "Buzzer", 0, "s2", 1), "参加し直した端末の番号を捨てた");
        held.ReleaseWhere(_ => true);

        // 再送の途絶
        log.Clear();
        need(held.Press(a, "Buzzer", 1000, "s", 3), "押下を受けない");
        held.Expire(1000 + HeldKeys.HoldMs - 1);
        need(on.Contains("Buzzer"), "1秒たつ前に離した");
        need(held.Press(a, "Buzzer", 1300, "s", 3, repeat: true), "再送を受けない");
        held.Expire(2000);
        need(on.Contains("Buzzer"), "再送があるのに離した");
        held.Expire(1300 + HeldKeys.HoldMs);
        need(on.Count == 0 && log.SequenceEqual(["Buzzer+", "Buzzer-"]), "再送が途絶えて1秒で離さない");
        need(!held.Press(a, "Buzzer", 2400, "s", 3, repeat: true) && on.Count == 0, "離したあとの再送で押し直した");
        need(!held.Press(a, "Buzzer", 2400, "s", 4, repeat: true), "押していない押下の再送を受けた");

        // 2台・PC・スマホ車掌盤が混ざる: どれかが押していれば入
        log.Clear();
        held.Press(a, "Buzzer", 5000, "s", 5);
        held.Press(b, "Buzzer", 5000, "t", 1);
        held.Press(HeldKeys.Phone, "Buzzer", 5000);
        held.Press(HeldKeys.Pc, "Buzzer", 5000);
        held.Release(a, "Buzzer", "s", 5);
        held.ReleaseWhere(s => s == b);
        held.Release(HeldKeys.Pc, "Buzzer");
        need(on.Contains("Buzzer") && log.SequenceEqual(["Buzzer+"]), "ほかの押下が残っているのに切った");
        held.Release(HeldKeys.Phone, "Buzzer");
        need(on.Count == 0 && log.SequenceEqual(["Buzzer+", "Buzzer-"]), "すべて離れても切れない");

        // 操作権の移動・停止・切断: 端末の分だけを離す
        var control = new MonitorControl();
        control.Devices([("a", true), ("b", true)], 0);
        void Sync() => held.ReleaseWhere(s => HeldKeys.DeviceOf(s) is { } id && !control.IsOperator(id));
        foreach (var (what, change) in new (string, Action)[]
                 {
                     ("移動", () => control.Take("b")),
                     ("停止", () => control.Stop(true)),
                     ("切断", () => { control.Devices([("a", false), ("b", true)], 0); control.Tick(MonitorControl.HoldMs); }),
                     ("外した", () => control.Devices([("b", true)], 0))
                 })
        {
            control.Stop(false);
            control.Devices([("a", true), ("b", true)], 0);
            control.Take("a");
            held.ReleaseWhere(_ => true);
            held.Press(a, "Joukou", 0);
            held.Press(HeldKeys.Phone, "Buzzer", 0);
            Sync();
            need(on.SetEquals(["Joukou", "Buzzer"]), $"操作中の端末の押下を離した（{what}の前）");
            change();
            Sync();
            need(on.SetEquals(["Buzzer"]), $"{what}で端末の押下を離さない、またはスマホの押下を切った");
        }
    }

    private static void Clock(Action<bool, string> need)
    {
        long now = 1000;
        var clock = new ServerClock(() => now);
        need(!clock.Fresh(50_000), "差がまだないのに受けた");
        now += 300;
        need(clock.Sample(1000, 50_200), "往復 300ms の答えを使わない"); // 差は 49_200
        need(clock.Fresh(now + 49_200) && clock.Fresh(now + 49_200 - MonitorProtocol.MaxCommandAgeMs), "2秒以内の操作を断った");
        need(!clock.Fresh(now + 49_200 - MonitorProtocol.MaxCommandAgeMs - 1), "2秒を超えた操作を受けた");
        need(!clock.Fresh(now + 49_200 + 1000), "先の時刻の操作を受けた");
        var asked = now;
        now += ServerClock.MaxRoundTripMs + 1;
        need(!clock.Sample(asked, 999_999) && clock.Fresh(now + 49_200), "往復が1秒を超えた答えを使った");
        need(!clock.Sample(now, null) && clock.Fresh(now + 49_200), "答えがないのに差を変えた");
        clock.Reset();
        need(!clock.Fresh(now + 49_200), "接続し直したあとに、前の差を使った");
        clock.Sample(now, now + 49_200);
        now += ServerClock.MaxAgeMs + 1;
        need(!clock.Fresh(now + 49_200), "古い差を使った");

        // 短い押下: 届いた順にその場で処理するので、入と切の両方がその長さで出る（短・長・短）
        now = 0;
        clock.Sample(0, 10_000);
        var log = new List<(long At, bool On)>();
        var held = new HeldKeys((_, on) => log.Add((now, on)));
        var press = 0;
        foreach (var length in new[] { 50, 700, 50 })
        {
            press++;
            now += 2000;
            need(clock.Fresh(now + 10_000 - 500), "押下の操作を断った");
            held.Press("a", "Buzzer", now, "s", press);
            now += length;
            held.Release("a", "Buzzer", "s", press);
        }

        need(log.Count == 6 && log[1].At - log[0].At == 50 && log[3].At - log[2].At == 700 && log[5].At - log[4].At == 50,
            "短・長・短の押下の入と切が、長さどおりに出ない");
    }

    private static void Link(Action<bool, string> need)
    {
        need(MonitorControl.LinkWanted(true, true, false, false, false, true), "登録した端末があるのにつながない");
        need(!MonitorControl.LinkWanted(true, false, false, true, true, true), "新しいモニターを使わないのにつなぐ");
        need(!MonitorControl.LinkWanted(true, true, true, false, false, true) && !MonitorControl.LinkWanted(false, true, false, true, false, false)
             && !MonitorControl.LinkWanted(true, true, false, false, false, false), "使わないときにつなぐ");

        var retry = new HostRetry();
        need(retry.Refused(1000) && retry.Refused(1000 + HostRetry.LimitMs - 1), "40秒たつ前にやめた");
        need(!retry.Refused(1000 + HostRetry.LimitMs), "40秒を過ぎても試す");
        retry.Reset();
        need(retry.Refused(100_000), "数え直さない");

        // 出現待ちの確認: 理由が変わったら実行しない
        var reason = "理由1";
        var now = new MonitorConditions(6, false, false, false, _ => new(true, true, false, MonitorKeyState.SeenOf("1001A", reason)));
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { seen = MonitorKeyState.SeenOf("1001A", reason) }));
        need(MonitorCommands.Check("ignoreAppear", doc.RootElement, true, now) == null, "理由が同じ［確認］を断った");
        reason = "理由2";
        need(MonitorCommands.Check("ignoreAppear", doc.RootElement, true, now) != null, "理由が変わった［確認］を受けた");
    }

    private static void States(Action<bool, string> need)
    {
        need(MonitorControl.StateDue(0, 0, 5000, 1000), "初めの状態を送らない");
        need(!MonitorControl.StateDue(0, 5000, 5000 + MonitorControl.MinStateGapMs - 1, 1000), "下限より短い間隔で送り直す");
        need(MonitorControl.StateDue(0, 5000, 5000 + MonitorControl.MinStateGapMs, 1000), "下限のあとに送り直さない");
        need(!MonitorControl.StateDue(5000, 5000, 5999, 1000) && MonitorControl.StateDue(5000, 5000, 6000, 1000), "ふだんの間隔が違う");

        var logged = 0;
        var limit = new StateLimit();
        var big = new string('x', MonitorProtocol.MaxStateLength + 1);
        string Fit(Func<bool, string> build, bool help) => limit.Fit(build, help, () => "toobig", _ => logged++);
        need(Fit(_ => "ok", true) == "ok", "上限以内の状態を変えた");
        need(Fit(help => help ? big : "nohelp", true) == "nohelp" && logged == 0, "説明を外して収めない");
        need(Fit(_ => big, true) == "toobig" && Fit(_ => big, false) == "toobig", "大きすぎる状態を送る");
        need(logged == 1, $"ログが1回でない: {logged}");
    }
}

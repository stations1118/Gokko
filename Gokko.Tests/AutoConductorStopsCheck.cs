using Gokko.Client;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 自動車掌がどの駅で・どちら側を開けるか（StopPlan.cs・StopDistance.cs・AutoConductor.cs）と、そのためにサーバーが送るダイヤの停車駅。--data で見る。
/// クライアントの側は、作った線（駅・番線・信号機・開く側はどれも作り物）を走らせて確かめる。
/// </summary>
public static class AutoConductorStopsCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var check in new Action<Action<bool, string>>[] { DiaStopsDoors, DiaPasses, FreeMode, Anchor, Track, Overrun, Shunt, AutoUnchanged, Deadhead, n => ServerStops(root, n) })
        {
            try { check(Need); }
            catch (Exception e) { bad.Add($"{check.Method.Name}: {e}"); }
        }
        Console.WriteLine($"自動車掌の止まる駅: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    // ---- 作った線: 甲（始発）→ 乙（1面。番線なし）→ 丙（1・2番線。開く側が逆）→ 丁（終着）----

    private static readonly StopTargetTable Table = new()
    {
        Targets =
        [
            new() { Station = "乙", Dir = "up", Signal = "乙信号", Before = 10 },
            new() { Station = "丙", Dir = "up", Track = "1", Signal = "丙出発1", Before = 10, Circuit = "丙1T", ArriveSignals = ["丙場内1"] },
            new() { Station = "丙", Dir = "up", Track = "2", Signal = "丙出発2", Before = 10, Circuit = "丙2T", ArriveSignals = ["丙場内2"] },
            new() { Station = "丁", Dir = "up", Track = "1", Signal = "丁出発1", Before = 10, Circuit = "丁1T" },
            new() { Station = "丁", Dir = "up", Track = "5", Signal = "丁出発5", Before = 10, Circuit = "丁5T" },
        ],
        Doors =
        [
            new() { Station = "乙", Dir = "up", Side = "Left", Before = 1, After = 1 },
            new() { Station = "丙", Dir = "up", Track = "1", Side = "Left", Before = 1, After = 1 },
            new() { Station = "丙", Dir = "up", Track = "2", Side = "Right", Before = 1, After = 1 },
            new() { Station = "丁", Dir = "up", Track = "1", Side = "Left", Before = 1, After = 1 },
            new() { Station = "丁", Dir = "up", Track = "5", Side = "None", Before = 1, After = 1 },
        ],
    };

    private static List<GameStop> Line(bool stopsAtB = true, string trackC = "1", string trackD = "1", double shiftB = 0) =>
    [
        new("甲", "甲駅上り", true, 0),
        new("乙", "乙駅上り", stopsAtB, 1000 + shiftB),
        new("丙", $"丙駅{trackC}番上り", true, 2000),
        new("丁", $"丁駅{trackD}番上り", true, 3000),
    ];

    private static List<DiaStopView> Dia(string b = "停車", string c = "停車", string last = "丁") =>
        new (string Name, string Kind)[] { ("甲", "停車"), ("乙", b), ("丙", c), ("丁", "停車") }
            .Select(x => new DiaStopView { Name = x.Name, StopType = x.Kind, Terminal = x.Name == last }).ToList();

    /// <summary>走ってきて止まり、自動車掌が扱い終えるまで。押したドアのボタンと、最後の様子・停目の残りを返す。</summary>
    private sealed class Ride(List<GameStop> stops, StopPlan plan, string number)
    {
        private readonly StopDistance _distance = new(Table);
        private readonly AutoConductor _conductor = new();
        private readonly List<GameStop> _stops = stops;
        private long _now;
        private bool _closed = true;

        public List<string> Pressed { get; } = [];
        public List<string> Noticed { get; } = [];
        public StopDistanceResult Last { get; private set; } = StopDistanceResult.Nothing;
        public string Note => _conductor.Note;
        public List<string> Messages { get; } = [];

        public Ride Step(double pos, float speed, string[] circuits, params GameSignal[] signals)
        {
            _conductor.Press = a => { Pressed.Add(a); _closed = a.StartsWith("DoorCls"); };
            _conductor.Message = Messages.Add;
            _conductor.Hold = (name, on) => { if (name == "Buzzer" && on && speed > 5 && Noticed.LastOrDefault() != Last.Station) Noticed.Add(Last.Station); };
            var applied = plan.Apply(_stops);
            Last = _distance.Update(new StopDistanceInput(pos, speed, 6, applied, signals, circuits, Manual: true));
            var index = applied.FindIndex(x => x.Key == Last.Key);
            var terminal = index >= 0 && plan.IsTerminal(Last.Station, applied.FindLastIndex(x => x.Stops) == index);
            var scenario = index < 0 ? "" : _stops[index].Operation ? "運転停車" : _stops[index].Stops ? "停車" : "通過";
            var door = StopDistance.DoorFor(Table, Last);
            _conductor.Step(new AutoConductorInput(true, speed, _closed, TimeSpan.FromHours(10) + TimeSpan.FromMilliseconds(_now), Last.Key, Last.Station,
                index < 0 ? "" : plan.Kind(Last.Station, scenario, number, terminal), null, terminal && !StopPlan.ShuntsNext(applied, index), door?.Side,
                door == null ? null : StopDistance.WithinDoor(Last.Remaining, Last.Game, door.Before, door.After), true,
                Last.Kind == StopDistanceKind.None ? null : Last.Remaining), _now);
            _now += 100;
            return this;
        }

        /// <summary>at の 600m 手前から走ってきて、止まって seconds 秒。signal は停目の 10m 先の信号機。</summary>
        public Ride RunTo(double at, string signal, string[] circuits, double seconds = 60, double from = 600)
        {
            for (var d = from; d > 0; d -= 5) Step(at - d, 60, [], new GameSignal(signal, "G", d + 10));
            for (var t = 0.0; t < seconds; t += 0.1) Step(at, 0, circuits, new GameSignal(signal, "G", 10));
            return this;
        }
    }

    private static StopPlan Plan(List<DiaStopView>? dia, List<StationPlanView>? plan = null)
    {
        var p = new StopPlan();
        p.Set(plan ?? [], dia);
        return p;
    }

    /// <summary>シナリオで通過の駅でも、列番のダイヤで止まるなら、停車予告を鳴らして開け、閉める。終着はダイヤで決める。</summary>
    private static void DiaStopsDoors(Action<bool, string> need)
    {
        var r = new Ride(Line(stopsAtB: false), Plan(Dia()), "101").RunTo(1000, "乙信号", ["乙T"]);
        need(r.Pressed.SequenceEqual(["DoorOpnLeft", "DoorClsLeft", "DoorClsRight"]), $"シナリオで通過・ダイヤで停車の駅で開け閉めする（{string.Join("・", r.Pressed)}、{r.Note}）");
        need(r.Noticed.SequenceEqual(["乙"]), $"その駅の停車予告が鳴る（{string.Join("・", r.Noticed)}）");
        r.RunTo(2000, "丙出発1", ["丙1T"]);
        need(r.Last.Station == "丙" && r.Pressed.Count == 6, $"次の停車駅も扱う（{r.Last.Station}、{string.Join("・", r.Pressed)}）");

        var end = new Ride(Line(), Plan(Dia(last: "丙")), "101").RunTo(1000, "乙信号", ["乙T"]).RunTo(2000, "丙出発1", ["丙1T"]);
        need(end.Pressed.Count == 4 && end.Pressed[^1] == "DoorOpnLeft", $"シナリオが先へ続いても、ダイヤの終着では開けたままにする（{string.Join("・", end.Pressed)}、{end.Note}）");

        // ダイヤにない駅名（信号場など）は、サーバーの予定で決める
        var planOnly = Plan(Dia().Where(x => x.Name != "乙").ToList(), [new() { Name = "乙", StopType = "停車" }]).Apply(Line(stopsAtB: false));
        need(planOnly[1].Stops, "ダイヤの一覧にない駅は、サーバーの予定の停車を使う");
    }

    /// <summary>シナリオで停車・ダイヤで通過の駅は止まる駅にしない。最初と最後の駅・運転停車は残す。</summary>
    private static void DiaPasses(Action<bool, string> need)
    {
        var r = new Ride(Line(), Plan(Dia(b: "通過")), "201C");
        for (var d = 600; d > 0; d -= 5) r.Step(1000 - d, 60, [], new GameSignal("乙信号", "G", d + 10));
        need(r.Last.Station == "丙" && r.Noticed.Count == 0, $"ダイヤで通過の駅は停車予告を鳴らさず、その先の駅を出す（{r.Last.Station}）");

        // シナリオに合わせてその駅に止まっても、次の駅の名前で知らせない
        r.RunTo(1000, "乙信号", ["乙T"], 5, 5);
        need(r.Pressed.Count == 0 && r.Messages.Count == 0, $"ダイヤで通過の駅に止まっても、開けず、知らせない（{string.Join("・", r.Messages)}）");

        // 止まっている間に予定が届いて停車駅になれば、開ける
        var plan = Plan(null);
        var late = new Ride(Line(stopsAtB: false), plan, "101").RunTo(1000, "乙信号", ["乙T"], 5);
        need(late.Pressed.Count == 0, "前提: 予定が届くまではシナリオどおり通過の駅");
        plan.Set([], Dia());
        late.RunTo(1000, "乙信号", ["乙T"], 5, 0);
        need(late.Pressed.SequenceEqual(["DoorOpnLeft"]), $"止まったあとに予定が届いても開ける（{string.Join("・", late.Pressed)}、{late.Note}）");

        var all = Dia().Select(x => new DiaStopView { Name = x.Name, StopType = "通過" }).ToList();
        var kept = Plan(all).Apply([.. Line().Select((s, i) => i == 2 ? s with { Operation = true } : s)]);
        need(kept.Select(s => s.Stops).SequenceEqual([true, false, true, true]), $"最初・最後の駅と運転停車は残す（{string.Join("・", kept.Select(s => s.Stops))}）");

        // 引上線と番線で同じ駅が2つある: 通過の引上線を止まる駅に変えない
        var siding = Plan(Dia()).Apply([new("乙引上線", "乙駅5番上り", false, 500), .. Line()]);
        need(!siding[0].Stops && siding[2].Stops, "同じ駅の引上線を止まる駅に変えない");
    }

    /// <summary>ダイヤ運転でなければシナリオのまま。</summary>
    private static void FreeMode(Action<bool, string> need)
    {
        var stops = Line(stopsAtB: false);
        need(ReferenceEquals(Plan(null, [new() { Name = "乙", StopType = "停車" }]).Apply(stops), stops), "フリー運転では、シナリオの停車駅のまま");
    }

    /// <summary>シナリオで通過の駅は一覧の位置が停目からずれている。そこに止まっても、次の駅までの残りはずれない。</summary>
    private static void Anchor(Action<bool, string> need)
    {
        var r = new Ride(Line(stopsAtB: false, shiftB: 40), Plan(Dia()), "101").RunTo(1000, "乙信号", ["乙T"], 40);
        r.Step(1100, 60, []);
        need(r.Last.Station == "丙" && Math.Abs(r.Last.Remaining - 900) < 1, $"次の駅までの残りは 900m（{r.Last.Station} {r.Last.Remaining:0}m）");

        // 停目の位置が違う番線に入り、停目から 1.5m ずれて長く止まっても、起点はずれていかない（ホームの位置の数え方も）
        var table = new StopTargetTable
        {
            Targets =
            [
                new() { Station = "丙", Dir = "up", Track = "1", Signal = "丙出発1", Before = 10, Circuit = "丙1T", Markers = [new() { Cars = 6, Offset = 20 }] },
                new() { Station = "丙", Dir = "up", Track = "2", Signal = "丙出発2", Before = 10, Circuit = "丙2T" },
            ],
        };
        var stops = Line(trackC: "2").Select(s => s.Name == "丙" ? s with { ScenarioPasses = true } : s with { Stops = s.Name != "乙" }).ToList();
        foreach (var d in new[] { new StopDistance(table), new StopDistance(table, true, 50) })
        {
            StopDistanceResult At(double pos, double v, double? signal) => d.Update(new StopDistanceInput(pos, v, 6, stops, signal is { } m ? [new GameSignal("丙出発1", "G", m)] : [], ["丙1T"]));
            At(0, 0, null);
            for (var pos = 100; pos < 1970; pos += 10) At(pos, 60, null);
            for (var i = 0; i < 1000; i++) At(1981.5, 0, 28.5);
            for (var pos = 1990; pos < 2200; pos += 10) At(pos, 60, null);
            var next = At(2200, 60, null);
            need(next.Station == "丁" && Math.Abs(next.Remaining - 800) < 5, $"長く止まったあとも、次の駅までの残りは 800m（{next.Station} {next.Remaining:0}m）");
        }
    }

    /// <summary>入った番線を軌道回路で確かめられないときは、シナリオの番線の側を開けない。</summary>
    private static void Track(Action<bool, string> need)
    {
        // シナリオは2番線（右）、入ったのは1番線（左）。並んでいる出発信号機は両方見える
        Ride Go(string[] circuits) => new Ride(Line(trackC: "2"), Plan(null), "101").RunTo(2000, "丙出発2", circuits, 5);
        var lost = Go([]);
        need(lost.Last is { Kind: StopDistanceKind.Confirmed, TrackSeen: false } && lost.Pressed.Count == 0, $"軌道回路が分からなければ開けない（{string.Join("・", lost.Pressed)}、{lost.Note}）");
        var known = Go(["丙2T"]);
        need(known.Pressed.SequenceEqual(["DoorOpnRight"]), $"軌道回路で2番線と分かれば右を開ける（{string.Join("・", known.Pressed)}）");

        // 1番線の軌道回路に入ったあとで情報が途切れても、1番線のまま
        var r = new Ride(Line(trackC: "2"), Plan(null), "101");
        GameSignal[] Signals(double d) => [new("丙出発1", "G", d + 10), new("丙出発2", "R", d + 10)];
        for (var d = 600.0; d > 0; d -= 5) r.Step(2000 - d, 60, d < 100 ? ["丙1T"] : ["丙手前T"], Signals(d));
        for (var i = 0; i < 50; i++) r.Step(2000, 0, [], Signals(0));
        need(r.Last.Track == "1" && r.Pressed.SequenceEqual(["DoorOpnLeft"]), $"確かめた1番線の側を開ける（{r.Last.Track}番線、{string.Join("・", r.Pressed)}）");
    }

    /// <summary>
    /// 場内信号機で2番線と分かってから、軌道回路に入るまで・外れたあとも2番線のまま。停目を大きく過ぎて止まり、
    /// ゲームが停目へ戻しても、入った番線の側だけを開ける（シナリオは1番線）。
    /// </summary>
    private static void Overrun(Action<bool, string> need)
    {
        // 停目までの残り 300m で場内を過ぎ、100m で2番線の軌道回路に入り、over m 過ぎて止まる
        Ride Enter(double over, List<string> tracks)
        {
            var r = new Ride(Line(), Plan(null), "101").RunTo(1000, "乙信号", ["乙T"], 40);
            for (var d = 700.0; d > -over; d -= 5)
            {
                GameSignal[] signals = d > 300 ? [new("丙場内1", "R", d - 300), new("丙場内2", "Y", d - 300)] : d > -10 ? [new("丙出発1", "R", d + 10), new("丙出発2", "R", d + 10)] : [];
                r.Step(2000 - d, 40, d > 100 ? ["丙手前T"] : ["丙2T"], signals);
                if (d > -50) tracks.Add(r.Last.Station + r.Last.Track);
            }
            r.Pressed.Clear();
            return r;
        }

        // 戻るまでの時間が、開けるまでの待ち時間より短くても長くても同じ。戻った直後に軌道回路が途切れていても、別の回路が残っていても同じ
        foreach (var wait in new[] { 0, 1, 5, 8, 12, 30 })
            foreach (var after in new string[][] { ["丙2T"], [], ["丙先T"] })
            {
                var tracks = new List<string>();
                var r = Enter(60, tracks);
                need(tracks.Distinct().SequenceEqual(["丙2"]), $"場内で分かった2番線から変わらない（{string.Join("・", tracks.Distinct())}）");
                for (var i = 0; i < wait; i++)
                {
                    r.Step(2060, 0, ["丙2T"]);
                    need(r.Last is { Station: "丙", Track: "2" } && Math.Abs(r.Last.Remaining + 60) < 1, $"過ぎて止まっても、その駅の過走として扱う（{r.Last.Station}{r.Last.Track} {r.Last.Remaining:0}m）");
                }
                need(r.Pressed.Count == 0, $"停目を過ぎて止まっている間は開けない（{string.Join("・", r.Pressed)}）");
                for (var i = 0; i < 40; i++) r.Step(2000, 0, i < 10 ? after : ["丙2T"], new GameSignal("丙出発1", "R", 10), new GameSignal("丙出発2", "R", 10));
                need(wait < 12 || r.Messages.Count == 1 && r.Messages[0].Contains("丙: 停目からずれて"), $"過ぎて止まったことを、その駅の名前で1回だけ知らせる（{string.Join("・", r.Messages)}）");
                need(r.Pressed.SequenceEqual(["DoorOpnRight"]), $"戻ったら右を開ける（{wait * 0.1:0.0}秒後、回路 {string.Join("・", after)}: {string.Join("・", r.Pressed)}、{r.Note}）");
            }

        // 過ぎて止まった瞬間に軌道回路の情報が途切れていても同じ
        var blink = Enter(60, []);
        for (var i = 0; i < 20; i++) blink.Step(2060, 0, i < 3 ? [] : ["丙2T"]);
        for (var i = 0; i < 20; i++) blink.Step(2000, 0, ["丙2T"]);
        need(blink.Pressed.SequenceEqual(["DoorOpnRight"]), $"止まった瞬間に軌道回路が途切れていても、戻ったら右を開ける（{string.Join("・", blink.Pressed)}、{blink.Note}）");

        // 同じ駅が続けて並ぶ入換（2番線を出て1番線へ）: 軌道回路で確かめるまで、前の番線の側を開けない
        List<GameStop> shunt = [new("丙", "丙駅2番上り", true, 2000), new("丙", "丙駅1番上り", true, 2500)];
        foreach (var arrived in new[] { false, true })
        {
            var s = new Ride(shunt, Plan(null), "101").RunTo(2000, "丙出発2", ["丙2T"], 40);
            s.Pressed.Clear();
            for (var pos = 2005; pos < 2500; pos += 5) s.Step(pos, 30, pos < 2100 ? ["丙2T"] : ["丙先T"], new GameSignal("丙出発1", "R", 2510 - pos), new GameSignal("丙出発2", "R", 2510 - pos));
            need(s.Last is { Track: "1", TrackSeen: false }, $"前の番線を、次に入る番線として残さない（{s.Last.Track}番線）");
            for (var i = 0; i < 20; i++) s.Step(2500, 0, [arrived ? "丙1T" : "丙先T"], new GameSignal("丙出発1", "R", 10), new GameSignal("丙出発2", "R", 10));
            need(s.Pressed.SequenceEqual(arrived ? ["DoorOpnLeft"] : []), $"入換のあとは、確かめた番線の側だけ開ける（{(arrived ? "回路あり" : "回路なし")}: {string.Join("・", s.Pressed)}、{s.Last.Station}{s.Last.Track} {s.Last.TrackSeen} {s.Last.Remaining:0}m、{s.Note}）");
        }

        // 停目から 30m ずれて止まって発車したあと、最後尾が番線にいるうちに止まっても、過走とは扱わない
        var off = new Ride(Line(), Plan(null), "101").RunTo(1000, "乙信号", ["乙T"], 40);
        for (var pos = 1400; pos < 1970; pos += 5) off.Step(pos, 40, pos < 1900 ? ["丙手前T"] : ["丙1T"], new GameSignal("丙出発1", "G", 2010 - pos));
        for (var i = 0; i < 30; i++) off.Step(1970, 0, ["丙1T"], new GameSignal("丙出発1", "G", 40));
        var told = off.Messages.Count;
        for (var pos = 1975; pos <= 2060; pos += 5) off.Step(pos, 30, ["丙1T"]);
        for (var i = 0; i < 30; i++) off.Step(2060, 0, ["丙1T"]);
        need(off.Last.Station == "丁" && off.Messages.Count == told, $"ずれて止まって発車したあとも、過走と知らせない（{off.Last.Station}、{string.Join("・", off.Messages)}）");

        // 別の番線の場内が開いた・別の番線の軌道回路に入ったら、そちらに変える
        var d2 = new StopDistance(Table);
        string At(double pos, string[] circuits, params GameSignal[] signals) => d2.Update(new StopDistanceInput(pos, 40, 6, Line().Skip(2).ToList(), signals, circuits, Manual: true)).Track;
        need(At(1300, [], new GameSignal("丙場内2", "Y", 300)) == "2" && At(1400, []) == "2", "場内が見えなくなっても2番線");
        need(At(1450, [], new GameSignal("丙場内2", "R", 150), new GameSignal("丙場内1", "Y", 150)) == "1" && At(1500, []) == "1", "1番線の場内が開いたら1番線");
        need(At(1900, ["丙2T"]) == "2" && At(1950, ["丙先T"]) == "2", "2番線の軌道回路に入ったら2番線");
        need(At(1960, ["丙1T"]) == "1", "1番線の軌道回路に入ったら1番線");

        // 停目に止まって発車したあと、最後尾が番線にいるうちに止まっても、過走とは扱わない
        var left = new Ride(Line(), Plan(null), "101").RunTo(2000, "丙出発1", ["丙1T"], 40);
        for (var pos = 2005; pos <= 2060; pos += 5) left.Step(pos, 30, ["丙1T"]);
        for (var i = 0; i < 30; i++) left.Step(2060, 0, ["丙1T"]);
        need(left.Last.Station == "丁" && left.Messages.Count == 0, $"発車後に止まっても、過走と知らせない（{left.Last.Station}、{string.Join("・", left.Messages)}）");
    }

    /// <summary>終着のホームから同じ駅の引上線へ動く列車は、乗降のあとに閉めて発車の合図をする。引き上げない終着は開けたまま。</summary>
    private static void Shunt(Action<bool, string> need)
    {
        string[] once = ["DoorOpnLeft", "DoorClsLeft", "DoorClsRight"];
        var dia = Dia(last: "丙");
        // 引上線の停止位置名は、番線の番号のものと「引上」のものがある
        foreach (var siding in new GameStop[] { new("丙引上線", "丙駅5番上り", true, 2400, true), new("丙引上線", "丙駅引上上り", true, 2400, true) })
            foreach (var number in new[] { "101", "回101" })
            {
                List<GameStop> stops = [.. Line().Take(3), siding];
                var r = new Ride(stops, Plan(dia), number).RunTo(2000, "丙出発1", ["丙1T"]);
                need(r.Pressed.SequenceEqual(once) && r.Note.Contains("発車の合図"), $"{number}: {siding.StopPosName}へ引き上げる前に閉める（{string.Join("・", r.Pressed)}、{r.Note}）");
                // 引上線まで動いても、ドアは扱わない
                for (var pos = 2005.0; pos < 2400; pos += 5) r.Step(pos, 30, pos < 2100 ? ["丙1T"] : ["丙引上T"]);
                for (var i = 0; i < 100; i++) r.Step(2400, 0, ["丙引上T"]);
                need(r.Pressed.SequenceEqual(once) && !r.Messages.Any(m => m.Contains("開いたまま")), $"{number}: 引上線では開けない（{string.Join("・", r.Pressed)}、{string.Join("・", r.Messages)}）");
            }

        foreach (var number in new[] { "101", "回101" })
        {
            var stay = new Ride([.. Line().Take(3)], Plan(dia), number).RunTo(2000, "丙出発1", ["丙1T"]);
            need(stay.Pressed.SequenceEqual(["DoorOpnLeft"]), $"{number}: 引き上げない終着は開けたまま（{string.Join("・", stay.Pressed)}、{stay.Note}）");
        }
        need(!StopPlan.ShuntsNext(Line(), 2) && !StopPlan.ShuntsNext(Line(), 3) && !StopPlan.ShuntsNext(Line(), -1), "次に止まるのが別の駅・最後の駅・駅がないときは、引き上げとしない");
        need(!StopPlan.ShuntsNext([new("江ノ原", "江ノ原駅下り", true, 0), new("江ノ原信号場", "江ノ原信号場下り", true, 900)], 0), "名前の始まりが同じ別の駅は、引き上げとしない");
        need(!StopPlan.ShuntsNext([Line()[2], new("丙引上線", "丙駅5番上り", false, 2400), Line()[3]], 0), "通過する引上線は、引き上げとしない");
    }

    /// <summary>自動運転（Manual でない）の番線・残り・目指す駅は、番線の保持と過走した駅の扱いで変わらない。</summary>
    private static void AutoUnchanged(Action<bool, string> need)
    {
        var d = new StopDistance(Table);
        StopDistanceResult At(double pos, double v, string[] circuits, params GameSignal[] signals) => d.Update(new StopDistanceInput(pos, v, 6, Line().Skip(2).ToList(), signals, circuits));
        need(At(1300, 40, ["丙手前T"], new GameSignal("丙場内2", "Y", 300)).Track == "2", "前提: 場内で2番線と分かる");
        need(At(1700, 40, ["丙手前T"]) is { Track: "1", Kind: StopDistanceKind.Rough }, "場内を過ぎたら、軌道回路に入るまでシナリオの番線");
        At(1950, 40, ["丙2T"], new GameSignal("丙出発2", "R", 60));
        need(At(2060, 40, ["丙2T"]).Station == "丁" && At(2060, 0, ["丙2T"]).Station == "丁", "停目を大きく過ぎたら、止まっても次の駅を目指す");
    }

    /// <summary>回送は途中の駅で開けない。終着はホームのある番線だけ開ける。</summary>
    private static void Deadhead(Action<bool, string> need)
    {
        foreach (var number in new[] { "回101", "臨回101", "試101" })
        {
            var r = new Ride(Line(), Plan(null), number).RunTo(1000, "乙信号", ["乙T"], 5);
            need(r.Pressed.Count == 0, $"{number} は、シナリオが営業列車でも途中の駅で開けない（{string.Join("・", r.Pressed)}）");
        }
        Ride End(string track) => new Ride([new("甲", "甲駅上り", true, 0), new("丁", $"丁駅{track}番上り", true, 3000)], Plan(null), "回101").RunTo(3000, $"丁出発{track}", [$"丁{track}T"], 5);
        need(End("5").Pressed.Count == 0, "回送の終着が客扱いしない番線なら開けない");
        need(End("1").Pressed.SequenceEqual(["DoorOpnLeft"]), "回送の終着がホームのある番線なら開ける（折り返して営業列車になる）");
        need(new Ride(Line(), Plan(null), "臨101").RunTo(1000, "乙信号", ["乙T"], 5).Pressed.Count == 1, "臨時の営業列車は開ける");
    }

    /// <summary>サーバーは、進路を扱わない駅も含めて、列番のダイヤの停車・通過と終着を送る。</summary>
    private static void ServerStops(string root, Action<bool, string> need)
    {
        var temp = Directory.CreateTempSubdirectory("gokko-stops-");
        try
        {
            var dir = Path.Combine(root, "Gokko.Server", "Data");
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            var central = new CentralControl(clock);
            var players = new PlayerRegistry(data, central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), new CrewRoster(temp.FullName), new EventStops());
            central.SetDiaMode(true);
            clock.Set(new TimeSpan(12, 56, 0), false);

            RouteEngine.Output? Out(string train)
            {
                if (!players.IsJoined("me")) players.Add("me", ShareMode.Shared, "c-me");
                players.ApplyReport("me", new ClientReport { TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, TrackCircuits = ["TH70_1RAT"] });
                routes.Tick();
                return routes.GetOutput("me");
            }
            string? Kind(RouteEngine.Output? o, string station) => o?.DiaStops?.FirstOrDefault(x => x.Name == station)?.StopType;

            // 普通は河原崎（進路を扱わない駅）に止まる。準急は通るが、ダイヤには河原崎が書かれていない
            string Number(string type, bool written) => rail.BaseDia.Values.First(d => d.Type == type && int.Parse(new string(d.Number.Where(char.IsDigit).ToArray())) % 2 == 0
                && d.Stops.Any(s => s.Name == "河原崎") == written && d.Stops.Any(s => s.Name == "浜園") && d.Stops.Any(s => s.Name == "館浜")).Number;
            var local = Number("普通", true);
            var o = Out(local);
            need(Kind(o, "河原崎") == "停車" && o!.DiaDeps!.ContainsKey("河原崎"), $"{local} の河原崎は停車（{Kind(o, "河原崎") ?? "なし"}）");
            var lastStop = rail.BaseDia[local].Stops[^1];
            need(o?.DiaStops?.Where(x => x.Terminal).Select(x => x.Name).SequenceEqual(lastStop.StationId != null ? [lastStop.Name] : []) == true, $"{local} の終着は、ダイヤの最後の駅だけ");
            var express = Number("準急", false);
            o = Out(express);
            need(Kind(o, "河原崎") == "通過" && !o!.DiaDeps!.ContainsKey("河原崎"), $"{express} の河原崎は通過（{Kind(o, "河原崎") ?? "なし"}）");

            // 臨時停車・臨時の運転停車・打ち切り
            foreach (var (kind, sent) in new[] { ("停車", "停車"), ("運転停車", "運転停車"), ("打ち切り", "停車") })
            {
                central.SetStop(express, "TH74", kind, InstructionSource.Dispatcher);
                var view = Out(express)?.DiaStops?.FirstOrDefault(x => x.Name == "河原崎");
                need(view?.StopType == sent && view.Terminal == (kind == "打ち切り"), $"{express} の河原崎を{kind}にすると、{sent}で送る（{view?.StopType}）");
            }

            central.SetDiaMode(false);
            need(Out(express) is { DiaStops: null }, "ダイヤ運転でなければ送らない");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }
}

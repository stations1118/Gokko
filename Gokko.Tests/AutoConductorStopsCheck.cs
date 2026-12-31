using System.Net;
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
        foreach (var check in new Action<Action<bool, string>>[] { DiaStopsDoors, DiaPasses, FreeMode, Anchor, Track, Overrun, Shunt, PositionTable, PositionMeter, PositionDoors, PositionSwitch, AutoUnchanged, Deadhead, n => ServerStops(root, n) })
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

        public bool SignalClear { get; set; } = true;
        public List<string> Pressed { get; } = [];
        public List<string> Noticed { get; } = [];
        public StopDistanceResult Last { get; private set; } = StopDistanceResult.Nothing;
        public string Note => _conductor.Note;
        public List<string> Messages { get; } = [];

        /// <summary>自列車の位置から出す残り。Position は走った距離から、ゲームで届く位置（届かなければ null）を返す。Meter がなければ使わない。</summary>
        public StopPositionMeter? Meter { get; set; }
        public Func<double, GamePosition?>? Position { get; set; }
        public long Now => _now;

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
            var position = Meter?.Update(Last, _distance.MarkerOffset(Last, 6), 6, pos, speed, Position?.Invoke(pos), _now);
            var door = StopDistance.DoorFor(Table, Last, position != null);
            _conductor.Step(new AutoConductorInput(true, speed, _closed, TimeSpan.FromHours(10) + TimeSpan.FromMilliseconds(_now), Last.Key, Last.Station,
                index < 0 ? "" : plan.Kind(Last.Station, scenario, number, terminal), null, terminal && !StopPlan.ShuntsNext(applied, index), door?.Side,
                door == null ? null : position is { } p ? StopDistance.WithinDoor(p, null, door.Before, door.After) : StopDistance.WithinDoor(Last.Remaining, Last.Game, door.Before, door.After), SignalClear,
                Last.Kind == StopDistanceKind.None ? null : position ?? Last.Remaining), _now);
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

        // 入換の信号機が停止の間は開けたまま待ち、開いたら閉める
        var wait = new Ride([.. Line().Take(3), new("丙引上線", "丙駅5番上り", true, 2400, true)], Plan(dia), "101") { SignalClear = false }.RunTo(2000, "丙出発1", ["丙1T"]);
        need(wait.Pressed.SequenceEqual(["DoorOpnLeft"]) && wait.Messages.Count == 0, $"入換の信号機が停止の間は、開けたまま待つ（{string.Join("・", wait.Pressed)}、{wait.Note}）");
        wait.SignalClear = true;
        for (var i = 0; i < 300; i++) wait.Step(2000, 0, ["丙1T"], new GameSignal("丙出発1", "G", 10));
        need(wait.Pressed.SequenceEqual(once), $"入換の信号機が開いたら閉める（{string.Join("・", wait.Pressed)}、{wait.Note}）");

        foreach (var number in new[] { "101", "回101" })
        {
            var stay = new Ride([.. Line().Take(3)], Plan(dia), number).RunTo(2000, "丙出発1", ["丙1T"]);
            need(stay.Pressed.SequenceEqual(["DoorOpnLeft"]), $"{number}: 引き上げない終着は開けたまま（{string.Join("・", stay.Pressed)}、{stay.Note}）");
        }
        need(!StopPlan.ShuntsNext(Line(), 2) && !StopPlan.ShuntsNext(Line(), 3) && !StopPlan.ShuntsNext(Line(), -1), "次に止まるのが別の駅・最後の駅・駅がないときは、引き上げとしない");
        need(!StopPlan.ShuntsNext([new("江ノ原", "江ノ原駅下り", true, 0), new("江ノ原信号場", "江ノ原信号場下り", true, 900)], 0), "名前の始まりが同じ別の駅は、引き上げとしない");
        need(!StopPlan.ShuntsNext([Line()[2], new("丙引上線", "丙駅5番上り", false, 2400), Line()[3]], 0), "通過する引上線は、引き上げとしない");
    }

    // ---- 自列車の位置と停止位置の表（値はどれも作り物。線の「走った距離」に 50000m を足した位置に停目がある） ----

    private const string PositionCsv = "\uFEFFdir,station,track,offset,pos\r\nup,乙,,0,51000\r\nup,丙,1,0,52000\r\nup,丙,2,0,52000\r\nup,丁,1,0,53000\r\n" +
                                       "down,戊,1,0,9000\r\ndown,戊,1,20,9020.5\r\ndown,戊,1,80,9082\r\ndown,戊,,0,8000\r\ndown,戊,,20,8020.5\r\n";

    private static void PositionTable(Action<bool, string> need)
    {
        var t = StopPositionTable.Parse(PositionCsv);
        need(t is { Count: 9 }, $"見出しと BOM を除いて読む（{t?.Count}行）");
        need(t?.Find("down", "戊", "1", 20) == 9020.5, "番線と offset の行をそのまま使う");
        need(t?.Find("down", "戊", "3", 20) == 8020.5, "番線の行がなければ番線のない行");
        need(t?.Find("down", "戊", "1", 40) == null, "番線の行にない offset は、足し引きも番線のない行への読み替えもしない");
        need(t?.Find("up", "戊", "1", 0) == null && t?.Find("up", "己", "", 0) == null, "方向・駅の行がなければ null");

        // 読み込み: 合い札を付けて読む。サーバーに表がないときだけ Missing
        (StopPositionTable? Table, bool Missing) Load(HttpStatusCode status, string body, string token = "tok", bool fail = false)
        {
            using var http = new HttpClient(new Reply(req =>
                fail ? throw new HttpRequestException() : new HttpResponseMessage(req.Headers.GetValues("X-Crew-Token").Single() == "tok" ? status : HttpStatusCode.Unauthorized) { Content = new StringContent(body) }));
            return StopPositionTable.LoadAsync(http, "http://localhost/", token).GetAwaiter().GetResult();
        }
        need(Load(HttpStatusCode.OK, PositionCsv) is { Table.Count: 9, Missing: false }, "読めたら表を返す");
        need(Load(HttpStatusCode.NotFound, "") is { Table: null, Missing: true }, "404 は表がない");
        need(Load(HttpStatusCode.OK, PositionCsv, "old") is { Table: null, Missing: false } && Load(HttpStatusCode.OK, "", fail: true) is { Table: null, Missing: false }
            && Load(HttpStatusCode.OK, PositionCsv, "合い\n札") is { Table: null, Missing: false }, "未ログイン・通信エラー・使えない合い札は、あとで取り直す");
        need(StopPositionTable.Parse("<html></html>") == null && StopPositionTable.Parse("") == null && StopPositionTable.Parse("up,乙,,x,1\nup,乙,,0,NaN\nup,,,0,1\nleft,乙,,0,1") == null, "読める行がなければ null");
    }

    private sealed class Reply(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Yield();
            return answer(request);
        }
    }

    /// <summary>残りの向き・両数・使わない条件。</summary>
    private static void PositionMeter(Action<bool, string> need)
    {
        StopTarget Markers() => new() { Station = "戊", Dir = "down", Track = "1", Signal = "戊出発1", Before = 10, Markers = [new() { Cars = 6, Offset = 0 }, new() { Cars = 4, Offset = 20 }, new() { Cars = 2, Offset = 80 }] };
        var distance = new StopDistance(new StopTargetTable { Targets = [Markers()] });
        double? R(int cars, double kilometer, double rough = 0, double speed = 0, double traveled = 700, GamePosition? at = null, long now = 1000, StopDistanceKind kind = StopDistanceKind.Confirmed, string station = "戊", string dir = "down")
        {
            var stop = new StopDistanceResult(rough, kind, station, "1", "1", Dir: dir, Key: "k", TrackSeen: true);
            return new StopPositionMeter { Table = StopPositionTable.Parse(PositionCsv) }.Update(stop, distance.MarkerOffset(stop, cars), cars, traveled, speed, at ?? new GamePosition(kilometer, 700, 1000), now);
        }
        bool Is(double? v, double want) => v is { } x && Math.Abs(x - want) < 0.001;
        need(Is(R(6, 9001.5), 1.5) && Is(R(6, 8998.5), -1.5), "下りは位置が減る（手前がプラス）");
        need(Is(R(4, 9021), 0.5) && Is(R(2, 9082), 0), "両数の停目の行を使う");
        var up = new StopDistanceResult(1, StopDistanceKind.Confirmed, "丙", "2", "1", Dir: "up", Key: "k", TrackSeen: true);
        need(Is(new StopPositionMeter { Table = StopPositionTable.Parse(PositionCsv) }.Update(up, 0, 6, 0, 0, new GamePosition(51998.8, 0, 0), 0), 1.2), "上りは位置が増える。入った番線の行を使う");
        need(Is(R(6, 9010, rough: 6, traveled: 703), 7), "届いたあとに走った距離の分を進める");
        need(R(6, 9001, kind: StopDistanceKind.None) == null && R(6, 9001, station: "庚") == null, "止まる駅がない・停目の表に行がないときは使わない");
        need(R(6, 9001, now: 1000 + StopPositionMeter.MaxAgeMs + 1) == null, "古い位置は使わない");
        need(new StopPositionMeter().Update(up, 0, 6, 0, 0, new GamePosition(51999, 0, 0), 0) == null, "停止位置の表がなければ使わない");
        need(R(6, 9000, rough: 6) == null && Is(R(6, 9000, rough: 4), 0), "信号機から出した残りと 5m より食い違えば使わない");
        need(R(6, 9000, rough: 31, kind: StopDistanceKind.Rough) == null && Is(R(6, 9000, rough: 20, kind: StopDistanceKind.Rough), 0), "ゲームの距離から出した残りとは 30m まで");

        // 走っているのに位置が変わらなければ使わない。また変われば使う
        var frozen = new StopPositionMeter { Table = StopPositionTable.Parse(PositionCsv) };
        double? F(double traveled, double km) => frozen.Update(up with { Remaining = 2000 - traveled }, 0, 6, traveled, 60, new GamePosition(km, traveled, 0), 0);
        need(Is(F(1900, 51900), 100) && Is(F(1904, 51904), 96) && F(1912, 51904) == null && Is(F(1920, 51920), 80), "位置の更新が止まっている間は使わない");
        need(Is(F(1924, 51920), 76), "止まったとみなすまでの間も、位置が最後に変わったところから走った距離で数える");

        // ゲームが列車を動かしたとき、位置のデータが先に届いても、あとに届いても、残りは停目までの距離とずれない
        var held = new StopPositionMeter { Table = StopPositionTable.Parse(PositionCsv) };
        double? H(double traveled, double kilometer, double at, double speed = 0, string key = "k", double rough = double.NaN) =>
            held.Update(up with { Key = key, Remaining = double.IsNaN(rough) ? 2000 - traveled : rough }, 0, 6, traveled, speed, new GamePosition(kilometer, at, 0), 0);
        need(Is(H(2008, 52008, 2008), -8) && Is(H(2000, 52008, 2008), 0) && Is(H(2000, 52000, 2000), 0), "走った距離が先に動いても、残りは 0m");
        held.Reset();
        need(Is(H(2008, 52008, 2008), -8) && Is(H(2008, 52000, 2000), -8) && Is(H(2000, 52000, 2000), 0), "位置のデータが先に届いても、走った距離が動くまでは -8m のまま");

        // 止まっている間に使い始めたら、位置が飛んでも・信号機の値が変わっても使い続ける。走り出す・駅が変わると、使い始める条件から見直す
        held.Reset();
        need(Is(H(2001, 52001, 2001), -1) && Is(H(2001, 60000, 2001), -1) && Is(H(2001, 52001, 2001, rough: 20), -1), "止まっている間は使い続ける");
        need(H(2001, 52001, 2001, speed: 2, rough: 20) == null, "走り出したら見直す");
        need(Is(H(2001, 52001, 2001), -1) && H(2001, 52001, 2001, key: "k2", rough: 20) == null, "駅が変わったら見直す");
    }

    /// <summary>位置から出した残りで開ける・開けない。信号機は停目から 2.5m ずれた所にあるものとして走らせる（開く幅は 1m）。</summary>
    private static void PositionDoors(Action<bool, string> need)
    {
        const double Shift = 2.5;
        Ride Go(double at, bool meter = true, List<GameStop>? stops = null, StopPlan? plan = null, string number = "101", string signal = "乙信号", string[]? circuits = null, double target = 1000, double signalShift = Shift, bool sees = true, double seconds = 5)
        {
            var r = new Ride(stops ?? Line(shiftB: 12), plan ?? Plan(null), number) { Meter = meter ? new() { Table = StopPositionTable.Parse(PositionCsv) } : null };
            r.Position = x => new GamePosition(50000 + x, x, r.Now);
            GameSignal[] Signals(double pos) => sees ? [new(signal, "G", target + 10 + signalShift - pos)] : [];
            for (var d = 600.0; d > 0; d -= 5) r.Step(at - d, 60, [], Signals(at - d));
            for (var t = 0.0; t < seconds; t += 0.1) r.Step(at, 0, circuits ?? ["乙T"], Signals(at));
            return r;
        }
        string[] left = ["DoorOpnLeft"], right = ["DoorOpnRight"];
        string Show(Ride r) => $"{string.Join("・", r.Pressed)}、{r.Note}";

        need(Go(1000, meter: false) is { Pressed.Count: 0 }, "前提: 信号機から出した残りだけでは開かない");
        var ok = Go(1000);
        need(ok.Pressed.SequenceEqual(left) && ok.Messages.Count == 0, $"位置から出した残りが範囲内なら開ける（{Show(ok)}）");
        // 信号機の値だけが範囲に入っていても、位置から出した残りが範囲の外なら開けない
        need(Go(1002.5, meter: false).Pressed.SequenceEqual(left) && Go(1002.5).Pressed.Count == 0, "位置から出した残りを優先する（範囲の外なら開けない）");
        need(Go(998.5).Pressed.Count == 0 && Go(1001.5).Pressed.Count == 0 && Go(999.2).Pressed.SequenceEqual(left), "開く幅は表のまま");
        need(Go(1000, sees: false, stops: Line()).Pressed.SequenceEqual(left), "信号機が見えなくても、位置から残りが出れば開ける");
        need(Go(1000, signalShift: 8).Pressed.Count == 0, "信号機と大きく食い違えば、信号機の方式に戻る");
        need(Go(1040).Pressed.Count == 0 && Go(1100).Pressed.Count == 0, "停目を大きく過ぎたら開けない");
        need(Go(1000, stops: Line(stopsAtB: false)).Pressed.Count == 0, "通過する駅では開けない");
        need(Go(1000, stops: Line(stopsAtB: false, shiftB: 12), plan: Plan(Dia())).Pressed.SequenceEqual(left), "シナリオで通過・ダイヤで停車の駅は開ける");
        need(Go(1000, stops: [.. Line().Select(s => s with { Operation = true })]).Pressed.Count == 0, "運転停車では開けない");
        need(Go(1000, number: "回101").Pressed.Count == 0, "回送の途中の駅では開けない");

        // 番線
        Ride C(string scenario, string track, string[] circuits) => Go(2000, stops: Line(trackC: scenario).Where(s => s.Name != "乙").ToList(), signal: $"丙出発{track}", circuits: circuits, target: 2000);
        need(C("1", "2", ["丙2T"]).Pressed.SequenceEqual(right) && C("2", "1", ["丙1T"]).Pressed.SequenceEqual(left), "シナリオと違う番線では、入った番線の側を開ける");
        need(C("2", "2", []).Pressed.Count == 0, "番線を軌道回路で確かめられなければ開けない");
    }

    /// <summary>止まっている間に位置・表の有無が変わっても、開け閉めと知らせを繰り返さない。</summary>
    private static void PositionSwitch(Action<bool, string> need)
    {
        // 停目の at で止まり、周期ごとに位置が届くか（has）・表があるか（table）を変える
        Ride Stop(Func<int, bool> has, Func<int, bool> table, Func<int, double> at, int steps = 60)
        {
            var read = StopPositionTable.Parse(PositionCsv);
            var r = new Ride(Line(shiftB: 12), Plan(null), "101") { Meter = new() { Table = table(-1) ? read : null } };
            var on = has(-1);
            r.Position = x => on ? new GamePosition(50000 + x, x, r.Now) : null;
            for (var d = 600.0; d > 0; d -= 5) r.Step(at(0) - d, 60, [], new GameSignal("乙信号", "R", 1012.5 - at(0) + d));
            for (var i = 0; i < steps; i++)
            {
                on = has(i);
                r.Meter!.Table = table(i) ? read : null;
                r.Step(at(i), 0, ["乙T"], new GameSignal("乙信号", "R", 1012.5 - at(i)));
            }
            return r;
        }
        string Show(Ride r) => $"{string.Join("・", r.Pressed)}、{string.Join("・", r.Messages)}";
        bool Once(Ride r, int messages) => r.Pressed.SequenceEqual(["DoorOpnLeft"]) && r.Messages.Count == messages;

        foreach (var period in new[] { 1, 3, 12, 25 })
        {
            var blink = Stop(i => i / period % 2 == 0, _ => true, _ => 1000);
            need(Once(blink, 0), $"位置が{period}周期ごとに途切れても、1回だけ開ける（{Show(blink)}）");
            var late = Stop(i => i / period % 2 == 1, _ => true, _ => 1000);
            need(late.Pressed.SequenceEqual(["DoorOpnLeft"]) && late.Messages.Count <= 1, $"位置が{period}周期遅れて届き、途切れても、1回だけ開ける（{Show(late)}）");
        }
        var lost = Stop(i => i < 3, _ => true, _ => 1000);
        need(Once(lost, 0), $"開ける前に位置が途切れても開ける（{Show(lost)}）");
        var loaded = Stop(_ => true, i => i >= 30, _ => 1000);
        need(Once(loaded, 1), $"止まってから表が読めたら、1回だけ知らせて1回だけ開ける（{Show(loaded)}）");
        var never = Stop(_ => true, _ => false, _ => 1000);
        need(never.Pressed.Count == 0 && never.Messages.Count == 1, $"表がなければ、信号機の方式のまま（{Show(never)}）");

        // 止まったあと、ゲームが列車を停目へ動かす: 開ける前でも、任せたあとでも、開けたあとでも、開けるのは1回
        foreach (var moved in new[] { 2, 5, 8, 12, 30 })
            foreach (var from in new[] { 992.0, 1000.8, 1008.0 })
            {
                var r = Stop(_ => true, _ => true, i => i < moved ? from : 1000);
                need(r.Pressed.SequenceEqual(["DoorOpnLeft"]) && r.Messages.Count <= 1, $"{from}m に止まり、{moved}周期あとに停目へ動いても、1回だけ開ける（{Show(r)}）");
            }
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

            // 運転停車の駅も、進路を扱わない駅の分まで発車時刻を送る
            foreach (var station in new[] { "名田", "下吉沢", "上吉沢", "三石" })
            {
                var dia = rail.BaseDia.Values.FirstOrDefault(d => d.Stops.Any(s => s.Name == station && s.Stop == "運停"));
                need(dia != null, $"前提: {station} に運転停車するダイヤがある");
                if (dia == null) continue;
                var stop = dia.Stops.First(s => s.Name == station);
                o = Out(dia.Number);
                var dep = o?.DiaDeps?.GetValueOrDefault(station);
                need(Kind(o, station) == "運転停車" && dep != null && TimeSpan.Parse(dep) == TimeSpan.Parse(stop.Dep ?? stop.Arr!),
                    $"{dia.Number} の{station}の運転停車は、発車時刻を送る（{Kind(o, station) ?? "なし"}・{dep ?? "なし"}・ダイヤ {stop.Dep ?? stop.Arr}）");
            }
            central.SetStop(local, data.Line.StationIds.First(id => data.Line.StationName(id) == "河原崎"), "運転停車", InstructionSource.Dispatcher);
            o = Out(local);
            need(Kind(o, "河原崎") == "運転停車" && o!.DiaDeps!.ContainsKey("河原崎"), $"{local} の河原崎を臨時の運転停車にしても、発車時刻を送る");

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

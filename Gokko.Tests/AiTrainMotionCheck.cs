using System.Collections;
using System.Reflection;
using Gokko.Client;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 駅係員のゲームに映す自動運転列車: ブレーキの段と扉（AiTrainPlayer.cs）・在線の一覧（StationStaffs）・サーバーの一覧（AiTrains.Motion.cs）。
/// サーバーは起動しない。--data で見る。
/// </summary>
public static class AiTrainMotionCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var check in new Action<Action<bool, string>>[] { Brakes, Turnback, MirrorHold, OnTime, Late, NoDoors, Emergency, JoinStopped, SignalStop, Stale, n => Server(root, n) })
        {
            try { check(Need); }
            catch (Exception e) { bad.Add($"{check.Method.Name}: {e}"); }
        }
        Console.WriteLine($"自動運転列車を映す: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    /// <summary>
    /// 作り物のサーバーの列車（一定の 2.52km/h/s で止まる）を 0.5 秒ごとに渡し、20ms ごとに AiTrainPlayer を進める。
    /// ゲームの扉は、ボタンを押して 2 秒で開く・閉まる。
    /// </summary>
    private sealed class World
    {
        public double Decel = 2.52;
        public readonly AiTrainPlayer Player;
        public readonly List<(long Ms, string Button)> Pressed = [];
        public readonly List<int> Notches = [];  // 段が変わるごと
        public long Now = 100_000;
        public double Speed, Room, Dwelled;
        public double Cruise;
        public string Number = "1", TurnTo = ""; // TurnTo: 着いた次の周期に変わる列番
        public int JitterMs;                       // 届くのが揺れる幅
        private readonly Queue<(long At, AiTrainMotion Motion)> _late = new();
        public bool Dwelling, TargetIsStop = true, Passenger = true, Terminal, Emergency, SignalClear = true, Departed, Silent;
        public double DepartIn = 60;
        public bool AllClose => _allClose;
        private bool _allClose = true;
        public int? Notch;
        public double? StoppedAt;       // 自分の列車が止まったときの残り
        public long StoppedMs, ReleasedMs, ClosedMs;
        private long _doorMs, _seq;
        private bool _doorTarget = true;

        public World(double speed, double room)
        {
            (Speed, Cruise, Room) = (speed, speed, room);
            Player = new AiTrainPlayer(Press, (_, _) => { });
        }

        private void Press(string button)
        {
            Pressed.Add((Now, button));
            var close = button.StartsWith("DoorCls");
            if (close == _doorTarget) return;
            (_doorTarget, _doorMs) = (close, Now + 2000);
        }

        /// <summary>扉が開いた状態にする（前の列車で開けたまま）。</summary>
        public void LeaveOpen() => (_allClose, _doorTarget) = (false, false);

        public bool Opened => Pressed.Any(p => p.Button.StartsWith("DoorOpn"));

        public void Run(double seconds)
        {
            for (var end = Now + (long)(seconds * 1000); Now < end; Now += 20)
            {
                const double dt = 0.02;
                if (Dwelling)
                {
                    DepartIn -= dt;
                    if (DepartIn <= 0) (Dwelling, Departed, Room, Cruise, TargetIsStop) = (false, true, 1500, 60, true);
                }
                else if (Room > 0.001 || Departed)
                {
                    var allowed = Math.Sqrt(2 * (Decel / 3.6) * Math.Max(0, Room)) * 3.6;
                    Speed = Math.Min(Math.Min(Speed + 2.3 * dt, Cruise), allowed);
                    Room = Math.Max(0, Room - Speed / 3.6 * dt);
                    if (Room < 0.05 && Speed < 3.6)
                    {
                        (Room, Speed) = (0, 0);
                        if (TargetIsStop) Dwelling = true;
                    }
                }

                if (Dwelling && TurnTo.Length > 0 && Now % 200 == 0) (Number, TurnTo) = (TurnTo, "");
                if (!Silent && Now % 500 == 0)
                    _late.Enqueue((Now + (JitterMs > 0 && _seq % 3 == 0 ? JitterMs : 0), new AiTrainMotion
                    {
                        TrainNumber = Number, Seq = ++_seq, ServerMs = Now + 5_000_000, Speed = Speed, TargetRemaining = Room, TargetIsStop = TargetIsStop, Station = "甲",
                        Passenger = Passenger, Terminal = Terminal, Dwelling = Dwelling, DepartInSec = Dwelling ? DepartIn : null,
                        SignalClear = SignalClear, Emergency = Emergency
                    }));
                while (_late.TryPeek(out var next) && next.At <= Now) Player.Receive(_late.Dequeue().Motion, Now);

                if (_doorMs > 0 && Now >= _doorMs)
                {
                    (_allClose, _doorMs) = (_doorTarget, 0);
                    if (AllClose) ClosedMs = Now;
                }

                var before = Player.Speed;
                var notch = Player.Step(true, AllClose, "Left", Now);
                if (notch is { } n && (Notches.Count == 0 || Notches[^1] != n))
                {
                    if (n == 0 && StoppedAt != null && ReleasedMs == 0) ReleasedMs = Now;
                    Notches.Add(n);
                }
                Notch = notch;
                if (StoppedAt == null && before > 0 && Player.Speed == 0) (StoppedAt, StoppedMs) = (Player.Remaining, Now);
            }
        }
    }

    private static void Brakes(Action<bool, string> need)
    {
        foreach (var (speed, room, name, strong) in new[]
                 {
                     (48.6, 130.0, "ホームの130m手前から", false), (48.6, 150.0, "150m手前から", false), (35.0, 400.0, "35km/h", false), (60.0, 600.0, "60km/h", false),
                     (90.0, 800.0, "90km/h", false), (25.0, 300.0, "25km/h の徐行", false), (48.6, 90.0, "残りが足りない", (bool?)true), (12.0, 40.0, "低速の途中から", false)
                 })
        {
            var w = new World(speed, room) { DepartIn = 300, Decel = strong == true ? 3.7 : 2.52 };
            w.Run(120);
            var seq = string.Join(" ", w.Notches);
            Console.WriteLine($"  {name}: 段 {seq}　残り {w.StoppedAt:0.00}m");
            var stop = w.Notches.LastIndexOf(2);
            need(stop >= 0 && w.Notches.Skip(stop + 1).SequenceEqual([5]), $"{name}: 2 で止まり、そのあと 5（{seq}）");
            need(!w.Notches.Contains(1), $"{name}: 抑速（1）を使った（{seq}）");
            need(w.StoppedAt is { } r && Math.Abs(r) <= 2, $"{name}: 止まった位置 {w.StoppedAt:0.00}m");
            var first = w.Notches.FindIndex(n => n > 0);
            var top = w.Notches.IndexOf(w.Notches.Take(stop + 1).Max());
            need(first >= 0 && w.Notches.Skip(top).Take(stop - top + 1).Zip(w.Notches.Skip(top + 1).Take(stop - top)).All(p => p.Second < p.First),
                $"{name}: 段が行ったり来たりする（{seq}）");
            need(strong != true || w.Notches.Any(n => n >= 6), $"{name}: 6・7 を使わない（{seq}）");
            need(strong != false || !w.Notches.Any(n => n >= 6), $"{name}: 6・7 を使う（{seq}）");
        }
    }

    /// <summary>サーバーの列車が先に着いて折り返しの列番に変わっても、段を続けて 2 で止まり、扉を開けて閉める。通信が揺れても段は同じ。</summary>
    private static void Turnback(Action<bool, string> need)
    {
        var w = new World(48.6, 130) { DepartIn = 60, TurnTo = "2" };
        w.Run(100);
        need(w.Notches.Take(4).SequenceEqual([5, 3, 2, 5]) && w.Opened && w.ClosedMs > 0 && w.ReleasedMs > w.ClosedMs, $"折り返し（{string.Join(" ", w.Notches)}）");
        var turned = new World(48.6, 130) { DepartIn = 60 };
        turned.Run(40);
        turned.Number = "2";
        turned.Run(50);
        need(turned.Pressed.Count(p => p.Button == "DoorOpnLeft") == 1 && turned.ClosedMs > 0 && turned.ReleasedMs > turned.ClosedMs, "止まったあとに列番が変わっても、扉は開いたまま続けて閉める");
        var late = new World(48.6, 130) { DepartIn = 60, JitterMs = 450 };
        late.Run(30);
        need(late.Notches.SequenceEqual([5, 3, 2, 5]), $"通信が揺れる（{string.Join(" ", late.Notches)}）");
    }

    private static void OnTime(Action<bool, string> need)
    {
        var w = new World(48.6, 130) { DepartIn = 45 };
        w.Run(80);
        var open = w.Pressed.FirstOrDefault(p => p.Button == "DoorOpnLeft");
        need(open.Button != null && open.Ms - w.StoppedMs is >= 700 and < 2000, $"定刻: 止まってから開ける（{open.Ms - w.StoppedMs}ms）");
        need(w.Departed && w.ClosedMs > 0 && w.AllClose, "定刻: 全閉する");
        var departMs = w.StoppedMs + 45_000;
        need(w.ClosedMs < departMs, $"定刻: 発車までに全閉（{(w.ClosedMs - w.StoppedMs) / 1000.0:0.0}秒後）");
        need(w.ReleasedMs > w.ClosedMs, "定刻: 閉まってから緩解する");
    }

    private static void Late(Action<bool, string> need)
    {
        var w = new World(48.6, 130) { DepartIn = 15 };
        w.Run(60);
        need(w.Opened && w.ClosedMs > 0, "遅れ: 開いて閉まる");
        need(w.ReleasedMs > w.ClosedMs && w.ReleasedMs - w.ClosedMs < 3000, $"遅れ: 閉まってから緩解（閉 {w.ClosedMs} 緩解 {w.ReleasedMs}）");

        // 発車まで分からない間は開けたまま
        var hold = new World(48.6, 130) { DepartIn = 1000 };
        hold.Run(60);
        need(hold.Opened && !hold.AllClose && hold.Notch == 5, "発車まで長ければ開けたまま");
        var end = new World(48.6, 130) { DepartIn = 1000, Terminal = true };
        end.Run(60);
        need(end.Opened && !end.AllClose, "終着は開けたまま");
    }

    private static void NoDoors(Action<bool, string> need)
    {
        var w = new World(48.6, 130) { DepartIn = 20, Passenger = false };
        w.Run(60);
        need(!w.Opened && w.ReleasedMs > 0, "運転停車・回送は開けず、発車で緩める");

        var pass = new World(60, 3000) { TargetIsStop = false, Passenger = false };
        pass.Run(30);
        need(pass.Notches.SequenceEqual([0]) && !pass.Opened, $"通過は段 0（{string.Join(" ", pass.Notches)}）");
    }

    private static void Emergency(Action<bool, string> need)
    {
        var w = new World(60, 3000);
        w.Run(2);
        w.Emergency = true;
        w.Cruise = 0;
        w.Run(30);
        need(w.Notches.SequenceEqual([0, 7]) && w.Player.Speed == 0, $"非常: 7 で止まって保つ（{string.Join(" ", w.Notches)}）");
        w.Emergency = false;
        w.Cruise = 60;
        w.Run(10);
        need(w.Notch == 0, $"非常が解けたら戻る（{string.Join(" ", w.Notches)}）");
    }

    private static void JoinStopped(Action<bool, string> need)
    {
        var w = new World(0, 0) { Dwelling = true, DepartIn = 60 };
        w.Run(10);
        need(w.Notch == 5 && w.Opened, "途中から: 残り 60 秒なら開ける");
        var late = new World(0, 0) { Dwelling = true, DepartIn = 5 };
        late.Run(4);
        need(late.Notch == 5 && !late.Opened, "途中から: 残り 5 秒なら開けない");
        late.Run(5);
        need(!late.Opened && late.Notch == 0, $"途中から: 開けなくても発車で緩める（{string.Join(" ", late.Notches)}）");
        var open = new World(0, 0) { Dwelling = true, DepartIn = 30 };
        open.LeaveOpen();
        open.Run(45);
        need(!open.Opened && open.ClosedMs > 0, "途中から: 扉が開いていれば、開いているものとして閉める");
    }

    private static void SignalStop(Action<bool, string> need)
    {
        var w = new World(48.6, 130) { TargetIsStop = false, SignalClear = false };
        w.Run(40);
        need(w.Notch == 5 && w.Player.Speed == 0 && !w.Opened, $"停止信号の手前: 開けない（{string.Join(" ", w.Notches)}）");
        (w.Room, w.Cruise, w.Departed, w.SignalClear) = (800, 60, true, true);
        w.Run(5);
        need(w.Notch == 0, $"信号が開いたら 0（{string.Join(" ", w.Notches)}）");
    }

    private static void Stale(Action<bool, string> need)
    {
        var w = new World(60, 3000);
        w.Run(2);
        w.Silent = true;
        w.Run(5);
        need(w.Notch == null, "走っていて届かなければ何も出さない");
        var stopped = new World(0, 0) { Dwelling = true, DepartIn = 600 };
        stopped.Run(10);
        stopped.Silent = true;
        stopped.Run(10);
        need(stopped.Notch == 5, "止まっていて届かなければ今のまま");
    }

    private static void Server(string root, Action<bool, string> need)
    {
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var temp = Directory.CreateTempSubdirectory("gokko-motion-");
        try
        {
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var markers = StopMarkers.Load(dir, rail.BaseDia.Values.SelectMany(d => d.Stops).Select(s => s.Name));
            const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

            // 駒野を出て、次に河原崎に止まる列車
            var dia = rail.Dia.Values.OrderBy(d => d.Number, StringComparer.Ordinal).First(d =>
            {
                var i = d.Stops.FindIndex(s => s.Name == "駒野");
                return i >= 0 && i + 1 < d.Stops.Count && d.Stops[i + 1] is { Name: "河原崎", Stop: "停" } && d.Stops[i].Track != null && !rail.IsIdleTrial(d)
                       && d.Stops[i].Dep != null;
            });
            var start = dia.Stops.First(s => s.Name == "駒野");

            // 1本を走らせる。戻り値は周期ごとの位置・速度・停車と、一覧
            (List<(double, double, bool)> Run, List<AiMotionTrain> Items, StationStaffs Staffs, PlayerRegistry Players) Drive(bool staff)
            {
                var clock = new GameClock();
                var central = new CentralControl(clock);
                var players = new PlayerRegistry(data, central);
                var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
                var crew = new CrewRoster(temp.FullName);
                var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), crew, new EventStops());
                var relay = new CrewRelay(null!, NullLogger<CrewRelay>.Instance);
                var ai = new AiTrains(dir, rail, players, clock, routes, central, log, crew, new DutyRosters(dir, rail), relay,
                    new ProtectionRadio(data, players, relay, log), null!, markers);
                var staffs = new StationStaffs(players, StationPlatforms.Load(dir, StopTargets.Build(ai, markers, rail)), NullLogger<StationStaffs>.Instance);
                if (staff) ai.StationStaffPresent = () => true;
                clock.Set(TimeSpan.Parse(start.Dep!) - TimeSpan.FromSeconds(5), false);
                var (ok, message) = ai.Add(dia.Number, 4, "駒野");
                need(ok, $"列車を出す: {message}");
                var train = ((IDictionary)typeof(AiTrains).GetField("_trains", Hidden)!.GetValue(ai)!).Values.Cast<object>().First();
                var id = (string)train.GetType().GetProperty("Id")!.GetValue(train)!;
                var st = rail.Stations[start.StationId!];
                var depart = st.Routes[routes.DirOfTrain(dia.Number)!.Value].Depart[start.Track!.Value];
                ai.Receive(id, new ClientState { Routes = depart.Select(r => new RouteCommand { Interlocking = r.Interlock, RouteName = r.Name }).ToList() }, null);

                clock.Set(TimeSpan.Parse(start.Dep!) + TimeSpan.FromSeconds(1), true);
                var step = typeof(AiTrains).GetMethod("Step", Hidden)!;
                T Read<T>(string name) => (T)train.GetType().GetProperty(name)!.GetValue(train)!;
                var run = new List<(double, double, bool)>();
                var items = new List<AiMotionTrain>();
                var utc = DateTime.UtcNow.AddSeconds(30);
                var arrived = 0;
                for (var i = 0; i < 3000 && arrived < 3; i++)
                {
                    step.Invoke(ai, [train, 0.2, utc.AddSeconds(i * 0.2), false]);
                    ai.PublishMotion(utc.AddSeconds(i * 0.2));
                    run.Add((Read<double>("Head"), Read<double>("Speed"), Read<bool>("Dwelling")));
                    if (ai.MotionTrains.FirstOrDefault() is { } item) items.Add(item);
                    if (run[^1].Item3 && run.Count > 50) arrived++;
                }
                return (run, items, staffs, players);
            }

            var without = Drive(false);
            var with = Drive(true);
            need(without.Items.Count == 0, "駅係員がいなければ一覧を作らない");
            // ロープレ時刻は実時間で進むので、2回の走りの位置の差はわずかに許す
            need(without.Run.Count == with.Run.Count && without.Run.Zip(with.Run).All(p => Math.Abs(p.First.Item1 - p.Second.Item1) < 0.5
                    && Math.Abs(p.First.Item2 - p.Second.Item2) < 0.1 && p.First.Item3 == p.Second.Item3),
                $"駅係員がいてもいなくても走りは同じ（{without.Run.Count}・{with.Run.Count}周期）");
            need(with.Run[^1] is (_, 0, true) && with.Run.Count > 100, $"次の駅に着く（{with.Run.Count}周期）");

            var near = with.Items.Where(x => x.Station == "河原崎").ToList();
            need(near.Count > 0, $"河原崎が一覧に出る（{string.Join(" ", with.Items.Select(x => x.Station).Distinct())}）");
            if (near.Count == 0) return;
            var up = dia.Stops.Count > 0 && near[0].Dir == "up";
            var offset = markers.Choose(up ? Dir.Up : Dir.Down, "河原崎", null, 4)?.Offset ?? 0;
            var last = near[^1];
            Console.WriteLine($"  {dia.Number}（4両・{near[0].Dir}）河原崎: 一覧の残り {near[0].Remaining:0.0}m → {last.Remaining:0.00}m（停目の補正 {offset:0.0}m）");
            need(last.Track == "" && last.Cars == 4, $"番線のない駅の番線（{last.Track}）・両数（{last.Cars}）");
            need(Math.Abs(last.Remaining - offset) < 1, $"着いたときの6両停目までの残りは両数の補正ぶん（{last.Remaining:0.00} と {offset:0.0}）");
            need(near[0].Remaining > 100 && near.Zip(near.Skip(1)).All(p => p.Second.Remaining <= p.First.Remaining + 5), "近づくにつれて残りが減る");
            need(last.Motion is { Dwelling: true, TargetIsStop: true, Passenger: true, TargetRemaining: < 1, Station: "河原崎" }, "着いたあとの送る内容");

            Staffs(with.Staffs, with.Players, last, need);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }

    /// <summary>自動で映しているとき、止まろうとしている列車は、あとから隣の番線に列車が入っても、扉が閉まるまで映し続ける。</summary>
    private static void MirrorHold(Action<bool, string> need)
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var ai in new[] { false, true })
        {
            var who = ai ? "自動運転列車" : "ユーザーの列車";
            StationStaffs.TrainAt At(string train, int since, bool open) => new(train, ai ? "" : train, "1", 0, 120, true, true, open, open, t0.AddSeconds(since), ai);
            var hold = default(StationStaffs.MirrorHold);
            StationStaffs.TrainAt Braking(string train, int since) => At(train, since, false) with { Stopped = false, Stopping = true };
            string? Mirror(double sec, string choice, params StationStaffs.TrainAt[] trains)
            {
                (var m, hold) = StationStaffs.MirrorOf(trains, choice, hold, t0.AddSeconds(sec));
                return m?.Train;
            }

            need(Mirror(20, "", At("A", 0, false), At("B", 10, false)) == "B", $"{who}: 扉が閉まっている間は、あとから来た列車を映す");
            need(Mirror(30, "", At("A", 0, true)) == "A" && Mirror(40, "", At("A", 0, true), At("C", 35, false)) == "A", $"{who}: 扉が開いている間は、通過列車が来ても映し続ける");
            need(Mirror(41, "", At("A", 0, true), At("C", 35, true)) == "A", $"{who}: 隣の列車の扉が開いても、先に映していた列車を続ける");
            need(Mirror(42, "C", At("A", 0, true), At("C", 35, false)) == "C", $"{who}: 選んだ列車を優先する");
            hold = default;
            Mirror(50, "", At("A", 0, true));
            need(Mirror(51, "", At("A", 0, false), At("C", 35, false)) == (ai ? "A" : "C"), $"{who}: 扉が閉まった直後");
            need(Mirror(59, "", At("A", 0, false), At("C", 35, false)) == (ai ? "A" : "C"), $"{who}: 扉が閉まりきってブレーキが緩むまで");
            need(Mirror(61, "", At("A", 0, false), At("C", 35, false)) == "C", $"{who}: 扉が閉まったあとは、あとから来た列車に戻る");
            Mirror(62, "", At("A", 0, true));
            need(Mirror(63, "", At("C", 35, false)) == "C" && Mirror(64, "") == null, $"{who}: 映していた列車がいなくなったら、ほかの列車に替わる");

            // 停車のブレーキから扉が開くまで
            hold = default;
            var pass = At("C", 105, false) with { Stopped = false };
            need(Mirror(100, "", Braking("A", 100)) == "A" && Mirror(106, "", Braking("A", 100), pass) == "A", $"{who}: 停車のブレーキ中は、通過列車が来ても映し続ける");
            need(Mirror(112, "", At("A", 100, false), pass) == "A" && Mirror(114, "", At("A", 100, true), pass) == "A" && Mirror(200, "", At("A", 100, true), pass) == "A",
                $"{who}: 止まって扉が開くまでも、映し続ける");
            hold = default;
            Mirror(100, "", Braking("A", 100));
            need(Mirror(109, "", At("A", 100, false), pass) == "A" && Mirror(111, "", At("A", 100, false), pass) == "C", $"{who}: 止まっても扉が開かない列車は、しばらくで戻る");
            hold = default;
            need(Mirror(106, "", At("A", 100, false) with { Stopped = false }, pass) == "C", $"{who}: 止まろうとしていない列車は、今までどおり替わる");
            hold = default;
            Mirror(100, "", Braking("A", 100));
            var turned = At("B", 101, false) with { Previous = "A" };
            need(Mirror(106, "", turned, pass) == "B" && Mirror(108, "", turned, pass) == "B" && Mirror(112, "", turned, pass) == "C", $"{who}: 折り返しで列番が変わっても、期限まで続ける");
        }
    }

    private static void Staffs(StationStaffs staffs, PlayerRegistry players, AiMotionTrain item, Action<bool, string> need)
    {
        var list = new List<AiMotionTrain> { item };
        staffs.AiTrains = () => list;
        staffs.Add("a", "1");
        staffs.Add("b", "2");
        var platform = "河原崎 " + (item.Dir == "up" ? "上り" : "下り");
        need(staffs.SetPlatform("a", platform).Ok && staffs.SetPlatform("b", platform).Ok, "ホームを選ぶ");
        var view = staffs.ViewOf("a")!;
        need(view.MirrorTrain == item.Train && view.Trains.Any(t => t.TrainNumber == item.Train), "自動運転列車が在線と映す列車に出る");
        need(staffs.TrainsNear("a") is [{ Ai: true }] && staffs.SetMirror("a", item.Train).Ok, "自動運転列車を選べる");
        need(staffs.BroadcastTargets("a").Trains.Count == 0 && staffs.BroadcastTargets("a").Staff.SequenceEqual(["b"]), "放送の宛先に自動運転列車は入らない");
        need(staffs.StaffHearing(item.Train) is ([], []) && staffs.DriversOnPlatforms("河原崎").Count == 0 && !staffs.DoorsOpen(item.Train),
            "非常停止・放送の宛先に自動運転列車は入らない");

        // 自動運転列車が止まろうとしている間に、ユーザーの列車が通過する
        players.Add("pass", ShareMode.Shared, "c-pass");
        void Report(string train, bool brake, float remaining) => players.ApplyReport("pass", new ClientReport
        {
            TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, Speed = 60, BrakeOn = brake,
            PlatformStation = "河原崎", PlatformDir = item.Dir, PlatformTrack = item.Track, PlatformRemaining = remaining, StopRemaining = remaining
        });
        AiMotionTrain Moving(string next) => item with
        {
            DoorsOpen = false, Motion = new AiTrainMotion { TrainNumber = item.Train, Speed = 40, TargetIsStop = true, Station = next }
        };
        staffs.SetPlatform("a", "");
        staffs.SetPlatform("a", platform);
        list[0] = Moving("河原崎");
        Thread.Sleep(300);
        need(staffs.ViewOf("a")!.MirrorTrain == item.Train, "止まろうとしている自動運転列車を映す");
        Report("9001", false, 100);
        Thread.Sleep(300);
        need(staffs.TrainsNear("a").Any(t => t is { Train: "9001", Stopping: false }) && staffs.ViewOf("a")!.MirrorTrain == item.Train, "停車のブレーキ中に通過列車が来ても替わらない");
        list[0] = Moving("ほかの駅");
        Report("9001", true, 100);
        Thread.Sleep(300);
        need(staffs.TrainsNear("a").Single(t => t.Ai).Stopping == false && staffs.TrainsNear("a").Single(t => !t.Ai).Stopping, "発車した自動運転列車と、ブレーキをかけたユーザーの列車");
        Report("9001", true, -30);
        Thread.Sleep(300);
        need(!staffs.TrainsNear("a").Single(t => !t.Ai).Stopping, "停止位置を過ぎたあとのブレーキ");
        players.Remove("pass");
        list[0] = item;

        players.Add("user", ShareMode.Shared, "c-user");
        players.ApplyReport("user", new ClientReport
        {
            TrainNumber = item.Train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true,
            PlatformStation = "河原崎", PlatformDir = item.Dir, PlatformTrack = item.Track
        });
        Thread.Sleep(300); // 在線の一覧は 0.25 秒ごとに作り直す
        need(staffs.TrainsNear("a") is [{ Ai: false, DriverId: "user" }], "同じ列番のユーザーがいれば、ユーザーの列車だけ");
    }
}

using System.Collections;
using System.Reflection;
using System.Text.Json;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>速度規制: 列車に関係する規制・保存・通告券・見込み・自動運転列車の走り。サーバーは起動しない。--data で見る。</summary>
public static class SpeedRestrictionCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        var dir = Path.Combine(root, "Gokko.Server", "Data");
        var data = GameData.Load(dir);
        var rail = RailData.Load(dir, data.Line);
        var temp = Directory.CreateTempSubdirectory("gokko-speed-");
        try
        {
            foreach (var check in new Action[]
                     {
                         () => Views(rail, Need), () => Saving(rail, temp.FullName, Need), () => Loss(data, rail, temp.FullName, Need),
                         () => Notifier(Need), () => Tickets(rail, temp.FullName, Need), () => Motion(data, rail, dir, temp.FullName, Need)
                     })
            {
                try { check(); }
                catch (Exception e) { bad.Add(e.ToString()); }
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
        Console.WriteLine($"速度規制: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private static void Views(RailData rail, Action<bool, string> need)
    {
        var speeds = new SpeedRestrictions(rail, null);
        var utc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        speeds.UtcNow = () => utc;
        need(speeds.ViewsFor("9001", [3]) == null, "規制がなければ null");
        var rule = speeds.Add(9, Dir.Down, 45, "線路支障").Rule!;
        SpeedRestrictionView? One(string train, params int[] zones) => speeds.ViewsFor(train, zones)?.Single();
        need(One("9001", 3) == null, "5ゾーン以上手前は入れない");
        need(One("9001", 5) is { Inside: false, Lifted: false }, "4ゾーン手前は「この先」");
        need(One("9001", 9) is { Inside: true } && One("9001", 9, 10) is { Inside: true }, "範囲内（編成の一部でも）");
        need(One("9001", 10) == null, "抜けたあとは入れない");
        need(One("9002", 13) == null && One("9002", 9) == null, "逆向きは入れない");
        need(One("9001", []) == null && One("", 9) == null && One("回", 9) == null, "位置・列番が分からなければ null");
        need(One("９００１", 9) is { Inside: true }, "全角の列番（車掌の入力）");
        need(One("9001", 9)!.Label.EndsWith("（下り）") && One("9001", 9)!.Stations.Count == 2, "駅間の名前と駅名");
        need(One("9001", 9)!.Lead == 0, "駅間は Lead なし");

        // 終着より先は入れない
        var dia = rail.Dia.Values.OrderBy(d => d.Number, StringComparer.Ordinal).First(d => d.TerminalId is { } t
            && RouteEngine_Dir(d.Number) == Dir.Down && rail.Line.ZoneOfStation(t) is >= 2 and var z && z + 1 < (rail.Line.StationIds.Count - 1) * 2);
        var end = rail.Line.ZoneOfStation(dia.TerminalId!);
        var beyond = speeds.Add(end + 1, Dir.Down, 45, "試験").Rule!;
        need(speeds.ViewsFor(dia.Number, [end - 1])?.Any(v => v.Id == beyond.Id) != true, $"{dia.Number}: 終着より先は入れない");
        need(speeds.ViewsFor("9001", [end - 1])?.Any(v => v.Id == beyond.Id) == true, "ダイヤにない列車は終着を見ない");
        speeds.Remove(beyond.Id);
        utc += TimeSpan.FromSeconds(30);

        speeds.Remove(rule.Id);
        need(One("9001", 9) is { Lifted: true, Inside: true }, "解除の直後は Lifted");
        utc += TimeSpan.FromSeconds(21);
        need(One("9001", 9) == null, "20秒たったら入れない");
    }

    /// <summary>列番の向き（奇数＝下り）。試験で使う列車を選ぶ。</summary>
    private static Dir? RouteEngine_Dir(string number)
    {
        var digit = number.LastOrDefault(char.IsDigit);
        return digit == default ? null : (digit - '0') % 2 == 1 ? Dir.Down : Dir.Up;
    }

    private static void Saving(RailData rail, string temp, Action<bool, string> need)
    {
        var dir = Directory.CreateDirectory(Path.Combine(temp, "save")).FullName;
        var speeds = new SpeedRestrictions(rail, dir);
        var a = speeds.Add(9, Dir.Down, 45, " 線路\n支障 ").Rule;
        var b = speeds.Add(8, Dir.Up, 25, "構内作業").Rule;
        need(a is { Reason: "線路支障" } && b is { Dir: null }, "制御文字を除く・駅構内は両方向");
        need(speeds.Add(9, Dir.Down, 30, "重複").Rule == null && speeds.Add(9, null, 30, "重複").Rule == null, "同じ場所で向きが重なれば断る");
        need(speeds.Add(9, Dir.Up, 30, "逆向き").Rule != null, "逆向きは出せる");
        need(speeds.Add(11, null, 4, "x").Rule == null && speeds.Add(11, null, 111, "x").Rule == null && speeds.Add(11, null, 30, " ").Rule == null
             && speeds.Add(11, null, 30, new string('あ', 31)).Rule == null && speeds.Add(-1, null, 30, "x").Rule == null, "入力の範囲");

        var again = new SpeedRestrictions(rail, dir);
        need(again.List().Count == 3 && again.List()[0] is { Zone: 9, Kmh: 45, Dir: Dir.Down, Reason: "線路支障" }, "作り直しても残る");
        need(again.Remove(a!.Id) && !again.Remove(a.Id), "解除");
        var third = new SpeedRestrictions(rail, dir);
        need(third.List().Count == 2 && third.List().All(r => r.Id != a.Id), "解除したら消える");
        need(third.Add(11, null, 30, "番号").Rule!.Id > 3, "番号は使い回さない");

        var file = Path.Combine(dir, SpeedRestrictions.FileName);
        File.WriteAllText(file, "{ 壊れている");
        need(new SpeedRestrictions(rail, dir).List().Count == 0 && File.Exists(file + ".bad"), "壊れたファイルは .bad に移して空で始める");
    }

    private static void Loss(GameData data, RailData rail, string temp, Action<bool, string> need)
    {
        var speeds = new SpeedRestrictions(rail, Path.Combine(rail.Line.StationIds.Count > 0 ? temp : "", "none"));
        // 下りの普通で、続けて停車する2駅
        var (dia, i) = rail.Dia.Values.OrderBy(d => d.Number, StringComparer.Ordinal)
            .Where(d => d.Type == "普通" && RouteEngine_Dir(d.Number) == Dir.Down)
            .SelectMany(d => Enumerable.Range(0, Math.Max(0, d.Stops.Count - 2)).Select(k => (d, k)))
            .First(x => x.d.Stops[x.k] is { Stop: "停", Dep: not null, StationId: { } a } && x.d.Stops[x.k + 1] is { Stop: "停", Arr: not null, StationId: { } b }
                        && rail.Line.ZoneOfStation(b) == rail.Line.ZoneOfStation(a) + 2);
        var from = rail.Line.ZoneOfStation(dia.Stops[i].StationId!);
        var next = dia.Stops[i + 1];

        var clock = new GameClock();
        var central = new CentralControl(clock);
        var players = new PlayerRegistry(data, central);
        var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
        var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), new CrewRoster(temp), new EventStops());
        central.SetDiaMode(true);
        clock.Set(TimeSpan.Parse(dia.Stops[i].Dep!) + TimeSpan.FromSeconds(30), false);
        players.Add("a", ShareMode.Shared, "c-a");
        for (var n = 0; n < 2; n++)
        {
            players.ApplyReport("a", new ClientReport
            {
                TrainNumber = dia.Number, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, Speed = 40,
                TrackCircuits = [rail.Line.CircuitsOfZone(from + 1).Order(StringComparer.Ordinal).First()]
            });
            routes.Tick();
        }

        TimeSpan? Estimate()
        {
            var json = JsonSerializer.Serialize(routes.Timetable(dia.Number, null), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var doc = JsonDocument.Parse(json);
            var row = doc.RootElement.GetProperty("stops").EnumerateArray().First(s => s.GetProperty("name").GetString() == next.Name);
            return TimeSpan.TryParse(row.GetProperty("actArr").GetString(), out var t) ? t : null;
        }

        var before = Estimate();
        routes.Speeds = speeds;
        need(speeds.LossSeconds("普通", Dir.Down, from, 0, from + 2) == 0, "規制がなければ 0");
        speeds.Add(from + 1, Dir.Down, 15, "試験");
        var loss = speeds.LossSeconds("普通", Dir.Down, from, 0, from + 2);
        need(loss > 0 && speeds.LossSeconds("普通", Dir.Down, from + 1, 0.9, from + 2) < loss, $"規制の分がかかる（{loss:0}秒）");
        need(speeds.LossSeconds("普通", Dir.Up, from + 2, 0, from) == 0 && speeds.LossSeconds("普通", Dir.Down, from + 2, 0, from) == 0
             && speeds.LossSeconds("普通", Dir.Down, from, 0, from) == 0, "向き違い・後ろ・同じ所は 0");
        var after = Estimate();
        need(before != null && after > before, $"{dia.Number} {next.Name}: 見込みが遅くなる（{before} → {after}）");
    }

    private static void Notifier(Action<bool, string> need)
    {
        SpeedRestrictionView V(long id, bool inside, bool lifted) => new() { Id = id, Label = "甲〜乙（下り）", Kmh = 45, Reason = "点検", Inside = inside, Lifted = lifted };
        var n = new Gokko.Client.SpeedRestrictionNotifier();
        need(n.Update("9001", [V(1, false, false)]) == "速度規制: 甲〜乙（下り） 45km/h以下（点検）" && n.Update("9001", [V(1, true, false)]) == null, "新しい規制は1回だけ");
        need(n.Update("9001", null) == null && n.Update("9003", [V(1, false, false)]) != null, "列番が変わったら知らせ直す");
        need(n.Update("9003", [V(1, true, true)]) == "速度規制 解除: 甲〜乙（下り）" && n.Update("9003", [V(1, true, true)]) == null, "解除も1回だけ");
        need(Gokko.Client.SpeedRestrictionText.Line([V(1, false, false), V(2, true, false)]) == "　◆速度規制 45km/h 甲〜乙（下り）　◆この先 速度規制 45km/h 甲〜乙（下り）", "範囲内を先に出す");
    }

    private static void Tickets(RailData rail, string temp, Action<bool, string> need)
    {
        var dir = Directory.CreateDirectory(Path.Combine(temp, "tickets")).FullName;
        var speeds = new SpeedRestrictions(rail, dir);
        var utc = DateTime.UtcNow;
        speeds.UtcNow = () => utc;
        var clock = new GameClock();
        var log = new DiaChangeLog(dir, rail, clock);
        var notices = new DiaNotices(log, rail, clock);
        var issued = new List<SpeedTicket>();
        var fail = true;
        var trains = new Dictionary<string, IReadOnlyCollection<int>> { ["9001"] = [7], ["9002"] = [11] };
        void Tick() => speeds.IssueTickets(trains, t =>
        {
            if (fail) return false;
            issued.Add(t);
            return notices.IssueSpeed(t.Train, t.Line, utc, t.IssuedBy) != null;
        });

        var rule = speeds.Add(9, Dir.Down, 45, "線路支障", issuedBy: "司令A").Rule!;
        Tick();
        need(rule.Notified.Count == 0, "出せなければ、次の回でまた試す");
        fail = false;
        Tick();
        Tick();
        need(issued is [{ Train: "9001", Lifted: false }], $"関係する列車に1回だけ（{issued.Count}枚）");
        need(new SpeedRestrictions(rail, dir).List().Single().Notified.ContainsKey("9001"), "出した列番は保存する");

        speeds.Remove(rule.Id, "司令B");
        Tick();
        Tick();
        need(issued.Count == 2 && issued[1] is { Train: "9001", Lifted: true, IssuedBy: "司令B" }, "解除で1回");
        var saved = log.NoticesOfDay(DiaChangeLog.DayOf(utc), "9001");
        need(saved.Count == 2 && saved[0] is { Kind: "train", Stations.Count: 0 } && saved[0].Lines[0].Ticket.EndsWith("（下り） 45km/h以下（線路支障）")
             && saved[1].Lines[0].Ticket.EndsWith("（下り） 解除"), $"通告の文（{string.Join(" / ", saved.Select(n => n.Lines[0].Ticket))}）");

        // 範囲を過ぎたら忘れる。接続が切れただけでは忘れない
        utc += TimeSpan.FromSeconds(30);
        var again = speeds.Add(9, Dir.Down, 45, "線路支障").Rule!;
        Tick();
        trains.Remove("9001");
        Tick();
        need(again.Notified.ContainsKey("9001"), "接続が切れただけでは忘れない");
        trains["9001"] = [11];
        Tick();
        need(!again.Notified.ContainsKey("9001"), "範囲を過ぎたら忘れる");
    }

    private static void Motion(GameData data, RailData rail, string dir, string temp, Action<bool, string> need)
    {
        var markers = StopMarkers.Load(dir, rail.BaseDia.Values.SelectMany(d => d.Stops).Select(s => s.Name));
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

        // 駒野を出て、先の駅をいくつか通過する列車（規制を抜けたあとに加速できる）
        var (dia, at) = rail.Dia.Values.OrderBy(d => d.Number, StringComparer.Ordinal)
            .Where(d => !rail.IsIdleTrial(d))
            .SelectMany(d => Enumerable.Range(0, d.Stops.Count).Select(k => (d, k)))
            .First(x => x.d.Stops[x.k] is { Name: "駒野", Track: not null, Dep: not null }
                        && x.d.Stops.Skip(x.k + 1).TakeWhile(s => s.Stop != "停").Count() >= 3);
        var start = dia.Stops[at];
        var way = RouteEngine_Dir(dia.Number)!.Value;
        var zone = rail.Line.ZoneOfStation(start.StationId!) + 3 * way.Step(); // ひとつ先の駅間（手前に速く走る所がある）

        // late は時刻からの遅れ（分）
        (List<(double Head, double Speed)> Run, double From, double To, double Length, double Loss) Drive(Dir? rule, int late = 30, int kmh = 25)
        {
            var clock = new GameClock();
            var central = new CentralControl(clock);
            var players = new PlayerRegistry(data, central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            var crew = new CrewRoster(temp);
            var routes = new RouteEngine(rail, new RunTimeModel(rail), central, players, log, clock, new ConnectionTable(rail), crew, new EventStops());
            var relay = new CrewRelay(null!, NullLogger<CrewRelay>.Instance);
            var ai = new AiTrains(dir, rail, players, clock, routes, central, log, crew, new DutyRosters(dir, rail), relay,
                new ProtectionRadio(data, players, relay, log), null!, markers);
            if (rule is { } r)
            {
                // キロ程も本番と同じものを使う（規制は保存されるので、実データのフォルダは渡さない）
                var own = Directory.CreateTempSubdirectory("gokko-speed-").FullName;
                File.Copy(Path.Combine(dir, "StationKm.csv"), Path.Combine(own, "StationKm.csv"));
                ai.Speeds = new SpeedRestrictions(rail, own);
                ai.Speeds.CircuitLength = ai.LengthOf;
                ai.Speeds.Add(zone, r, kmh, "試験");
            }
            else if (late == 30)
            {
                // 駅構内の範囲の先頭から停止位置までの見込み（車掌モードの自動運転が使う）
                var leads = new SpeedRestrictions(rail, null) { CircuitLength = ai.LengthOf };
                var values = new List<string>();
                foreach (var (d, train9) in new[] { (Dir.Down, "9001"), (Dir.Up, "9002") })
                    for (var z = 0; z <= (rail.Line.StationIds.Count - 1) * 2; z += 2)
                    {
                        var id = leads.Add(z, null, 45, "試験").Rule!.Id;
                        var lead = leads.ViewsFor(train9, [z])!.Single(v => v.Id == id).Lead;
                        leads.Remove(id);
                        values.Add($"{rail.Line.StationName(rail.Line.StationAtZone(z)!)}{d.Label()[..1]}{lead:0}");
                        need(lead is >= 400 and <= 2000, $"駅構内の先頭から停止位置までの見込み（{values[^1]}m）");
                    }
                Console.WriteLine($"  先頭から停止位置まで: {string.Join(" ", values)}");
            }
            clock.Set(TimeSpan.Parse(start.Dep!) - TimeSpan.FromSeconds(5), false);
            var (ok, message) = ai.Add(dia.Number, 4, "駒野");
            need(ok, $"列車を出す: {message}");
            var train = ((IDictionary)typeof(AiTrains).GetField("_trains", Hidden)!.GetValue(ai)!).Values.Cast<object>().First();
            T Read<T>(object o, string name) => (T)o.GetType().GetProperty(name)!.GetValue(o)!;
            // この先の駅の出発（通過）の進路を、すべて開けておく
            var commands = dia.Stops.Skip(at).Where(s => s.StationId != null && rail.Stations.ContainsKey(s.StationId))
                .SelectMany(s => rail.Stations[s.StationId!].Routes[way].Depart
                    .Where(d => s.Track == null || d.Key == s.Track).SelectMany(d => d.Value))
                .Select(x => new RouteCommand { Interlocking = x.Interlock, RouteName = x.Name }).ToList();
            ai.Receive(Read<string>(train, "Id"), new ClientState { Routes = commands }, null);

            // 時刻を遅らせて、どの周期も急ぐ速さ（110km/h まで）にする
            clock.Set(TimeSpan.Parse(start.Dep!) + TimeSpan.FromMinutes(late), true);
            var step = typeof(AiTrains).GetMethod("Step", Hidden)!;
            var run = new List<(double, double)>();
            double from = double.MaxValue, to = double.MinValue;
            var utc = DateTime.UtcNow.AddSeconds(30);
            for (var i = 0; i < 1500; i++)
            {
                step.Invoke(ai, [train, 0.2, utc.AddSeconds(i * 0.2), false]);
                run.Add((Read<double>(train, "Head"), Read<double>(train, "Speed") * 3.6));
                foreach (var seg in Read<IEnumerable>(train, "Path").Cast<object>())
                    foreach (var c in Read<IEnumerable>(seg, "Circuits").Cast<object>())
                        if (rail.Line.ZoneOfCircuit(Read<string>(c, "Name")) == zone)
                            (from, to) = (Math.Min(from, Read<double>(c, "Start")), Math.Max(to, Read<double>(c, "End")));
            }
            return (run, from, to, Read<double>(train, "Length"), ai.Speeds?.LossSeconds(dia.Type, way, zone - 3 * way.Step(), 0, zone + 5 * way.Step()) ?? 0);
        }

        var plain = Drive(null);
        var slow = Drive(way);
        var other = Drive(way == Dir.Down ? Dir.Up : Dir.Down);
        need(plain.Run.Zip(other.Run).All(p => Math.Abs(p.First.Head - p.Second.Head) < 0.01), "逆向きの規制では走りが変わらない");

        // 見込みの遅れと、時刻どおりに出た列車の実際の遅れ（範囲を抜けたとき）
        var onTime = Drive(null, 0);
        foreach (var kmh in new[] { 25, 45 })
        {
            var r = Drive(way, 0, kmh);
            double Past(List<(double Head, double Speed)> run) => run.FindIndex(p => p.Head - r.Length >= r.To) * 0.2;
            var real = Past(r.Run) - Past(onTime.Run);
            Console.WriteLine($"  {dia.Number} {kmh}km/h: 実際の遅れ {real:0}秒、見込み {r.Loss:0}秒");
            need(real > 0 && Math.Abs(real - r.Loss) <= 25, $"{kmh}km/h の見込みが実際に近い（{real:0} / {r.Loss:0}）");
        }

        var inside = slow.Run.Where(p => p.Head > slow.From && p.Head - slow.Length < slow.To).ToList();
        var ahead = slow.Run.TakeWhile(p => p.Head <= slow.From).ToList();
        var past = slow.Run.Where(p => p.Head - slow.Length >= slow.To).ToList();
        var free = plain.Run.Where(p => p.Head > slow.From && p.Head - slow.Length < slow.To).Select(p => p.Speed).DefaultIfEmpty().Max();
        Console.WriteLine($"  {dia.Number}: 規制の区間で最高 {inside.Select(p => p.Speed).DefaultIfEmpty().Max():0.0}km/h（規制なし {free:0.0}）、抜けたあと {past.Select(p => p.Speed).DefaultIfEmpty().Max():0.0}km/h");
        need(free > 35, $"規制なしでは速く走る区間（{free:0.0}）");
        need(inside.Count > 0 && inside.All(p => p.Speed <= 25.5), "範囲にかかっている間は規制の速度以下");
        need(ahead.Count > 0 && ahead.Max(p => p.Speed) > 30 && ahead[^1].Speed < ahead.Max(p => p.Speed) - 3, "範囲の手前から減速する");
        need(past.Count > 0 && past.Max(p => p.Speed) >= 35, "抜けたあとに加速する");
    }
}

using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 単線の片方の駅を信号制御盤で、もう片方を自動で扱うとき、向かい合う出発が両方とも開通しないこと。
/// 進路の判断（RouteEngine）と盤（RelayPanels）を本物のまま組み合わせる。盤は実時間で動くので、十数秒かかる。
/// </summary>
public static class PanelOpposingCheck
{
    public static int Run(string root)
    {
        var bad = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var cases = new (string Name, Action<World, Action<bool, string>> Play)[]
        {
            ("自動が先に水越 15R を取ったら、盤で高見沢 13L は開通しない。列車が通り終えたら開通する", (w, need) =>
            {
                w.At("回1598S", "TH63_15LT");
                w.Run(3);
                need(w.Auto("水越連動装置", "15R"), "前提: 自動で水越 15R を取る");
                w.Take("TH62", "11", "L", "13", "L");
                w.Run(9);
                need(w.Auto("水越連動装置", "15R"), "前提: 水越 15R が残っている");
                need(!w.Panel("高見沢連動装置", "13L"), "水越 15R が出ているのに、盤で高見沢 13L が開通した");
                need(w.Section == Dir.Up, "水越 15R が出ているのに、高見沢の方向てこで区間の向きが下りに変わった");
                foreach (var on in new[] { new[] { "TH63_15LT", "TH63_22ロT" }, ["TH63_22ロT"], ["TH63_22ロT", "MT1T"], ["MT1T"] })
                {
                    w.At("回1598S", on); w.Run(1.5);
                    need(!w.Panel("高見沢連動装置", "13L"), $"対向列車が {string.Join("・", on)} にいるのに開通した");
                }
                w.At("回1598S", "MT2T"); w.Run(1);
                need(!w.Panel("高見沢連動装置", "13L"), "駅間に対向列車がいるのに開通した");
                w.At("回1598S", "TH62_21T", "TH62_12LT"); w.Run(1);
                w.At("回1598S", "TH62_12RT"); w.Run(9);
                need(w.Panel("高見沢連動装置", "13L"), "対向列車が1番線に着いたのに、高見沢 13L が開通しない");
            }),
            ("自動が先に赤山町 7R を取ったら、人間卒業モードで三郷 12L は開通しない。列車が三郷に着いたら開通する", (w, need) =>
            {
                w.At("回1598S", "TH58_2RBT");
                w.Run(3);
                need(w.Auto("赤山町連動装置", "7R"), "前提: 自動で赤山町 7R を取る");
                w.Graduate("TH57", "12L");
                w.Run(9);
                need(w.Auto("赤山町連動装置", "7R"), "前提: 赤山町 7R が残っている");
                need(!w.Panel("三郷連動装置", "12L"), "赤山町 7R が出ているのに、三郷 12L が開通した");
                foreach (var on in new[] { new[] { "TH58_23ロT", "TH58_25T" }, ["TH58_9LT"], ["AS1T"], ["AS2T"], ["TH57_21T", "TH57_12RT"] })
                {
                    w.At("回1598S", on); w.Run(1.5);
                    need(!w.Panel("三郷連動装置", "12L"), $"対向列車が {string.Join("・", on)} にいるのに開通した");
                }
                w.At("回1598S", "TH57_12RT"); w.Run(9);
                need(w.Panel("三郷連動装置", "12L"), "対向列車が1番線に着いたのに、三郷 12L が開通しない");
            }),
            ("人間卒業モードの高見沢 13L が出ていれば司令員は水越 15R を取れず、13L を取り消した時素の間も取れない", (w, need) =>
            {
                w.At("1541", "TH62_15LT");   // 13L の接近区間（2番線）にいる。取り消しても時素の間は進路が残る
                w.Graduate("TH62", "13L");
                w.Run(8);
                need(w.Panel("高見沢連動装置", "13L"), "前提: 人間卒業モードで高見沢 13L が開通する");
                need(!w.Dispatch("水越連動装置", "15R"), "高見沢 13L が出ているのに、司令員が水越 15R を取れた");
                w.Operate("TH62", "cancel", "13L");
                w.Run(1.5);
                need(!w.Dispatch("水越連動装置", "15R"), "高見沢 13L が接近鎖錠で残っているのに、司令員が水越 15R を取れた");
                w.Operate("TH62", "take", "13L");
                w.Run(2);
                need(w.Panel("高見沢連動装置", "13L"), "取り直した高見沢 13L が進行にならない");
            }),
            ("盤で先に高見沢 13L を取ったら、自動は水越 15R を取らない", (w, need) =>
            {
                w.Take("TH62", "11", "L", "13", "L");
                w.Run(9);
                need(w.Panel("高見沢連動装置", "13L"), "前提: 盤で高見沢 13L が開通する");
                w.At("回1598S", "TH63_15LT");
                w.Run(3);
                need(!w.Auto("水越連動装置", "15R"), "高見沢 13L が出ているのに、自動で水越 15R を取った");
            }),
            ("自動が先に浜園 4R を取ったら、盤で反対向きの 2L は開通しない。列車が出たら開通する", (w, need) =>
            {
                w.At("回9696", "TH70_5LBT");
                w.Run(2);
                need(w.Auto("浜園連動装置", "4R"), "前提: 自動で浜園 4R を取る");
                w.Take("TH70", "", "", "2", "L");
                w.Run(6);
                need(w.Auto("浜園連動装置", "4R"), "前提: 浜園 4R が残っている");
                need(!w.Panel("浜園連動装置", "2L"), "4R が出ているのに、盤で 2L が開通した");
                w.At("回9696", "TH70_21イT", "TH70_21ロT"); w.Run(1);
                w.At("回9696", "上り108T"); w.Run(6);
                need(w.Panel("浜園連動装置", "2L"), "列車が出たのに、盤で 2L が開通しない");
            }),
            ("自動運転列車どうし: 盤で取った藤江 15R の列車が出発信号機を越えた直後に、自動で水越 13L は開通しない", (w, need) =>
            {
                var (up, down) = (PlayerRegistry.AiPrefix + "1604A", PlayerRegistry.AiPrefix + "1541");
                w.Central.SetTrack("1541", "TH64", 1, InstructionSource.Dispatcher);
                w.Central.SetSectionOrder("TH64", "TH63", ["1541", "1604A"], InstructionSource.Dispatcher);
                w.At(up, "TH64_15LT");
                w.Local("TH64", "98");   // 水越方の駅扱いてこ 99 は集中のまま
                w.Op("TH64", "signal", "15", "R");
                w.Run(5);
                w.At(down, "TH63_15LT"); w.Run(3);
                need(w.Panel("藤江連動装置", "15R") && !w.Auto("水越連動装置", "13L"), "前提: 藤江 15R だけが開通している");
                foreach (var on in new[] { new[] { "TH64_15LT", "TH64_15RT" }, ["TH64_15RT", "TH64_22T"], ["FMT"] })
                {
                    w.At(up, on); w.Run(1.5);
                    need(!w.Auto("水越連動装置", "13L"), $"上りが {string.Join("・", on)} にいるのに、水越 13L を取った");
                }
                w.Op("TH64", "signal", "15", "L");
                w.At(up, "TH63_12RT"); w.Run(3);
                need(w.Auto("水越連動装置", "13L"), "上りが水越1番線に着いたのに、水越 13L を取らない");
            }),
            ("盤で藤江 15R を倒したままでも、上りが出発信号機を越えてから駅間に入るまで、水越 13L は取れない。通り抜けて、てこを戻したら取れる", (w, need) =>
            {
                StartFujie(w);
                w.Local("TH64", "98");   // 事故のときと同じく、水越方の駅扱いてこ 99 は集中のまま
                w.Op("TH64", "signal", "15", "R");
                w.Run(5);
                w.At("1541", "TH63_15LT");
                w.Run(3);
                need(w.Panel("藤江連動装置", "15R"), "前提: 盤で藤江 15R が開通する");
                need(!w.Auto("水越連動装置", "13L"), "藤江 15R が出ているのに、水越 13L を取った");
                foreach (var on in new[] { new[] { "TH64_15LT", "TH64_15RT" }, ["TH64_15RT"], ["TH64_15RT", "TH64_22T"], ["FMT"] })
                {
                    w.At("1604A", on); w.Run(1.5);
                    need(!w.Auto("水越連動装置", "13L"), $"上りが {string.Join("・", on)} にいるのに、水越 13L を取った");
                    need(!w.Dispatch("水越連動装置", "13L"), $"上りが {string.Join("・", on)} にいるのに、司令員が水越 13L を取れた");
                }
                w.Op("TH64", "signal", "15", "L");
                w.At("1604A", "TH63_12RT"); w.Run(3);
                need(w.Auto("水越連動装置", "13L"), "上りが水越1番線に着いたのに、水越 13L を取らない");
            }),
            ("盤で藤江 15R を取り消しても、接近鎖錠の間は水越 13L を取れない", (w, need) =>
            {
                StartFujie(w);
                w.Local("TH64", "98");
                w.Op("TH64", "signal", "15", "R");
                w.Run(5);
                w.At("1541", "TH63_15LT");
                w.Run(3);
                w.Op("TH64", "signal", "15", "L");
                w.Run(2);
                need(w.Holds("TH64", "15R") && !w.Panel("藤江連動装置", "15R"), "前提: 15R は接近鎖錠で残っている");
                need(!w.Auto("水越連動装置", "13L") && !w.Dispatch("水越連動装置", "13L"), "15R の接近鎖錠の間に、水越 13L を取った");
            }),
            ("進路の記録がなくても、上りが藤江 15R の内方にいれば、水越 13L は自動でも盤でも取れない。下りの最後尾が残っているだけなら上りの出発は取れる", (w, need) =>
            {
                w.Local("TH64", "98");   // 盤で扱うので、自動は 15R を取らない（記録は残らない）
                w.At("1604A", "TH64_15LT", "TH64_15RT");
                w.At("1541", "TH63_15LT");
                w.Central.SetTrack("1541", "TH64", 1, InstructionSource.Dispatcher);
                w.Central.SetSectionOrder("TH64", "TH63", ["1541", "1604A"], InstructionSource.Dispatcher);
                w.Run(3);
                need(!w.Auto("水越連動装置", "13L"), "上りが 15RT にいるのに、自動で水越 13L を取った");
                w.At("1604A", "TH64_15RT"); w.Run(1);
                need(!w.Auto("水越連動装置", "13L") && !w.Dispatch("水越連動装置", "13L"), "上りが 15RT だけにいるのに、水越 13L を取った");
                w.Local("TH63", "99");
                w.Op("TH63", "signal", "13", "L");
                w.Run(8);
                need(!w.Holds("TH63", "13L"), "上りが 15RT にいるのに、盤で水越 13L が開通した");
                w.Leave("1604A");
                w.At("1541", "TH64_15LT", "TH64_15RT");
                w.Op("TH63", "signal", "13", "R");
                w.Run(2);
                w.Central.SetMode("TH64", "central");
                w.Run(2);
                need(w.Dispatch("藤江連動装置", "14R"), "下りの最後尾が 15RT に残っているだけなのに、藤江 14R を取れない");
            }),
            ("浜園 1R に着く列車がいる間は、自動でも司令員でも 4R を取れない。番線に収まって30秒で取れ、3R は取れる", (w, need) =>
            {
                w.Central.SetHold("1698C", "TH70", true, InstructionSource.Dispatcher, HoldKind.Depart);
                w.At("1698C", "上り92T"); w.Run(3);
                need(w.Auto("浜園連動装置", "1R") && !w.Auto("浜園連動装置", "3R"), "前提: 1698C が 1R だけを取る");
                w.At("回9696", "TH70_5LBT"); w.Run(3);
                need(!w.Auto("浜園連動装置", "4R") && !w.Dispatch("浜園連動装置", "4R"), "1R が開通しているのに 4R を取った");
                w.At("1698C", "上り92T", "TH70_1RAT"); w.Run(3);
                need(!w.Auto("浜園連動装置", "4R") && !w.Dispatch("浜園連動装置", "4R"), "1R に進入した直後に 4R を取った");
                w.At("1698C", "TH70_1RAT"); w.Run(1);
                need(w.Dispatch("浜園連動装置", "3R"), "1R に着いた列車がいるだけで、3R を取れない");
                w.Dispatch("浜園連動装置", "3R", false);
                w.Run(26);
                need(!w.Auto("浜園連動装置", "4R") && !w.Dispatch("浜園連動装置", "4R"), "番線に収まって27秒で 4R を取った");
                w.Run(5);
                need(w.Auto("浜園連動装置", "4R"), "番線に収まって30秒たっても 4R を取らない");
            }),
            ("浜園 4R が先なら 1R は取れず、列車が出たら取れる", (w, need) =>
            {
                w.At("回9696", "TH70_5LBT"); w.Run(3);
                need(w.Auto("浜園連動装置", "4R"), "前提: 自動で浜園 4R を取る");
                w.Central.SetHold("1698C", "TH70", true, InstructionSource.Dispatcher, HoldKind.Depart);
                w.At("1698C", "上り92T"); w.Run(3);
                need(!w.Auto("浜園連動装置", "1R") && !w.Dispatch("浜園連動装置", "1R"), "4R が開通しているのに 1R を取った");
                w.At("回9696", "TH70_21イT", "TH70_21ロT"); w.Run(1);
                need(!w.Auto("浜園連動装置", "1R"), "4R の列車が通り終わる前に 1R を取った");
                w.At("回9696", "上り108T"); w.Run(3);
                need(w.Auto("浜園連動装置", "1R"), "4R の列車が出たのに 1R を取らない");
            }),
            ("番線に収まってすぐ列番が変わっても、1R の転てつ器の鎖錠は30秒残る", (w, need) =>
            {
                w.Central.SetHold("1698C", "TH70", true, InstructionSource.Dispatcher, HoldKind.Depart);
                w.At("1698C", "上り92T"); w.Run(2);
                w.At("1698C", "上り92T", "TH70_1RAT"); w.Run(1);
                w.At("1698C", "TH70_1RAT"); w.Run(1);
                w.Number["1698C"] = "1699C"; w.Run(2);
                need(!w.Dispatch("浜園連動装置", "4R"), "列番が変わったら、鎖錠が残らず 4R を取れた");
                w.Run(29);
                need(w.Dispatch("浜園連動装置", "4R"), "30秒たっても 4R を取れない");
            }),
            ("司令員が 1R を取ったまま駅扱いにしても、ゲームに 1R が残っている間は盤で 4R は開通しない", (w, need) =>
            {
                w.At("1698C", "TH71_SST");
                w.Central.SetHold("1698C", "TH70", true, InstructionSource.Dispatcher);
                w.Run(1);
                need(w.Dispatch("浜園連動装置", "1R"), "前提: 司令員が 1R を取る");
                w.Run(1);
                w.Keep.Add(("浜園連動装置", "1R"));
                w.Local("TH70");
                w.Op("TH70", "signal", "4", "R"); w.Op("TH70", "dest", "S");
                w.Run(6);
                need(!w.Holds("TH70", "4R"), "ゲームに 1R が残っているのに、盤で 4R が開通した");
                w.Keep.Clear(); w.Run(7);
                need(w.Holds("TH70", "4R"), "1R が消えたのに、盤で 4R が開通しない");
            }),
            ("盤で浜園 1R を取ったら 4R は開通しない。鎖錠は列車が番線に収まってから30秒で解ける", (w, need) =>
            {
                PanelHamazono(w, need);
                w.At("1698C", "TH70_1RAT"); w.Run(29);
                need(!w.Holds("TH70", "4R"), "番線に収まって29秒で 4R が開通した");
                w.Run(8);   // 転てつ器の転換を含む
                need(w.Holds("TH70", "4R"), "番線に収まって30秒たっても 4R が開通しない");
                need(!w.Holds("TH70", "1R"), "1R の鎖錠が残っている");
            }),
            ("盤の浜園 1R に進入してから30秒を過ぎても、列車が番線に収まるまでは 4R は開通しない", (w, need) =>
            {
                PanelHamazono(w, need);
                w.Run(36);
                need(!w.Holds("TH70", "4R"), "列車が番線に収まる前に 4R が開通した");
            }),
            ("盤で浜園 4R を取ったら、1R は盤でも開通しない。1R の列車がいなくなったら鎖錠は残らない", (w, need) =>
            {
                w.Central.SetHold("1698C", "TH70", true, InstructionSource.Dispatcher, HoldKind.Depart);
                w.At("1698C", "上り92T", "TH70_1RAT"); w.Run(2);
                w.Local("TH70");
                w.Op("TH70", "signal", "4", "R"); w.Op("TH70", "dest", "S");
                w.Run(6);
                need(!w.Holds("TH70", "4R"), "進路の記録がない列車が 1R に進入しているのに、盤で 4R が開通した");
                w.Leave("1698C"); w.Run(6);
                need(w.Holds("TH70", "4R"), "1R の列車がいなくなったのに、4R が開通しない");
                w.Op("TH70", "signal", "1", "R"); w.Op("TH70", "dest", "A");
                w.Run(4);
                need(!w.Holds("TH70", "1R"), "4R が開通しているのに、盤で 1R が開通した");
            })
        };
        Parallel.ForEach(cases, c =>
        {
            var temp = Directory.CreateTempSubdirectory("gokko-opposing-");
            try
            {
                using var w = new World(root, temp.FullName);
                c.Play(w, (ok, what) => { if (!ok) bad.Enqueue($"{c.Name}: {what}（{w.Text()}）"); });
            }
            catch (Exception e) { bad.Enqueue($"{c.Name}: {e}"); }
        });
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Console.WriteLine($"単線の片方だけを盤で扱うときの出発: {(bad.IsEmpty ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.IsEmpty ? 0 : 1;
    }

    /// <summary>藤江2番線に上り 1604A。あとから来る下り 1541 は藤江1番線に入り、藤江〜水越の走行順は 1541 が先。</summary>
    private static void StartFujie(World w)
    {
        w.Central.SetTrack("1541", "TH64", 1, InstructionSource.Dispatcher);
        w.Central.SetSectionOrder("TH64", "TH63", ["1541", "1604A"], InstructionSource.Dispatcher);
        w.At("1604A", "TH64_15LT");
    }

    /// <summary>盤で浜園 1R を取って列車が進入し、1R のてこを戻す。4R のてこは倒してある。</summary>
    private static void PanelHamazono(World w, Action<bool, string> need)
    {
        w.Local("TH70");
        w.Op("TH70", "signal", "1", "R"); w.Op("TH70", "dest", "A");
        w.At("1698C", "上り92T"); w.Run(5);
        need(w.Holds("TH70", "1R"), "前提: 盤で 1R が開通する");
        w.Op("TH70", "signal", "4", "R"); w.Op("TH70", "dest", "S");
        w.Run(5);
        need(!w.Holds("TH70", "4R"), "1R が開通しているのに 4R が開通した");
        w.At("1698C", "上り92T", "TH70_1RAT"); w.Run(1);
        w.Op("TH70", "signal", "1", "L");
    }

    internal sealed class Env(string www) : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = www;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "Gokko.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = www;
        public string EnvironmentName { get; set; } = "Test";
    }

    internal sealed class World : IDisposable
    {
        private readonly PlayerRegistry _players;
        private readonly CentralControl _central;
        private readonly RouteEngine _routes;
        private readonly RelayPanels _panels;
        private readonly Dictionary<string, string[]> _at = new();

        /// <summary>列番を変えた列車（接続ID → 列番）。</summary>
        public Dictionary<string, string> Number { get; } = new();
        /// <summary>取り消されても、ゲームに残っている進路。</summary>
        public List<(string Interlock, string Route)> Keep { get; } = new();

        public RouteEngine Routes => _routes;
        public CentralControl Central => _central;
        public RailData Rail { get; }

        public World(string root, string temp, TimeSpan? time = null)
        {
            var dir = Path.Combine(root, "Gokko.Server", "Data");
            var data = GameData.Load(dir);
            var rail = Rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            _central = new CentralControl(clock);
            _players = new PlayerRegistry(data, _central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            _routes = new RouteEngine(rail, new RunTimeModel(rail), _central, _players, log, clock, new ConnectionTable(rail), new CrewRoster(temp), new EventStops());
            _panels = new RelayPanels(new Env(Path.Combine(root, "Gokko.Server", "wwwroot")), _players, _central, log, NullLogger<RelayPanels>.Instance, rail);
            _central.SetDiaMode(true);
            clock.Set(time ?? new TimeSpan(16, 16, 30), false);
        }

        public void At(string train, params string[] circuits)
        {
            if (!_at.ContainsKey(train)) _players.Add(train, ShareMode.Shared);
            _at[train] = circuits;
        }

        /// <summary>駅を盤で扱い、方向てこと信号てこを倒す。</summary>
        public void Take(string station, string direction, string dir, string lever, string side)
        {
            _central.SetMode(station, "local");
            var s = _panels.Get(station)!;
            void Op(string op, string id, string? to = null) { if (s.Operate(op, id, to, true, null) is { } e) throw new InvalidOperationException($"{station} {op} {id}: {e}"); }
            Op("key", "insert"); Op("key", "turn", "R");
            foreach (var a in s.Data.Areas) Op("area", a.Id, "R");
            if (direction.Length > 0) Op("direction", direction, dir);
            Op("signal", lever, side);
            if (s.Data.Routes.First(r => r.Lever == lever && r.Side == side).Dest is { } d) Op("dest", d);
        }

        /// <summary>駅を盤で扱う（鍵を差して、取り扱う範囲を受け取る。areas を渡さなければ全部）。</summary>
        public RelayStation Local(string station, params string[] areas)
        {
            _central.SetMode(station, "local");
            var s = _panels.Get(station)!;
            Op(station, "key", "insert"); Op(station, "key", "turn", "R");
            foreach (var a in s.Data.Areas.Where(a => areas.Length == 0 || areas.Contains(a.Id))) Op(station, "area", a.Id, "R");
            return s;
        }

        /// <summary>盤の操作。信号てこを定位に戻すときは、倒した向きと反対の向きを渡す。</summary>
        public void Op(string station, string op, string id, string? to = null)
        {
            if (_panels.Get(station)!.Operate(op, id, to, true, null) is { } e) throw new InvalidOperationException($"{station} {op} {id}: {e}");
        }

        public bool Holds(string station, string route) => _panels.Get(station)!.SetRoutes.Contains(route);
        public void Leave(string train) { _at.Remove(train); _players.Remove(train, leaveGhost: false); }
        public bool Joined(string train) => _players.Snapshot().Any(p => p.ConnectionId == train && p.TrackCircuits.Count > 0);

        /// <summary>駅を人間卒業モードで扱い、進路を取る。</summary>
        public void Graduate(string station, string route)
        {
            foreach (var s in GraduateSections.All.Where(s => s.Stations.Contains(station))) _central.SetGraduateAllowed(s.Id, true);
            if (_panels.Get(station)!.Operate("graduate", "on", null, true, null) is { } e) throw new InvalidOperationException(e);
            Run(1);
            Operate(station, "take", route);
        }

        public void Operate(string station, string op, string id)
        {
            if (_panels.Get(station)!.Operate(op, id, null, true, null) is { } e) throw new InvalidOperationException($"{station} {op} {id}: {e}");
        }

        /// <summary>司令員が進路を取る・取り消す。断られたら false。</summary>
        public bool Dispatch(string interlock, string route, bool set = true) => _routes.DispatchRoute(interlock, route, set).Ok;

        /// <summary>実時間で進める。届いた進路は、列車のゲームで全部開通する。</summary>
        public void Run(double seconds)
        {
            for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; Thread.Sleep(200))
            {
                foreach (var (train, circuits) in _at)
                    _players.ApplyReport(train, new ClientReport
                    {
                        TrainNumber = Number.GetValueOrDefault(train) ?? train.Replace(PlayerRegistry.AiPrefix, ""), TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, Speed = circuits[0].StartsWith("TH6") ? 0 : 40, TrackCircuits = [.. circuits],
                        GameRoutes = (_routes.GetOutput(train)?.Routes ?? []).Select(r => new RouteKey { Interlocking = r.Interlocking, RouteName = r.RouteName })
                            .Concat(Keep.Select(k => new RouteKey { Interlocking = k.Interlock, RouteName = k.Route })).ToList()
                    });
                _routes.Tick();
                foreach (var train in _at.Keys) _routes.RequestDeparture(train);   // 始発の列車は、出発要求で進路を取る
            }
        }

        public bool Auto(string interlock, string route) => _central.AutoOwnedRoutes().Contains((interlock, route));
        public bool Panel(string interlock, string route) => _central.PanelRoutes().Any(r => r.Interlocking == interlock && r.RouteName == route);
        public Dir? Section => _central.SectionDir(("TH62", "TH63"));
        public string Text() => $"自動 {string.Join("・", _central.AutoOwnedRoutes().Select(r => r.Interlock[..^4] + r.Route))}、盤 {string.Join("・", _central.PanelRoutes().Select(r => r.Interlocking[..^4] + r.RouteName))}、区間の向き {_central.SectionDir(("TH62", "TH63"))}、待ち {string.Join(" / ", System.Text.Json.JsonSerializer.SerializeToElement(typeof(RouteEngine).GetField("_queue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(_routes)).EnumerateArray().Select(q => $"{q.GetProperty("train")} {q.GetProperty("station")} {q.GetProperty("kind")}: {q.GetProperty("wait")}"))}";
        public void Dispose() => _panels.Dispose();
    }
}

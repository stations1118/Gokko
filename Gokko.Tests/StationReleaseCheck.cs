using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 人間卒業モードの区間に信号扱いで出勤した人の自動退勤（StationRelease.Tick）。--data で見る。30分は待たず、Tick に渡す時刻を進める。
/// </summary>
public static class StationReleaseCheck
{
    private const string Whole = "TH76-TH57", West = "TH76-TH65", East = "TH64-TH57";

    public static int Run(string root)
    {
        var bad = new List<string>();
        var cases = new (string Name, Action<World, Action<bool, string>> Play)[]
        {
            ("申請なし・司令員不在", (w, need) =>
            {
                var a = w.Attend(West);
                w.Tick(29);
                need(w.On(a), "30分たつ前に退勤になった");
                w.Tick(31);
                need(!w.On(a), "30分操作なしで退勤にならない");
                need(w.Logged("操作なしで退勤にしました"), "退勤の記録が残らない");
            }),
            ("申請して自動で開放", (w, need) =>
            {
                var a = w.Attend(West);
                w.Apply(West, a);
                w.Tick(0);
                need(w.Release.SectionStateOf(West) == "auto", "前提: 自動で開放する");
                w.DispatcherOn();   // 自動で開放した区間は、司令員が出勤しても対象のまま
                w.Tick(29);
                need(w.On(a) && w.Central.GraduateSectionAllowed(West), "30分たつ前に退勤・取り消しになった");
                w.Tick(31);
                need(!w.On(a), "30分操作なしで退勤にならない");
                need(!w.Central.GraduateSectionAllowed(West) && !w.Central.GraduateApplied("TH76"), "申請の取り下げと許可の取り消しが行われない");
            }),
            ("司令員が許可した区間（重なる区間を含む）", (w, need) =>
            {
                var a = w.Attend(West);
                var b = w.Attend(Whole);
                w.Central.SetGraduateAllowed(West, true);
                w.Tick(31);
                need(w.On(a), "司令員が許可した区間で退勤になった");
                need(w.On(b), "司令員が許可した区間と重なる区間で退勤になった");
            }),
            ("司令員が出勤中で未開放", (w, need) =>
            {
                var a = w.Attend(West);
                w.DispatcherOn();
                w.Tick(31);
                need(w.On(a), "司令員の出勤中に、開放していない区間で退勤になった");
            }),
            ("半分ずつ出勤して全区間を自動で開放", (w, need) =>
            {
                var a = w.Attend(West);
                Thread.Sleep(1500);
                var b = w.Attend(East);   // 1.5秒あとに操作した人
                w.Apply(West, a);
                w.Apply(East, b);
                w.Tick(0);
                need(w.Release.SectionStateOf(Whole) == "auto", "前提: 全区間をまとめて自動で開放する");
                var last = w.Crew.RoleLastAction(CrewRoster.RelayKeyRole, b)!.Value;
                w.Release.Tick(last + CrewRoster.RelayIdleLimit - TimeSpan.FromSeconds(0.5));
                need(w.On(a) && w.On(b), "操作している人がいるのに退勤になった");
                w.Release.Tick(last + CrewRoster.RelayIdleLimit);
                need(!w.On(a) && !w.On(b), "全員が放置しても退勤にならない");
            })
        };
        foreach (var c in cases)
        {
            var temp = Directory.CreateTempSubdirectory("gokko-release-");
            try
            {
                using var w = new World(root, temp.FullName);
                c.Play(w, (ok, what) => { if (!ok) bad.Add($"{c.Name}: {what}"); });
            }
            catch (Exception e) { bad.Add($"{c.Name}: {e}"); }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try { temp.Delete(true); } catch (IOException) { }
            }
        }
        Console.WriteLine($"人間卒業モードの区間の自動退勤: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private sealed class World : IDisposable
    {
        public readonly CentralControl Central;
        public readonly CrewRoster Crew;
        public readonly StationRelease Release;
        private readonly RelayPanels _panels;
        private readonly IncidentManager _log;
        private int _people;

        public World(string root, string temp)
        {
            var dir = Path.Combine(root, "Gokko.Server", "Data");
            var data = GameData.Load(dir);
            var rail = RailData.Load(dir, data.Line);
            var clock = new GameClock();
            Central = new CentralControl(clock);
            var players = new PlayerRegistry(data, Central);
            _log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            Crew = new CrewRoster(temp);
            var routes = new RouteEngine(rail, new RunTimeModel(rail), Central, players, _log, clock, new ConnectionTable(rail), Crew, new EventStops());
            _panels = new RelayPanels(new PanelOpposingCheck.Env(Path.Combine(root, "Gokko.Server", "wwwroot")), players, Central, _log, NullLogger<RelayPanels>.Instance, rail);
            Release = new StationRelease(Central, Crew, routes, new DiaNotices(new DiaChangeLog(temp, rail, clock), rail, clock), _panels, _log, rail);
        }

        private string Add(string role)
        {
            var id = Crew.AddUser($"試験{++_people}", CrewRoster.JoinYears.To, CrewRoster.Depots[0], null).Id!;
            if (Crew.SetRole(id, role, true) is { } e) throw new InvalidOperationException(e);
            return id;
        }

        public string Attend(string section)
        {
            var id = Add(CrewRoster.RelayKeyRole);
            if (Crew.SetRoleAttend(id, CrewRoster.RelayKeyRole, true, section) is { } e) throw new InvalidOperationException(e);
            return id;
        }

        public void DispatcherOn()
        {
            if (Crew.SetRoleAttend(Add(CrewRoster.DispatcherRole), CrewRoster.DispatcherRole, true) is { } e) throw new InvalidOperationException(e);
        }

        public void Apply(string section, string by)
        {
            foreach (var st in GraduateSections.Get(section)!.Stations)
                if (_panels.Get(st)!.Operate("graduate", "on", null, true, by) is { } e) throw new InvalidOperationException($"{st}: {e}");
        }

        public void Tick(double minutes) => Release.Tick(DateTime.UtcNow.AddMinutes(minutes));

        public bool On(string id) => Crew.RoleLastAction(CrewRoster.RelayKeyRole, id) != null;

        public bool Logged(string text) => _log.RecentLog().Any(l => l.Message.Contains(text));

        public void Dispose() => _panels.Dispose();
    }
}

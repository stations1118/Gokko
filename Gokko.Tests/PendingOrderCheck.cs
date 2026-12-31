using System.Text.Json;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 司令員が、出現前・乗務前の列車を入れて単線区間の走行順を変えたとき、その順が保たれること。
/// サーバーは起動せず、在線と出現前の一覧を渡して進路の判断の周期だけを進める（数秒）。--data で見る。
///
/// 走行順の表には出現前の列車も並ぶのに、「この順で決定」を押すと出現前の列車だけ外して保存していたため、並べ替えが所定の順に戻っていた。
/// </summary>
public static class PendingOrderCheck
{
    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var check in new[] { Opposing, SameDirection, BothPending, UserStart, Held, HeldTail, Unchanged })
            try { With(root, w => check(w, Need)); }
            catch (Exception e) { bad.Add(e.ToString()); }
        try { With(root, w => { w.AsUser("1511A"); Opposing(w, Need); }); }
        catch (Exception e) { bad.Add(e.ToString()); }
        foreach (var check in new[] { Follow, FollowBehind, FollowBlocked, FollowBlockedOther, FollowHeld })
            try { With(root, w => check(w, Need), new TimeSpan(22, 34, 0)); }
            catch (Exception e) { bad.Add(e.ToString()); }
        Console.WriteLine($"出現前の列車を入れた走行順: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return Math.Max(bad.Count == 0 ? 0 : 1, OrderForecastCheck.Run(root)); // 並べ替えたあとの見込みも続けて見る
    }

    /// <summary>対向: 1646（上り）は大道寺〜藤江を走行中、1511A（下り）はまだ出ていない。所定は、藤江〜水越・水越〜高見沢とも 1646 が先。</summary>
    private static void Opposing(World w, Action<bool, string> need)
    {
        var kind = w.IsUser("1511A") ? "乗務前" : "出現前";
        w.Spawn("1646", "DF1T");
        w.Ticks(3);
        need(w.Before("TH63", "TH62", "1646", "1511A"), $"前提: 所定は 1646 が 1511A より先（{w.Text("TH63", "TH62")}）");

        // 藤江〜水越だけを入れ替えると、1646 は藤江で、1511A は高見沢で、互いに相手を待つ
        need(w.Swap("TH64", "TH63", "1511A", "1646") is { } no && no.Contains("1511A") && no.Contains("1646"), $"{kind}の列車と互いに待つ輪になる並びは断る");
        need(w.Before("TH64", "TH63", "1646", "1511A"), $"断った並びは入らない（{w.Text("TH64", "TH63")}）");

        need(w.Swap("TH63", "TH62", "1511A", "1646") is null, "水越〜高見沢を 1511A → 1646 にするのは入る");
        need(w.Before("TH63", "TH62", "1511A", "1646"), $"{kind}の 1511A を先にした並びが、決定の直後に出る（{w.Text("TH63", "TH62")}）");
        need(w.Swap("TH64", "TH63", "1511A", "1646") is null, "水越〜高見沢を入れたあとなら、藤江〜水越も入る");
        // 所定では2本とも藤江の同じ番線。1646 がいる番線には 1511A が入れず、待てば互いに動けないので、司令員が 1511A の番線を変えて行き違わせる
        w.Track("1511A", "TH64", w.TrackOf("1646", "TH64") == 1 ? 2 : 1);
        w.Ticks(3);
        need(w.Wait("1646", "TH64").Contains($"1511A（{kind}）"), $"1646 は藤江で、{kind}の 1511A を待つ（{w.Wait("1646", "TH64")}）");

        w.Clock(new TimeSpan(16, 23, 0));
        w.Ticks(1);
        need(w.Before("TH64", "TH63", "1511A", "1646"), $"時刻が進んでも決めた順のまま（{w.Text("TH64", "TH63")}）");

        // 1511A が出る
        w.Spawn("1511A", w.Circuit("1511A", "TH57"));
        w.Ticks(3);
        need(w.Before("TH64", "TH63", "1511A", "1646") && w.Before("TH63", "TH62", "1511A", "1646"), $"1511A が出たあとも決めた順のまま（{w.Text("TH64", "TH63")}）");
        need(w.Wait("1646", "TH64") is var after && after.Contains("走行順待ち") && after.Contains("1511A"), $"1646 は、出たあとの 1511A を待つ（{w.Wait("1646", "TH64")}）");

        // 1511A が藤江に着けば、1646 は待たない
        w.Move("1511A", w.Circuit("1511A", "TH64", w.TrackOf("1646", "TH64") == 1 ? 2 : 1));
        w.Ticks(4);
        need(!w.Wait("1646", "TH64").Contains("走行順待ち"), $"1511A が区間を通り終えたら、1646 は待たない（{w.Wait("1646", "TH64")}）");
    }

    /// <summary>同じ向き: 1511A（下り）は走行中、1651（日野森1番線の始発。下り）は出現前。所定は 1511A が先。</summary>
    private static void SameDirection(World w, Action<bool, string> need)
    {
        w.Spawn("1511A", "TH59_13LT");
        w.Ticks(1);
        need(w.Before("TH62", "TH61", "1511A", "1651"), $"前提: 所定は 1511A が 1651 より先（{w.Text("TH62", "TH61")}）");
        need(w.Swap("TH62", "TH61", "1651", "1511A") is null, "高見沢〜日野森を 1651 → 1511A にするのは入る");
        w.Ticks(3);
        need(w.Before("TH62", "TH61", "1651", "1511A"), $"同じ向きの出現前の列車も、決めた順のまま（{w.Text("TH62", "TH61")}）");
        w.Move("1511A", w.Circuit("1511A", "TH61"));
        w.Ticks(3);
        need(w.Wait("1511A", "TH61").Contains("1651（出現前）"), $"1511A は日野森で、出現前の 1651 を待つ（{w.Wait("1511A", "TH61")}）");
    }

    /// <summary>2本とも出現前。1本ずつ出ても順は変わらない。</summary>
    private static void BothPending(World w, Action<bool, string> need)
    {
        w.Ticks(1);
        need(w.Before("TH63", "TH62", "1646", "1511A") && w.Swap("TH63", "TH62", "1511A", "1646") is null, "2本とも出現前の並びが入る");
        w.Ticks(1);
        need(w.Before("TH63", "TH62", "1511A", "1646"), $"2本とも出現前でも、決めた順のまま（{w.Text("TH63", "TH62")}）");
        w.Spawn("1646", "DF1T");
        w.Ticks(2);
        need(w.Before("TH63", "TH62", "1511A", "1646"), $"1本が出ても、決めた順のまま（{w.Text("TH63", "TH62")}）");
    }

    /// <summary>
    /// 乗務前の始発列車より、対向列車を先にする: 1651（日野森1番線の始発。下り）は乗務前、1646（上り）は高見沢にいる。所定は 1651 が先で、
    /// 1646 は高見沢で待つ。1646 を先にしたら、高見沢の出発でも日野森の場内でも 1651 の乗務を待たない
    /// </summary>
    private static void UserStart(World w, Action<bool, string> need)
    {
        w.AsUser("1651");
        w.Clock(new TimeSpan(16, 31, 0));
        w.Spawn("1646", w.Circuit("1646", "TH62"));
        w.Ticks(3);
        need(w.Wait("1646", "TH62").Contains("1651（乗務前）"), $"前提: 所定では、1646 は高見沢で乗務前の 1651 を待つ（{w.Wait("1646", "TH62")}）");
        need(w.Swap("TH62", "TH61", "1646", "1651") is null, "高見沢〜日野森を 1646 → 1651 にするのは入る");
        w.Ticks(3);
        need(w.Before("TH62", "TH61", "1646", "1651"), $"決めた順のまま（{w.Text("TH62", "TH61")}）");
        need(!w.Wait("1646", "TH62").Contains("1651"), $"先にした 1646 は、高見沢で 1651 を待たない（{w.Wait("1646", "TH62")}）");
        need(!w.Wait("1646", "TH61").Contains("1651"), $"先にした 1646 は、日野森の場内で 1651 を待たない（{w.Wait("1646", "TH61")}）");
    }

    /// <summary>抑止中・時刻を過ぎても出せていない列車は待たないが、決めた並びは残る（表の位置も変わらない）。</summary>
    private static void Held(World w, Action<bool, string> need)
    {
        w.Spawn("1646", "DF1T");
        w.Ticks(1);
        need(w.Swap("TH63", "TH62", "1511A", "1646") is null && w.Swap("TH64", "TH63", "1511A", "1646") is null, "1511A を先にした並びが入る");
        foreach (var (name, f) in new (string, Func<AiTrains.PendingTrain, AiTrains.PendingTrain>)[] { ("抑止中", p => p with { Held = true }), ("出せていない間", p => p with { Held = false, Late = true }) })
        {
            w.Pend("1511A", f);
            w.Ticks(1);
            need(w.Before("TH64", "TH63", "1511A", "1646"), $"{name}も、表の並びは決めた順のまま（{w.Text("TH64", "TH63")}）");
            need(!w.Wait("1646", "TH64").Contains("1511A"), $"{name}の 1511A は待たない（{w.Wait("1646", "TH64")}）");
        }
    }

    /// <summary>
    /// 出現前に抑止した列車は、表の末尾に出たまま決定しても固定しない。抑止を外せば自動の順の位置に戻る
    /// （前は末尾で固定され、ずっと先に走る列車の後ろで待った。2026-12-31 の 1908A と 2152）。上に動かして決定した列車は、その位置で固定する
    /// </summary>
    private static void HeldTail(World w, Action<bool, string> need)
    {
        w.Spawn("1646", "DF1T");
        w.Ticks(3);
        var order = w.Text("TH64", "TH63");
        need(w.Order("TH64", "TH63").Last() != "1511A", $"前提: 1511A より後に走る列車がいる（{order}）");
        foreach (var (name, f) in new (string, Func<AiTrains.PendingTrain, AiTrains.PendingTrain>)[] { ("抑止中", p => p with { Held = true }), ("出せていない間", p => p with { Late = true }) })
        {
            w.Pend("1511A", f);
            w.Ticks(1);
            need(w.Order("TH64", "TH63").Last() == "1511A", $"{name}は表の末尾に出る（{w.Text("TH64", "TH63")}）");
            need(w.Enter("TH64", "TH63", w.Order("TH64", "TH63")) is null, $"{name}の並びのまま入る");
            w.Pend("1511A", p => p with { Held = false, Late = false });
            w.Ticks(1);
            need(w.Text("TH64", "TH63") == order, $"{name}に決定しても、そのあと自動の順の位置に戻る（{order} ⇒ {w.Text("TH64", "TH63")}）");
        }

        w.Pend("1511A", p => p with { Held = true });
        w.Ticks(1);
        need(w.Enter("TH64", "TH63", w.Order("TH64", "TH63").Where(t => t != "1511A").Prepend("1511A").ToList(), confirmed: true) is null, "抑止中の列車を上に動かした並びが入る");
        w.Pend("1511A", p => p with { Held = false });
        w.Ticks(1);
        need(w.Before("TH64", "TH63", "1511A", "1646"), $"上に動かして決めた列車は、その位置のまま（{w.Text("TH64", "TH63")}）");
    }

    /// <summary>並べ替えずに決定しただけなら、待ちは自動の順のときと変わらない。</summary>
    private static void Unchanged(World w, Action<bool, string> need)
    {
        w.Spawn("1646", "DF1T");
        w.Ticks(3);
        var (order, wait) = (w.Text("TH64", "TH63"), w.Wait("1646", "TH64"));
        need(w.Enter("TH64", "TH63", w.Order("TH64", "TH63")) is null, "いまの並びのまま入る");
        w.Ticks(3);
        need(w.Text("TH64", "TH63") == order, $"並べ替えずに決定しても、並びは変わらない（{order} ⇒ {w.Text("TH64", "TH63")}）");
        need(w.Wait("1646", "TH64") == wait, $"並べ替えずに決定しても、1646 の待ちは変わらない（{wait} ⇒ {w.Wait("1646", "TH64")}）");
    }

    // 自動運転の 5273（下り。大道寺4番線 22:37:55 着）は、折り返して 5272B（上り。22:43 発）になる。対向の 2095C（下り。藤江 22:46:05 発）は、ダイヤでは 5272B のあと。
    // 2095C の大道寺の番線を変えておく（同じ番線だと「折り返す列車」の決まりで先に待つので、走行順の待ちが見えない）
    private static void Turnback(World w, string at5273, string at2095C)
    {
        w.FollowOf("5272B", "5273");
        w.Track("2095C", "TH65", w.TrackOf("5273", "TH65") == 3 ? 4 : 3);
        w.Spawn("2095C", at2095C); // 先に出す（5273 の進路が開いた番線には出られない）
        w.Spawn("5273", at5273);
        w.Ticks(4);
    }

    /// <summary>後運用は、前の列車が着く前からダイヤの位置に入り、対向列車が待つ。前の列車が遅れても順は変わらない。</summary>
    private static void Follow(World w, Action<bool, string> need)
    {
        Turnback(w, w.Circuit("5273", "TH65"), w.Circuit("2095C", "TH64"));
        need(w.Before("TH65", "TH64", "5272B", "2095C"), $"後運用の 5272B が、ダイヤどおり 2095C より先に入っている（{w.Text("TH65", "TH64")}）");
        need(w.Wait("2095C", "TH64").Contains("5272B（出現前）"), $"2095C は藤江で、後運用の 5272B を待つ（{w.Wait("2095C", "TH64")}）");
        w.Clock(new TimeSpan(22, 58, 0));
        w.Ticks(3);
        need(w.Before("TH65", "TH64", "5272B", "2095C") && w.Wait("2095C", "TH64").Contains("5272B（出現前）"), $"発車時刻を10分過ぎても、順は変わらない（{w.Text("TH65", "TH64")}・{w.Wait("2095C", "TH64")}）");
    }

    /// <summary>前の列車が、対向列車の後ろを走っている: 後運用も前の列車より先にはならず、対向列車は待たない（待つと前の列車が着けない）。</summary>
    private static void FollowBehind(World w, Action<bool, string> need)
    {
        Turnback(w, w.Circuit("5273", "TH63"), w.Circuit("2095C", "TH64"));
        need(w.Before("TH65", "TH64", "2095C", "5273") && w.Before("TH65", "TH64", "5273", "5272B"), $"前を走る 2095C が先になり、後運用の 5272B は 5273 のあとになる（{w.Text("TH65", "TH64")}）");
        need(!w.Wait("2095C", "TH64").Contains("5272B"), $"5273 が後ろにいる 2095C は、5272B を待たない（{w.Wait("2095C", "TH64")}）");
    }

    /// <summary>前の列車が着く番線に、待つ列車よりあとの対向列車がいる: その列車は番線を空けられないので、待たない。</summary>
    private static void FollowBlocked(World w, Action<bool, string> need)
    {
        Turnback(w, "TH65_13LT", w.Circuit("2095C", "TH64"));
        var later = w.Order("TH65", "TH64").SkipWhile(t => t != "2095C").Skip(1).First(t => w.IsUp(t) && t != "5272B");
        w.Track(later, "TH65", w.TrackOf("5273", "TH65"));
        w.Spawn(later, w.Circuit("5273", "TH65"));
        w.Ticks(3);
        need(w.Before("TH65", "TH64", "5272B", "2095C") && w.Before("TH65", "TH64", "2095C", later), $"前提: {later} は 2095C よりあと（{w.Text("TH65", "TH64")}）");
        need(!w.Wait("2095C", "TH64").Contains("5272B"), $"5273 の着く番線に {later} がいる間は、2095C は 5272B を待たない（{w.Wait("2095C", "TH64")}）");
    }

    /// <summary>司令員が前の列車の番線を変えた: 変えた番線に、あとの対向列車がいれば待たない。ダイヤの番線にいるだけなら待つ。</summary>
    private static void FollowBlockedOther(World w, Action<bool, string> need)
    {
        var dia = w.TrackOf("5273", "TH65");
        var moved = dia == 3 ? 4 : 3;
        w.Track("5273", "TH65", moved);
        Turnback(w, "TH65_13LT", w.Circuit("2095C", "TH64"));
        var later = w.Order("TH65", "TH64").SkipWhile(t => t != "2095C").Skip(1).First(t => w.IsUp(t) && t != "5272B");
        w.Track(later, "TH65", moved);
        w.Spawn(later, w.Circuit("5273", "TH65", moved));
        w.Ticks(3);
        need(!w.Wait("2095C", "TH64").Contains("5272B"), $"5273 の変えた番線（{moved}番線）に {later} がいる間は、2095C は 5272B を待たない（{w.Wait("2095C", "TH64")}）");
    }

    /// <summary>前の列車が場内で抑止されている間は、後運用を待たない。外せばまた待つ。</summary>
    private static void FollowHeld(World w, Action<bool, string> need)
    {
        Turnback(w, w.Between("5273", "TH64", "TH65"), w.Circuit("2095C", "TH64"));
        need(w.Wait("2095C", "TH64").Contains("5272B（出現前）"), $"前提: 5273 が大道寺の手前にいる間も、2095C は 5272B を待つ（{w.Wait("2095C", "TH64")}）");
        w.Hold("5273", "TH65", HoldKind.Arrive);
        w.Ticks(2);
        need(!w.Wait("2095C", "TH64").Contains("5272B"), $"5273 を大道寺の場内で抑止したら待たない（{w.Wait("2095C", "TH64")}）");
        w.Hold("5273", "TH65", HoldKind.None);
        w.Ticks(2);
        need(w.Wait("2095C", "TH64").Contains("5272B（出現前）"), $"抑止を外したら、また待つ（{w.Wait("2095C", "TH64")}）");
    }

    internal static void With(string root, Action<World> check, TimeSpan? at = null)
    {
        var temp = Directory.CreateTempSubdirectory("gokko-pending-");   // 乗務員の記録はリポジトリのものを使わない
        try { check(new World(Path.Combine(root, "Gokko.Server", "Data"), temp.FullName, at ?? new TimeSpan(16, 16, 30))); }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { temp.Delete(true); } catch (IOException) { /* 使用中なら残す */ }
        }
    }

    /// <summary>在線と出現前の一覧を渡して周期を進める、進路の判断だけのサーバー。</summary>
    internal sealed class World
    {
        private readonly PlayerRegistry _players;
        private readonly CentralControl _central;
        private readonly RouteEngine _routes;
        private readonly RailData _rail;
        private readonly GameClock _clock = new();
        private readonly Dictionary<string, string> _at = new();
        private readonly List<AiTrains.PendingTrain> _pending = [];

        public World(string dir, string temp, TimeSpan now)
        {
            var data = GameData.Load(dir);
            _rail = RailData.Load(dir, data.Line);
            _central = new CentralControl(_clock);
            _players = new PlayerRegistry(data, _central);
            var log = new IncidentManager(data, _clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            _routes = new RouteEngine(_rail, new RunTimeModel(_rail), _central, _players, log, _clock, new ConnectionTable(_rail), new CrewRoster(temp), new EventStops());
            _central.SetDiaMode(true);
            Clock(now);
            // これから60分に始発駅を出る列車を、出現前の一覧にする
            foreach (var d in _rail.Dia.Values)
            {
                if (_rail.IsIdleTrial(d) || _routes.FirstMarkStop(d) is not (var i and >= 0) || !TimeSpan.TryParse(d.Stops[i].Dep, out var t)) continue;
                if (t > now && t < now + TimeSpan.FromMinutes(60)) _pending.Add(new(d.Number, d.Stops[i].StationId!, d.Stops[i].Track, false, t, false, false));
            }
            _routes.PendingTrains = () => _pending.Where(p => !p.User && p.After == null).ToList();
            _routes.UserPendingTrains = () => _pending.Where(p => p.User).ToList();
            _routes.FollowPendingTrains = () => _pending.Where(p => p.After != null).ToList();
        }

        public void Clock(TimeSpan t) => _clock.Set(t, false);

        /// <summary>出現前の列車を、まだ乗っていないユーザーの列車にする。</summary>
        public void AsUser(string train) => Pend(train, p => p with { User = true });
        /// <summary>出現前の列車を、自動運転列車 after の後運用にする。</summary>
        public void FollowOf(string train, string after) => Pend(train, p => p with { After = after });
        public bool IsUp(string train) => _routes.DirOfTrain(train) == Dir.Up;
        public bool IsUser(string train) => _pending.Any(p => p.Number == train && p.User);
        public void Pend(string train, Func<AiTrains.PendingTrain, AiTrains.PendingTrain> f)
        {
            var i = _pending.FindIndex(p => p.Number == train);
            _pending[i] = f(_pending[i]);
        }

        /// <summary>列車が出る。出現前の一覧には、本物と同じく次の周期まで残る。</summary>
        public void Spawn(string train, string circuit)
        {
            _players.Add(train, ShareMode.Shared);
            _at[train] = circuit;
            Tick();
            _pending.RemoveAll(p => p.Number == train);
        }

        public void Move(string train, string circuit) => _at[train] = circuit;

        /// <summary>番線を司令員が決める。</summary>
        public void Track(string train, string station, int track) => _central.SetTrack(train, station, track, InstructionSource.Dispatcher);

        /// <summary>2駅の間の、その列車の向きの閉塞信号機が守る回路。</summary>
        public string Between(string train, string a, string b)
        {
            var (x, y) = (_rail.Line.ZoneOfStation(a), _rail.Line.ZoneOfStation(b));
            return _rail.Signals.Values.Where(s => s.Direction == _routes.DirOfTrain(train)).SelectMany(s => s.Protects)
                .First(c => _rail.Line.ZoneOfCircuit(c) is { } z && z > Math.Min(x, y) && z < Math.Max(x, y));
        }

        public void Hold(string train, string station, HoldKind kind) => _central.SetHold(train, station, kind != HoldKind.None, InstructionSource.Dispatcher, kind == HoldKind.None ? HoldKind.Both : kind);

        /// <summary>その駅のダイヤの番線。</summary>
        public int TrackOf(string train, string station) => _rail.Dia[train].Stops.First(s => s.StationId == station).Track!.Value;

        /// <summary>その駅の番線（省けばダイヤの番線）の軌道回路。</summary>
        public string Circuit(string train, string station, int? track = null) => _rail.Stations[station].TrackCircuit[track ?? TrackOf(train, station)];

        public void Ticks(int n) { for (var i = 0; i < n; i++) Tick(); }

        private void Tick()
        {
            foreach (var (train, circuit) in _at)
                _players.ApplyReport(train, new ClientReport
                {
                    TrainNumber = train, TrainNumberTyped = true, TrainCrewConnected = true, InGame = true, Speed = circuit.StartsWith("TH") ? 0 : 40, TrackCircuits = [circuit],
                    GameRoutes = (_routes.GetOutput(train)?.Routes ?? []).Select(r => new RouteKey { Interlocking = r.Interlocking, RouteName = r.RouteName }).ToList()
                });
            _routes.Tick();
        }

        /// <summary>司令用管理画面の「この順で決定」（/route/section-order）と同じ処理。入れば null、警告が出れば（入れずに）その文。confirmed は警告を確かめて入れる。</summary>
        public string? Enter(string a, string b, List<string> order, bool confirmed = false)
        {
            var trains = _routes.OnlyInSectionOrder(a, b, order);
            if (!confirmed && trains is { Count: > 0 } && _routes.OrderLoopIfEntered([], [(a, b, trains)]) is { } loop) return loop;
            _central.SetSectionOrder(a, b, trains, InstructionSource.Dispatcher);
            return null;
        }

        /// <summary>表の並びの2本を、first が先になるように入れ替えて決定する。</summary>
        public string? Swap(string a, string b, string first, string second)
        {
            var order = Order(a, b);
            var (i, j) = (order.IndexOf(first), order.IndexOf(second));
            if (i > j) (order[i], order[j]) = (order[j], order[i]);
            return Enter(a, b, order);
        }

        /// <summary>画面の走行順の表の並び。</summary>
        public List<string> Order(string a, string b) => JsonSerializer.SerializeToElement(_routes.SectionsView()).EnumerateArray()
            .First(s => s.GetProperty("a").GetString() == a && s.GetProperty("b").GetString() == b)
            .GetProperty("trains").EnumerateArray().Select(t => t.GetProperty("train").GetString()!).ToList();

        public bool Before(string a, string b, string first, string second)
        {
            var order = Order(a, b);
            return order.IndexOf(first) is >= 0 and var i && order.IndexOf(second) is >= 0 and var j && i < j;
        }

        /// <summary>駅の出発順序を、確かめずに入れる。</summary>
        public void StationOrder(string station, Dir dir, params string[] trains) => _central.SetOrder(station, dir, trains, InstructionSource.Dispatcher);

        /// <summary>スジずらし（◆）の発車時刻。</summary>
        public void OpenAt(string train, string station, TimeSpan t)
        {
            _openAt[(train, station)] = t;
            _central.SetOpenAt(train, station, DateTime.UtcNow + (t - _clock.Now!.Value), InstructionSource.Dispatcher);
        }

        private readonly Dictionary<(string Train, string Station), TimeSpan> _openAt = new();

        /// <summary>ダイヤグラムの見込みの線が、駅に着く・駅を出るロープレ時刻（線の、その駅の最初と最後の点）。</summary>
        public (TimeSpan Arr, TimeSpan Dep) Forecast(string train, string station)
        {
            var now = DateTime.UtcNow;
            var view = JsonSerializer.SerializeToElement(_routes.DiagramView()).EnumerateArray().First(t => t.GetProperty("train").GetString() == train);
            var y = _rail.Line.ZoneOfStation(station);
            var at = view.GetProperty("forecast").EnumerateArray().Where(p => Math.Abs(p.GetProperty("y").GetDouble() - y) < 0.01)
                .Select(p => _clock.Now!.Value + (p.GetProperty("t").GetDateTime() - now)).ToList();
            return (at.Min(), at.Max());
        }

        // ---- 取れた進路のとおりに列車を走らせる（進路の待ちで動けなくなる並びかを見る） ----
        private sealed class Drive { public int Next; public bool Between; public TimeSpan Since; public Queue<string> Path = new(); }
        private readonly Dictionary<string, Drive> _drive = new();

        /// <summary>
        /// 時計を until まで進め、取れた進路のとおりに列車を走らせる。出現前の列車は、時刻が来て番線が空いていれば出す。
        /// 駅は、出発の進路が取れて発車時刻を過ぎたら出る。駅間は1分以上走り、場内の進路が取れたら番線に入る。only の駅から外に出た列車は消す。
        /// 返すのは、列車・駅ごとの着いた・出た時刻
        /// </summary>
        public Dictionary<(string Train, string Station), (TimeSpan Arr, TimeSpan? Dep)> Run(TimeSpan until, IReadOnlyList<string> only)
        {
            var log = new Dictionary<(string Train, string Station), (TimeSpan Arr, TimeSpan? Dep)>();
            List<DiaStop> Stops(string t) => _rail.Dia[t].Stops.Where(s => s.StationId is { } id && _rail.Stations.TryGetValue(id, out var d) && d.RouteControl).ToList();
            TimeSpan? At(string? t) => TimeSpan.TryParse(t, out var v) ? v : null;
            // only の外から来る列車は、only の最初の駅の時刻の90秒前に、その駅の手前に出す
            var from = _clock.Now!.Value;
            var entering = _rail.Dia.Values.Where(d => !_rail.IsIdleTrial(d) && !_at.ContainsKey(d.Number)).Select(d => (d.Number, Stops: Stops(d.Number)))
                .Select(x => (x.Number, I: x.Stops.FindIndex(s => only.Contains(s.StationId!)), x.Stops)).Where(x => x.I > 0 && x.I < x.Stops.Count - 1)
                .Select(x => (x.Number, x.I, Station: x.Stops[x.I].StationId!, At: (At(x.Stops[x.I].Arr ?? x.Stops[x.I].Dep) ?? TimeSpan.Zero) - TimeSpan.FromSeconds(90)))
                .Where(x => x.At > from && x.At <= until).ToList();
            for (var now = from; now <= until; now += TimeSpan.FromSeconds(10))
            {
                Clock(now);
                foreach (var ((t, s), at) in _openAt.ToList()) if (_central.OpenAt(t, s) != null) OpenAt(t, s, at); // 入れ物は実時間なので、進めた時計に合わせ直す
                foreach (var p in _pending.Where(p => p.Due <= now && only.Contains(p.Station) && p.After == null).ToList())
                    if (p.Track is { } pt && _rail.Stations[p.Station].TrackCircuit.TryGetValue(pt, out var c) && !_at.ContainsValue(c)) Spawn(p.Number, c);
                foreach (var e in entering.Where(e => e.At <= now && !_at.ContainsKey(e.Number)).ToList())
                {
                    var c = _rail.Stations[e.Station].Routes[_routes.DirOfTrain(e.Number)!.Value].Arrive.Values.Append(_rail.Stations[e.Station].Routes[_routes.DirOfTrain(e.Number)!.Value].Through).Where(p => p.Count > 0).SelectMany(p => p[0].Approach).First();
                    if (_at.ContainsValue(c)) continue;
                    Spawn(e.Number, c);
                    _drive[e.Number] = new Drive { Next = e.I, Between = true, Since = now };
                    entering.Remove(e);
                }
                foreach (var train in _at.Keys.ToList())
                {
                    var stops = Stops(train);
                    var here = _at[train];
                    if (!_drive.TryGetValue(train, out var d))
                    {
                        var at = stops.FindIndex(s => _rail.Stations[s.StationId!].TrackCircuit.ContainsValue(here));
                        var step = _routes.DirOfTrain(train) == Dir.Down ? 1 : -1;
                        d = _drive[train] = at >= 0 ? new Drive { Next = at, Since = now }
                            : new Drive { Next = stops.FindIndex(s => (_rail.Line.ZoneOfStation(s.StationId!) - (_rail.Line.ZoneOfCircuit(here) ?? 0)) * step > 0), Between = true, Since = now };
                    }
                    if (d.Path.Count > 0) { _at[train] = d.Path.Dequeue(); d.Since = now; continue; } // 進路の回路を順に踏む（踏まないと、進路が解けない）
                    if (d.Next < 0 || d.Next >= stops.Count || !only.Contains(stops[d.Next].StationId!)) { Leave(train); continue; }
                    var stop = stops[d.Next];
                    var st = _rail.Stations[stop.StationId!];
                    var routes = st.Routes[_routes.DirOfTrain(train)!.Value];
                    var open = (_routes.GetOutput(train)?.Routes ?? []).Select(r => (r.Interlocking, r.RouteName)).ToHashSet();
                    bool Open(List<RouteDef> path) => path.Count > 0 && path.All(r => open.Contains((r.Interlock, r.Name)));
                    if (d.Between)
                    {
                        if (now - d.Since < TimeSpan.FromSeconds(60)) continue;
                        if (stop.Track == null && Open(routes.Through)) // 番線を使わない通過（江ノ原信号場）
                        {
                            log[(train, st.Id)] = (now, now);
                            var last = d.Next + 1 >= stops.Count || !only.Contains(stops[d.Next + 1].StationId!);
                            d.Path = new(routes.Through.SelectMany(r => r.Circuits).Distinct().Where(c => c != here));
                            if (!last) d.Path.Enqueue(Approach(train, st.Id, stops[d.Next + 1].StationId!));
                            (d.Next, d.Since) = (d.Next + 1, now);
                            continue;
                        }
                        if (routes.Arrive.FirstOrDefault(a => Open(a.Value)) is not { Value: not null } home) continue;
                        var platform = st.TrackCircuit[home.Key];
                        d.Path = new(home.Value.SelectMany(r => r.Circuits).Distinct().TakeWhile(c => c != platform).Append(platform));
                        (d.Between, d.Since) = (false, now);
                        log[(train, st.Id)] = (now, null);
                        continue;
                    }
                    if (d.Next == stops.Count - 1 || !only.Contains(stops[d.Next + 1].StationId!))
                    {
                        // この先は見ない。発車時刻と1分の停車を過ぎたら消す（番線をふさいだままにしない）
                        if (now - d.Since >= TimeSpan.FromSeconds(60) && !(At(stop.Dep) is { } end && now < end)) Leave(train);
                        continue;
                    }
                    if (now - d.Since < TimeSpan.FromSeconds(stop.Stop == "通" ? 0 : 20) || At(stop.Dep) is { } dep && now < dep) continue;
                    if (routes.Depart.Values.FirstOrDefault(Open) is not { } exit) continue;
                    var next = _rail.Stations[stops[d.Next + 1].StationId!];
                    log[(train, st.Id)] = (log.TryGetValue((train, st.Id), out var l) ? l.Arr : now, now);
                    var approach = Approach(train, st.Id, next.Id);
                    d.Path = new(exit.SelectMany(r => r.Circuits).Distinct().Where(c => c != here && c != approach).Append(approach));
                    (d.Next, d.Between, d.Since) = (d.Next + 1, true, now);
                }
                Tick();
            }
            return log;
        }

        /// <summary>駅 from を出た列車が、駅 to の場内（通過）の進路を待つ所の軌道回路。</summary>
        private string Approach(string train, string from, string to)
        {
            var routes = _rail.Stations[to].Routes[_routes.DirOfTrain(train)!.Value];
            var (x, y) = (_rail.Line.ZoneOfStation(from), _rail.Line.ZoneOfStation(to));
            return routes.Arrive.Values.Append(routes.Through).Where(p => p.Count > 0).SelectMany(p => p[0].Approach).FirstOrDefault(c => _rail.Line.ZoneOfCircuit(c) is { } z && z > Math.Min(x, y) && z < Math.Max(x, y))
                   ?? Between(train, from, to);
        }

        private void Leave(string train) { _at.Remove(train); _drive.Remove(train); _players.Remove(train, leaveGhost: false); }

        public string Where(string train) => _at.GetValueOrDefault(train, "（いない）");

        public string Text(string a, string b) => string.Join(" → ", Order(a, b));

        /// <summary>その駅での状態（待ちの理由）の文。</summary>
        public string Wait(string train, string station) => JsonSerializer.SerializeToElement(_routes.OrdersView()).EnumerateArray()
            .First(s => s.GetProperty("station").GetString() == station).GetProperty("trains").EnumerateArray()
            .Where(t => t.GetProperty("train").GetString() == train).Select(t => t.GetProperty("status").GetString()!).FirstOrDefault() ?? "";
    }
}

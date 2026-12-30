namespace Gokko.Server.Services;

/// <summary>
/// 司令員がいないときの駅扱いの開放（2026-12-05 ユーザーと決めた）。
/// ・申請: 信号制御盤の駅は、信号扱いでその駅に出勤したこと。人間卒業モードは、区間の画面の［申請］（区間の駅が全部申請になったこと）
/// ・司令員がいないとき（AutoInstructionRule.MayOverridePerson）に申請が出たら、その駅（区間の駅）の自動の進路を新しく取らない（CentralControl.SetReleaseHold）。
///   サーバーがその駅で取った進路が全部解けたら（RouteEngine.AutoRoutesAt が 0。進路の中を走っている列車もいない）、
///   信号制御盤の駅は駅扱いに、人間卒業モードは区間を許可にして、駅あての運転通告書（DiaNotices.IssueStation）を出す。
///   近づいて場内の手前で止まった列車は、駅側が扱う（「接近している列車がいない」は待たない。止めている間は来た列車が止まって待つので、いつまでも出せなくなる）
/// ・司令員がいるときは今までどおり司令員が手で許可する（申請は司令用管理画面に「申請あり」と出るだけ）。許可待ちの間に司令員が出勤したら、止めていた自動の進路を戻し、司令員に任せる。
///   自動で開放した駅は、司令員が出勤しても取り上げない
/// ・返す: 信号扱いの退勤・人間卒業モードの申請の取り下げで、すぐ元の扱いに戻し、自動の進路に戻す（通告は出さない）。
///   自動で開放した駅の信号扱い・申請した人が RelayIdleLimit（30分）操作しなければ、退勤・取り下げにする（司令員の自動退勤と同じ決まり）
/// ・人間卒業モードの区間に出勤した信号扱いも、申請の有無によらず RelayIdleLimit 操作しなければ自動で退勤にする（SectionLeavers）。
///   対象は自動で開放した区間と、司令員が不在でまだ開放していない区間。司令員が許可した区間と、司令員の出勤中でまだ開放していない区間は対象外
/// ・司令員が開放した駅の扱いを変えた（駅の扱いを変えた・区間の許可を取り消した）ら、そちらに従い、自動で開放したことは忘れる
/// 覚えるのはメモリだけ（再起動で忘れる。出勤は残るので、起動のあとにまた申請として扱う）。
/// </summary>
public sealed class StationRelease : BackgroundService
{
    private readonly CentralControl _central;
    private readonly CrewRoster _crew;
    private readonly RouteEngine _engine;
    private readonly DiaNotices _notices;
    private readonly RelayPanels _panels;
    private readonly IncidentManager _incidents;
    private readonly RailData _rail;
    private readonly object _lock = new();

    // 自動で駅扱いにした信号制御盤の駅 → 前の扱い（返すときに戻す）
    private readonly Dictionary<string, string> _granted = new();
    // 自動で許可した人間卒業モードの区間
    private readonly HashSet<string> _grantedSections = new();
    // 開放の通告（駅 ID か区間 ID → 通告番号）
    private readonly Dictionary<string, string> _noticeOf = new();
    // 自動の進路を止めている駅（前の Tick で入れたもの）
    private readonly HashSet<string> _holds = new();
    // 許可を待っている駅・区間（画面に出す）
    private readonly HashSet<string> _pending = new();
    private readonly HashSet<string> _pendingSections = new();

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    public const string Head = "自動（駅扱いの開放）";

    public StationRelease(CentralControl central, CrewRoster crew, RouteEngine engine, DiaNotices notices, RelayPanels panels, IncidentManager incidents, RailData rail)
    {
        _central = central;
        _crew = crew;
        _engine = engine;
        _notices = notices;
        _panels = panels;
        _incidents = incidents;
        _rail = rail;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Tick(DateTime.UtcNow); }
            catch (Exception ex) { _incidents.NoteFileOnly($"駅扱いの開放: {ex.Message}"); }
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>信号扱いで出勤している駅 → 出勤している人（社員番号）。</summary>
    private Dictionary<string, List<string>> RelayAttendees() =>
        _crew.RoleAttendees().First(r => r.Role == CrewRoster.RelayKeyRole).People
            .Where(p => p.Station.Length > 0 && _panels.Get(p.Station) is { CtcOnly: false })
            .GroupBy(p => p.Station).ToDictionary(g => g.Key, g => g.Select(p => p.Id).ToList());

    /// <summary>
    /// 人間卒業モードの区間に出勤していて、自動で退勤にする人（_lock の中で、この Tick の申請の取り下げより前に呼ぶ）。
    /// 区間は重なる（館浜〜三郷と、その半分の2区間）ので、出勤した区間と駅が重なる区間の開放も見る。
    /// 自動で開放した区間に複数人いるときは、全員が放置の場合だけ退勤にする。
    /// </summary>
    private List<string> SectionLeavers(bool auto, DateTime now)
    {
        var people = _crew.RoleAttendees().First(r => r.Role == CrewRoster.RelayKeyRole).People
            .Select(p => (p.Id, Section: GraduateSections.Get(p.Station))).Where(p => p.Section != null)
            .Select(p => (p.Id, Section: p.Section!)).ToList();
        if (people.Count == 0) return new List<string>();
        var allowed = GraduateSections.All.Where(s => _central.GraduateSectionAllowed(s.Id)).ToList();
        var leavers = new List<string>();
        foreach (var (id, sec) in people)
        {
            var open = allowed.Where(s => Overlaps(s, sec)).ToList();
            if (open.Any(s => !_grantedSections.Contains(s.Id))) continue;   // 司令員が許可した
            if (open.Count == 0 && !auto) continue;                          // 司令員が出勤中で、まだ開放していない
            var together = people.Where(p => p.Section.Id == sec.Id || open.Any(s => Overlaps(s, p.Section)));
            if (together.All(p => Idle(_crew.RoleLastAction(CrewRoster.RelayKeyRole, p.Id), now))) leavers.Add(id);
        }
        return leavers;
    }

    private static bool Overlaps(GraduateSection a, GraduateSection b) => a.Stations.Any(b.Stations.Contains);

    private static bool Idle(DateTime? last, DateTime now) => last is { } t && now - t >= CrewRoster.RelayIdleLimit;

    public void Tick(DateTime now)
    {
        var auto = AutoInstructionRule.MayOverridePerson(_crew);
        var notes = new List<string>();
        var issue = new List<(string Key, IReadOnlyList<string> Stations, string Label, string Letter)>();
        var withdrawGraduate = new List<string>();
        var leave = new List<string>();

        var attendees = RelayAttendees();
        lock (_lock)
        {
            var holds = new HashSet<string>();
            _pending.Clear();
            _pendingSections.Clear();

            // ---- 信号制御盤の駅（信号扱いの出勤が申請） ----
            foreach (var (st, prev) in _granted.ToList())
            {
                if (_central.ModeOf(st) != "local")
                {
                    _granted.Remove(st); _noticeOf.Remove(st);   // 司令員が扱いを変えた: そちらに従う
                    continue;
                }
                var people = attendees.GetValueOrDefault(st) ?? new List<string>();
                var idle = people.Where(id => Idle(_crew.RoleLastAction(CrewRoster.RelayKeyRole, id), now)).ToList();
                if (idle.Count > 0 && idle.Count == people.Count) { leave.AddRange(idle); people = new List<string>(); }
                if (people.Count == 0)
                {
                    _central.SetMode(st, prev, Head);
                    _granted.Remove(st); _noticeOf.Remove(st);
                    notes.Add($"{Head}: {Name(st)} の信号扱いが退勤したので、{ModeLabel(prev)}に戻し、自動の進路に戻しました" + (idle.Count > 0 ? $"（{(int)CrewRoster.RelayIdleLimit.TotalMinutes}分操作なしで自動退勤）" : ""));
                    continue;
                }
                holds.Add(st);
            }
            foreach (var (st, people) in attendees)
            {
                if (_granted.ContainsKey(st) || !auto || _central.ModeOf(st) == "local") continue;   // 司令員がいる・もう駅扱い（司令員が開放した）
                if (people.All(id => Idle(_crew.RoleLastAction(CrewRoster.RelayKeyRole, id), now))) { leave.AddRange(people); continue; }
                holds.Add(st);
                if (_engine.AutoRoutesAt(st) > 0) { _pending.Add(st); continue; }
                var prev = _central.ModeOf(st);
                _central.SetMode(st, "local", Head);
                _granted[st] = prev;
                notes.Add($"{Head}: {Name(st)} の自動の進路が全部解けたので、駅扱いを開放しました（信号扱いの出勤による申請。司令員不在）");
                issue.Add((st, [st], $"{Name(st)} 駅扱いの開放", "駅扱いを開放する。解放の鍵を R にして、信号制御盤で扱うこと。"));
            }

            // ---- 人間卒業モード（区間の駅が全部申請になったら申請） ----
            leave.AddRange(SectionLeavers(auto, now));
            foreach (var id in _grantedSections.ToList())
            {
                var sec = GraduateSections.Get(id)!;
                if (!_central.GraduateSectionAllowed(id)) { _grantedSections.Remove(id); _noticeOf.Remove(id); continue; }   // 司令員が許可を取り消した
                var by = sec.Stations.Select(s => _panels.Get(s)?.GraduateBy).Where(b => !string.IsNullOrEmpty(b)).Distinct().ToList();
                var idle = by.Count > 0 && by.All(b => Idle(LastAction(b!), now));
                if (idle) withdrawGraduate.AddRange(sec.Stations);
                if (idle || !sec.Stations.All(_central.GraduateApplied))
                {
                    _central.SetGraduateAllowed(id, false);
                    _grantedSections.Remove(id); _noticeOf.Remove(id);
                    notes.Add($"{Head}: 人間卒業モード {sec.Name} の申請が" + (idle ? $"{(int)CrewRoster.RelayIdleLimit.TotalMinutes}分操作なしなので取り下げ、" : "取り下げられたので、") + "許可を取り消し、自動の進路に戻しました");
                }
            }
            foreach (var sec in GraduateSections.All)
            {
                if (!auto || _central.GraduateSectionAllowed(sec.Id) || !sec.Stations.All(_central.GraduateApplied)) continue;
                // 区間が重なるとき（館浜〜三郷と館浜〜大道寺）は、大きいほうだけを申請として見る（画面は区間の駅を全部まとめて申請する）
                if (GraduateSections.All.Any(o => o.Stations.Length > sec.Stations.Length && sec.Stations.All(o.Stations.Contains) && o.Stations.All(_central.GraduateApplied))) continue;
                var by = sec.Stations.Select(s => _panels.Get(s)?.GraduateBy).Where(b => !string.IsNullOrEmpty(b)).Distinct().ToList();
                if (by.Count > 0 && by.All(b => Idle(LastAction(b!), now))) { withdrawGraduate.AddRange(sec.Stations); continue; }
                holds.UnionWith(sec.Stations);
                if (sec.Stations.Any(s => _engine.AutoRoutesAt(s) > 0)) { _pendingSections.Add(sec.Id); continue; }
                _central.SetGraduateAllowed(sec.Id, true);
                _grantedSections.Add(sec.Id);
                notes.Add($"{Head}: 人間卒業モード {sec.Name} の自動の進路が全部解けたので、駅扱いを開放しました（画面からの申請。司令員不在）");
                issue.Add((sec.Id, sec.Stations, $"人間卒業モード {sec.Name} 駅扱いの開放", $"{sec.Name}間の各駅の駅扱いを開放する。人間卒業モードの画面で扱うこと。"));
            }

            foreach (var st in _holds.Except(holds)) _central.SetReleaseHold(st, false);
            foreach (var st in holds.Except(_holds)) _central.SetReleaseHold(st, true);
            _holds.Clear();
            _holds.UnionWith(holds);
        }

        foreach (var id in leave.Distinct())
        {
            _crew.SetRoleAttend(id, CrewRoster.RelayKeyRole, false);
            notes.Add($"{Head}: 信号扱い（{_crew.InfoOf(id)?.Name ?? id}）を{(int)CrewRoster.RelayIdleLimit.TotalMinutes}分操作なしで退勤にしました");
        }
        foreach (var st in withdrawGraduate.Distinct()) _panels.Get(st)?.Operate("graduate", "off", null, false, null);
        foreach (var n in notes) _incidents.Note(n);
        foreach (var (key, stations, label, letter) in issue)
            if (_notices.IssueStation(stations, label, letter, now) is { } notice)
                lock (_lock) _noticeOf[key] = notice.Number;
    }

    private DateTime? LastAction(string id) => _crew.LastActionOf(id);

    private string Name(string st) => _rail.Line.StationName(st);

    private static string ModeLabel(string mode) => mode == "central" ? "集中扱い" : mode == "local" ? "駅扱い" : "列車扱い";

    /// <summary>駅の開放の様子: "pending"（許可待ち）・"auto"（自動で開放した）・null（どちらでもない）。司令用管理画面に出す。</summary>
    public string? StateOf(string station)
    {
        var applied = RelayAttendees().ContainsKey(station);
        lock (_lock) return !applied ? null : _granted.ContainsKey(station) ? "auto" : _pending.Contains(station) ? "pending" : null;
    }

    /// <summary>人間卒業モードの区間の開放の様子: "pending"・"auto"・null。</summary>
    /// 見回り（1秒ごと）の合間に申請が取り下げられたら、もう開放していないものとして返す（取り下げのあと、許可を取り消すまでの間も "auto" と見せない）。
    public string? SectionStateOf(string section)
    {
        var applied = GraduateSections.Get(section) is { } sec && sec.Stations.All(_central.GraduateApplied);
        lock (_lock) return !applied ? null : _grantedSections.Contains(section) ? "auto" : _pendingSections.Contains(section) ? "pending" : null;
    }

    /// <summary>開放の通告の番号（駅 ID か区間 ID。出していなければ null）。</summary>
    public string? NoticeOf(string key)
    {
        lock (_lock) return _noticeOf.GetValueOrDefault(key);
    }
}

using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>在線共有の列車がいる回路。Standing は止まっている。</summary>
public sealed record SectionTrain(string Conn, IReadOnlyCollection<string> Circuits, bool Standing);

/// <summary>単線区間へ出る進路を取れない理由。Facing: 区間がその向きになっている。Conn: 区間にいて、ふさいでいる列車の接続ID。どちらも null なら、向きが決まっていない。</summary>
public sealed record SectionRefusal(Dir? Facing, string? Conn);

/// <summary>
/// 単線区間の方向。区間ごとに1つだけ持ち、転換の条件がそろったときにだけ変わる。単線区間へ出る出発進路は、
/// 自動・自動運転列車・司令員・手動進路・信号制御盤・人間卒業モードのどれで取るときも、<see cref="Take"/> を通す
/// （判定・転換・鎖錠を1つのロックの中で行う）。
///
/// 転換の条件は、反対向きの出発進路が鎖錠されていないことと、次の回路に列車がいないこと:
/// 駅間の回路（駅の分岐の回路を含む）と、反対側の駅の出発信号機の内方（番線の回路は除く）。
/// 出す側の駅の内方だけにいる列車は数えない。同じ向きに出る列車か、着いた対向列車の最後尾で、どちらも向かい合わない
/// （数えると、番線より長い対向列車が着いて止まっている間、反対の番線から出られない）。進路の回路の重なりは連動の確認が見る。
///
/// ロックの順は RouteEngine → RelayStation → このクラス。ほかのロックは中で取らない
/// </summary>
public sealed class SectionDirections
{
    private sealed class Section
    {
        public HashSet<string> Between = new();
        public readonly Dictionary<Dir, HashSet<string>> Inner = new() { [Dir.Up] = new(), [Dir.Down] = new() };   // その向きに出る駅の、出発信号機の内方
        public readonly Dictionary<Dir, HashSet<string>> Tracks = new() { [Dir.Up] = new(), [Dir.Down] = new() };  // その向きに出る駅の、番線
        public Dir? Now;
        public Dir? Lever;   // 信号制御盤の方向てこで決めた向き。進路を取るだけでは変わらない
        public readonly Dictionary<string, HashSet<Dir>> Holds = new();   // 進路を取った側（自動・司令員は1つ、盤は駅ごと）→ 鎖錠している出発の向き
    }

    private readonly object _lock = new();
    private readonly Dictionary<(string, string), Section> _sections = new();
    private IReadOnlyList<SectionTrain> _trains = [];
    private long _seenAt;
    private IReadOnlyDictionary<string, Dir> _dirs = new Dictionary<string, Dir>();
    private IReadOnlyDictionary<string, HashSet<string>> _shunting = new Dictionary<string, HashSet<string>>();

    private static (string, string) Norm((string, string) k) => string.CompareOrdinal(k.Item1, k.Item2) <= 0 ? k : (k.Item2, k.Item1);
    private static Dir Opposite(Dir d) => d == Dir.Up ? Dir.Down : Dir.Up;

    private Section Of((string, string) key)
    {
        if (!_sections.TryGetValue(Norm(key), out var s)) _sections[Norm(key)] = s = new Section();
        return s;
    }

    // =========================================================================================
    // 区間の定義と、いまの状態（在線・鎖錠・方向てこ）
    // =========================================================================================

    public void Define((string, string) key, IEnumerable<string> between, Func<Dir, IEnumerable<string>> inner, Func<Dir, IEnumerable<string>> tracks)
    {
        lock (_lock)
        {
            var s = Of(key);
            s.Between = between.ToHashSet();
            foreach (var d in new[] { Dir.Up, Dir.Down })
            {
                s.Inner[d].UnionWith(inner(d));
                s.Tracks[d].UnionWith(tracks(d));
            }
        }
    }

    /// <summary>在線（ほかの列車から見えない、出現待ちの列車は除く）。at は在線を読む直前の Environment.TickCount64 で、前に届いたものより古ければ使わない。</summary>
    public void Observe(IEnumerable<PlayerInfo> players, long at)
    {
        var trains = players.Where(p => p.CountsAsOnTrack && p.TrackCircuits.Count > 0 && !PlayerRegistry.NotYetOnTrack(p))
            .Select(p => new SectionTrain(p.ConnectionId, p.TrackCircuits.ToHashSet(), p.Speed < 1)).ToList();
        lock (_lock)
        {
            if (at < _seenAt) return;
            (_trains, _seenAt) = (trains, at);
        }
    }

    /// <summary>列車の向きと、側線（Y線・E線）への入換で使っている回路（駅構内の入換なので、区間にいるとみなさない）。どちらも接続ごと。</summary>
    public void Describe(IReadOnlyDictionary<string, Dir> dirs, IReadOnlyDictionary<string, HashSet<string>> shunting)
    {
        lock (_lock) (_dirs, _shunting) = (dirs, shunting);
    }

    /// <summary>owner がいま鎖錠している出発進路の、区間と向き。毎回全部を渡す（消えた列車・取り消した進路の鎖錠が残らないように）。</summary>
    public void SetHolds(string owner, IEnumerable<((string, string) Section, Dir Dir)> holds)
    {
        lock (_lock)
        {
            foreach (var s in _sections.Values) s.Holds.Remove(owner);
            foreach (var (key, dir) in holds) Hold(Of(key), owner, dir);
        }
    }

    private static void Hold(Section s, string owner, Dir dir)
    {
        if (!s.Holds.TryGetValue(owner, out var dirs)) s.Holds[owner] = dirs = new();
        dirs.Add(dir);
    }

    // =========================================================================================
    // 読み取り
    // =========================================================================================

    public Dir? DirOf((string, string) key)
    {
        lock (_lock) return _sections.TryGetValue(Norm(key), out var s) ? s.Now : null;
    }

    /// <summary>区間が使われているか（出発進路が鎖錠されている・列車がいる・方向てこで決めている）。</summary>
    public bool Locked((string, string) key)
    {
        lock (_lock) return _sections.TryGetValue(Norm(key), out var s) && (s.Lever != null || s.Holds.Count > 0 || Running(s).Count > 0);
    }

    /// <summary>区間へ dir 向きに出る進路を取れない理由。取れるなら null。self は進路を取る列車（自分の在線では断らない）。</summary>
    public SectionRefusal? Refusal((string, string) key, Dir dir, string? self = null)
    {
        lock (_lock) return Judge(Of(key), dir, self);
    }

    /// <summary>いま dir 向きか、dir 向きに転換できるか（方向てこを倒したときに、向きを変えてよいか）。</summary>
    public bool CanTurn((string, string) key, Dir dir)
    {
        lock (_lock) return Of(key) is var s && (s.Now == dir || Turnable(s, dir, null));
    }

    // =========================================================================================
    // 転換と鎖錠
    // =========================================================================================

    /// <summary>区間へ出る進路を取る: 取れれば、要るときは転換し、owner の鎖錠を加える。1つでも取れなければ何も変えずに理由を返す。</summary>
    public SectionRefusal? Take(IReadOnlyCollection<((string, string) Section, Dir Dir)> departures, string owner, string? self = null)
    {
        lock (_lock)
        {
            foreach (var (key, dir) in departures)
                if (Judge(Of(key), dir, self) is { } no) return no;
            foreach (var (key, dir) in departures)
            {
                var s = Of(key);
                s.Now = dir;
                Hold(s, owner, dir);
            }
            return null;
        }
    }

    /// <summary>
    /// 毎周期: 方向てこで決めた向きへ、条件がそろっていれば転換する。
    /// 区間の中にいる列車と向きが合わなくなった区間（サーバーの再起動のあと・列番の変更・列車の出現と引き継ぎ）は、その列車の向きに合わせる
    /// （合わせないと、列車が閉塞信号機の停止で動けない）
    /// </summary>
    public void Settle(Func<(string, string), Dir?> lever)
    {
        lock (_lock)
            foreach (var (key, s) in _sections)
            {
                s.Lever = lever(key);
                var running = Running(s);
                if (running.Count > 0)
                {
                    // 向きの分からない列車・向かい合う列車がいる間は変えない
                    if (running.Select(t => t.Dir).Distinct().ToList() is not [{ } dir] || dir == s.Now) continue;
                    // 反対向きの出発が鎖錠されているときは、列車が駅を離れているときだけ合わせる（反対向きの出発信号機は停止になる）。
                    // 番線で列番を変えただけの列車に合わせると、その列車は鎖錠で出られず、先に取った列車は停止で出られなくなる
                    if (!HeldTo(s, Opposite(dir)) || running.All(t => !s.Tracks.Values.Any(x => t.Train.Circuits.Any(x.Contains)))) s.Now = dir;
                }
                else if (s.Lever is { } to && to != s.Now) { if (Turnable(s, to, null)) s.Now = to; }
                // 上で列車に合わせた区間が空いた: 鎖錠が残っている出発の向きへ戻す
                else if (s.Lever == null && s.Now is { } now && !HeldTo(s, now) && HeldTo(s, Opposite(now)) && Turnable(s, Opposite(now), null)) s.Now = Opposite(now);
            }
    }

    private static bool HeldTo(Section s, Dir dir) => s.Holds.Values.Any(h => h.Contains(dir));

    private SectionRefusal? Judge(Section s, Dir dir, string? self)
    {
        if (s.Lever is { } lever && lever != dir) return new SectionRefusal(lever, null);
        if (s.Now == dir)
            return HeldTo(s, Opposite(dir)) ? new SectionRefusal(Opposite(dir), null)
                : Blocking(s, dir, self).FirstOrDefault(t => Direction(t) != dir) is { } facing ? new SectionRefusal(null, facing.Conn) : null;
        if (HeldTo(s, Opposite(dir))) return new SectionRefusal(s.Now, null);
        return Blocking(s, dir, self).FirstOrDefault() is { } blocker ? new SectionRefusal(s.Now, blocker.Conn) : null;
    }

    private bool Turnable(Section s, Dir dir, string? self) => !HeldTo(s, Opposite(dir)) && !Blocking(s, dir, self).Any();

    private Dir? Direction(SectionTrain t) => _dirs.TryGetValue(t.Conn, out var d) ? d : null;

    private IEnumerable<string> Counted(SectionTrain t) => _shunting.TryGetValue(t.Conn, out var x) ? t.Circuits.Where(c => !x.Contains(c)) : t.Circuits;

    /// <summary>dir 向きに出すとき、いてはいけない所にいる列車（self を除く）。</summary>
    private IEnumerable<SectionTrain> Blocking(Section s, Dir dir, string? self)
    {
        var far = Opposite(dir);
        foreach (var t in _trains.Where(t => t.Conn != self))
            if (Counted(t).Any(s.Between.Contains)) yield return t;
            // 反対側の駅に同じ向きで着いて、番線に止まっている列車の最後尾は、向かい合わない
            else if (Counted(t).Any(s.Inner[far].Contains) && !(t.Standing && Direction(t) == dir && t.Circuits.Any(s.Tracks[far].Contains))) yield return t;
    }

    /// <summary>区間の中にいる列車: 駅間の回路か、自分の向きの出発信号機の内方にいる。1本もいなくて、まだ向きの決まっていない区間では、着いた列車の最後尾を見る。</summary>
    private List<(SectionTrain Train, Dir? Dir)> Running(Section s)
    {
        List<(SectionTrain, Dir?)> At(Func<Dir?, string, bool> inside) =>
            _trains.Select(t => (Train: t, Dir: Direction(t))).Where(t => Counted(t.Train).Any(c => inside(t.Dir, c))).ToList();
        bool Inner(string c) => s.Inner.Values.Any(x => x.Contains(c));
        var list = At((dir, c) => s.Between.Contains(c) || (dir is { } d ? s.Inner[d].Contains(c) : Inner(c)));
        return list.Count > 0 || s.Now != null ? list : At((_, c) => Inner(c));
    }
}

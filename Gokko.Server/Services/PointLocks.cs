namespace Gokko.Server.Services;

/// <summary>進路が要る転てつ器とその向き（N・R）。Circuits は転てつ器の回路のうち進路の中にあるもの（過走余裕などで進路の外にあれば空）。
/// ReleaseSeconds は、進路の外の転てつ器を、列車が番線に収まってから解くまでの秒数。</summary>
public sealed record RoutePoint(string Point, string Position, IReadOnlyList<string> Circuits, int ReleaseSeconds);

/// <summary>転てつ器の鎖錠。Conn は進路の列車の接続ID（司令員・信号制御盤の進路は null）、Holder は画面に出す持ち主。</summary>
public sealed record PointHold(string Interlock, string Point, string Position, string Route, string? Conn, string Holder);

/// <summary>
/// 全駅の転てつ器の鎖錠。どの向きに、どの進路が鎖錠しているかを1か所で持つ。自動・自動運転列車・司令員・手動進路・
/// 信号制御盤・人間卒業モードのどれで取る進路も、<see cref="Take"/> を通す（判定と鎖錠を1つのロックの中で行う）。
/// 同じ向きの鎖錠は重なってよい。
///
/// ロックの順は RouteEngine → RelayStation → このクラス。ほかのロックは中で取らない
/// </summary>
public sealed class PointLocks
{
    private readonly object _lock = new();
    private readonly Dictionary<string, List<PointHold>> _holds = new();   // 進路を取った側（自動・司令員は1つ、盤は駅ごと）→ 鎖錠

    /// <summary>owner がいま持っている鎖錠。毎回全部を渡す（消えた列車・取り消した進路の鎖錠が残らないように）。</summary>
    public void SetHolds(string owner, IEnumerable<PointHold> holds)
    {
        var list = holds.ToList();
        lock (_lock) _holds[owner] = list;
    }

    /// <summary>wants の転てつ器を逆の向きに鎖錠しているもの。なければ null。except は見ない持ち主、ignore は見ない列車の接続ID。</summary>
    public PointHold? Refusal(IReadOnlyCollection<PointHold> wants, string? except = null, string? ignore = null)
    {
        lock (_lock) return Judge(wants, except, ignore);
    }

    /// <summary>進路を取る: 取れれば owner の鎖錠を加える。1つでも逆の向きに鎖錠されていれば、何も変えずにその鎖錠を返す。</summary>
    public PointHold? Take(IReadOnlyCollection<PointHold> wants, string owner, string? except = null, string? ignore = null)
    {
        lock (_lock)
        {
            if (Judge(wants, except, ignore) is { } no) return no;
            if (!_holds.TryGetValue(owner, out var mine)) _holds[owner] = mine = new();
            mine.AddRange(wants);
            return null;
        }
    }

    /// <summary>進路の転てつ器が、まだ鎖錠されているか。</summary>
    public bool HoldsRoute(string interlock, string route)
    {
        lock (_lock) return _holds.Values.Any(l => l.Any(h => h.Interlock == interlock && h.Route == route));
    }

    private PointHold? Judge(IReadOnlyCollection<PointHold> wants, string? except, string? ignore)
    {
        if (wants.Count == 0) return null;
        foreach (var (owner, list) in _holds)
        {
            if (owner == except) continue;
            foreach (var h in list)
                if ((ignore == null || h.Conn != ignore) && wants.Any(w => w.Interlock == h.Interlock && w.Point == h.Point && w.Position != h.Position)) return h;
        }
        return null;
    }
}

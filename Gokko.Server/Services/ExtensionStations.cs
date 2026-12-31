namespace Gokko.Server.Services;

/// <summary>内線番号を持てる駅の一覧。</summary>
public static class ExtensionStations
{
    /// <summary>
    /// 連動装置のある駅（盤のデータがまだない駅も入れる）。路線の順（赤山町 → 館浜）。
    /// 信号制御盤の駅を選ぶ画面（/api/relay/stations）と同じ並び。
    /// </summary>
    public static List<PhoneStation> List(RelayPanels panels, RailData rail, LineMap line)
    {
        var built = panels.StationList();
        var ids = rail.Routes.Values.Select(r => r.StationId).Where(s => s != "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        ids.UnionWith(built.Select(s => s.Id));
        var order = line.StationIds.Where(ids.Contains).ToList();
        order.AddRange(ids.Except(order, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal));
        return order.Select(id =>
        {
            var name = built.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)).Name ?? line.StationName(id);
            var label = name.EndsWith("信号場") ? name : name + "駅";
            return new PhoneStation(id, label, InLine(id), [name, label]);
        }).ToList();
    }

    /// <summary>
    /// 場所の名前から駅の位置を引く。位置は駅ID の番号（江ノ原信号場など S の付く駅は、番号 − 0.5）。駅でなければ null。
    /// 盤のない駅の電話機もあるので、路線データの駅の名前すべてから探す。
    /// </summary>
    public static Func<string, double?> Positions(LineMap line) => place =>
    {
        var id = line.StationIdByName(place) ?? (place.EndsWith('駅') ? line.StationIdByName(place[..^1]) : null);
        if (id == null || !int.TryParse(new string(id.Where(char.IsAsciiDigit).ToArray()), out var n)) return null;
        return id.EndsWith('S') ? n - 0.5 : n;
    };

    /// <summary>駅のホームの数（駅係員の担当ホームの分け方）。駅の携帯電話の台数を決める。</summary>
    public static List<PlatformCount> PlatformCounts(StationPlatforms platforms) =>
        platforms.Stations.Select(s => new PlatformCount(s.Name, s.Platforms.Count)).ToList();

    /// <summary>線区の中の駅か（赤山町 TH58 〜 館浜 TH76）。前の形式の番号のとき、三郷など線区の外の盤は電話帳に載せない。</summary>
    private static bool InLine(string stationId) =>
        int.TryParse(new string(stationId.Where(char.IsAsciiDigit).ToArray()), out var n) && n is >= 58 and <= 76;
}

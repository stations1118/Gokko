using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gokko.Server.Services;

/// <summary>
/// 行路の箱ダイヤ（出勤簿・運用表）。区間・時刻・切れ目の記号はタブレットの行路（DutyView）と同じもので、
/// 横に並べる駅の順、前の列車との間の分数、渡・取、入換（時刻表の折返しが入換のもの）を足す。画面は wwwroot/boxdia.js。
/// </summary>
public sealed partial class RouteEngine
{
    public sealed record BoxRow(string Kind, string Train, string? Type, string From, string To, string? Dep, string? Arr, bool DepIsArr,
        string? Mark, int? Wait, bool Nap, bool Take, bool Hand, string? Shunt, string? Cancel);

    public sealed record Box(string Id, int HandleMinutes, string? Start, string? End, List<string> Stations, List<BoxRow> Rows);

    /// <summary>行路がなければ null。</summary>
    public Box? BoxDiagram(string id, DutyRoster roster)
    {
        if (roster.DutyById(id) is not { } duty) return null;
        lock (_lock)
        {
            var view = JsonSerializer.SerializeToNode(DutyView(duty, null, roster), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var items = view["items"]!.AsArray();
            var rows = new List<BoxRow>();
            var places = new Dictionary<string, double>(); // 駅名 → 線区の中の並び
            JsonNode? gap = null;   // 前の列車とのあいだの休憩の行
            DutyItem? prevItem = null;
            BoxRow? prev = null;
            for (var i = 0; i < items.Count; i++)
            {
                var v = items[i]!;
                var x = duty.Items[i];
                if (x.Kind == "休憩") { gap = v; continue; }
                string? Text(string key) => v[key]?.GetValue<string>();
                string from = Text("from") ?? "", to = Text("to") ?? "";
                var dia = CancelledBase(x.Train) ?? _data.DiaOf(x.Train);
                if (from.Length > 0) places.TryAdd(from, PlaceOf(dia, from));
                if (to.Length > 0) places.TryAdd(to, PlaceOf(dia, to));

                // 手で選んだ間（休憩の行の備考）があればそれ、なければ自動の記号（勤怠管理の「行路を組む」と同じ）
                var mark = prev == null ? null : gap != null ? gap["gap"]?.GetValue<string>() ?? DutyEdit.GapBreak : Text("mark");
                int? wait = null;
                if (prev != null && DiaTime.DaySec(prev.Arr) is { } a && DiaTime.DaySec(Text("dep")) is { } b)
                {
                    var sec = b - a < 0 ? b - a + DiaTime.Day : b - a;
                    if (sec < 20 * 3600) wait = (int)Math.Ceiling(sec / 60.0); // それより長いのは、時間の重なり
                }

                // 入換: 同じ編成をそのまま受け持つ折返しで、時刻表の折返しが「入換」のもの（番線に止めたままの折返しは入れない）
                string? shunt = null;
                if (mark == DutyRoster.MarkKeep && prevItem != null && prevItem.Kind != "便乗" && x.Kind != "便乗" && prev!.To == from
                    && (CancelledBase(prevItem.Train) ?? _data.DiaOf(prevItem.Train)) is { } pd
                    && _data.Turns.TurnOf(pd) is { Kind: "折返", How: "入換", Number: { } n } turn
                    && RailData.NormalizeTrain(n) == x.Train && !_data.StaysOnTrack(pd))
                    shunt = turn.Time;

                var row = new BoxRow(x.Kind, x.Train, Text("type"), from, to, Text("dep"), Text("arr"), v["depIsArr"]?.GetValue<bool>() ?? false,
                    mark, wait, gap?["note"]?.GetValue<string>().Contains("仮眠") ?? false,
                    roster.TakesOver(duty.Id, x), roster.HandsOver(duty.Id, x), shunt, Text("cancel"));
                rows.Add(row);
                prev = row;
                prevItem = x;
                gap = null;
            }

            return new Box(duty.Id, view["handleMinutes"]!.GetValue<int>(), view["start"]?.GetValue<string>(), view["end"]?.GetValue<string>(),
                places.OrderBy(p => p.Value).Select(p => p.Key).ToList(), rows);
        }
    }

    /// <summary>
    /// 駅の、左（館浜の側）から右（赤山町の側）への並びの位置。線区の並びにない駅（車庫など）は、
    /// その列車の時刻表で隣の駅のすぐ横に置く。
    /// </summary>
    private double PlaceOf(DiaTrain? dia, string name)
    {
        var ids = _data.Line.StationIds.ToList();
        var tatehama = ids.FindIndex(x => _data.Line.StationName(x) == DutyDiagram.StartName);
        var akayama = ids.FindIndex(x => _data.Line.StationName(x) == DutyDiagram.EndName);
        var sign = tatehama > akayama ? -1 : 1;
        int IndexOf(string stop) => ids.FindIndex(x => _data.Line.StationName(x) == stop);
        if (IndexOf(name) is >= 0 and var at) return sign * at;
        var stops = dia?.Stops ?? new();
        var k = stops.FindIndex(s => s.Name == name);
        if (k >= 0)
        {
            if (stops[k].StationId is { } sid && ids.IndexOf(sid) is >= 0 and var byId) return sign * byId + 0.5;
            for (var d = 1; d < stops.Count; d++)
            {
                if (k - d >= 0 && IndexOf(stops[k - d].Name) is >= 0 and var before) return sign * before + 0.4;
                if (k + d < stops.Count && IndexOf(stops[k + d].Name) is >= 0 and var after) return sign * after - 0.4;
            }
        }

        return double.MaxValue;
    }
}

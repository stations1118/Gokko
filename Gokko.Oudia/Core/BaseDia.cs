using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gokko.Common;

namespace Gokko.Oudia;

public sealed record BaseStop(string St, string Stop, string? Arr, string? Dep, int? Track);

public sealed class BaseTrain
{
    public string Number = "", Type = "", Label = "", Dest = "", Unyo = "";
    public List<BaseStop> Stops = new();
    /// <summary>終点のあと（折返・併結・引継・滞泊）。</summary>
    public string TurnKind = "", TurnNumber = "", TurnHow = "", TurnVia = "";
    public string? TurnTime;
    /// <summary>途中で列番が変わる列車の、次の列番。</summary>
    public string NextNumber = "";
    public bool Down => TrainNo.IsDown(Number);
    /// <summary>折り返しか、列番の変更で続く列車。</summary>
    public string Successor => NextNumber.Length > 0 ? NextNumber : TurnKind == "折返" ? TurnNumber : "";
    /// <summary>最初に時刻の書かれた駅の時刻（3時始まりの秒）。</summary>
    public int? Start => Stops.Select(s => DayTime.Day(s.Dep ?? s.Arr)).FirstOrDefault(x => x != null);
}

/// <summary>列番の解析（サーバーの RouteEngine.TrainInfo と同じ決まり。Gokko.Tests で突き合わせる）。</summary>
public static class TrainNo
{
    public static string Normalize(string? s) => (s ?? "").Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();

    private static string Body(string n) => Regex.Replace(Regex.Replace(n.Trim(), @"#\d+$", ""), "[XYZ]$", "", RegexOptions.IgnoreCase);

    public static bool HasDigit(string n) => n.Any(char.IsAsciiDigit);

    public static bool IsDown(string n)
    {
        var d = Regex.Match(Body(n), @"\d(?!.*\d)");
        return d.Success && (d.Value[0] - '0') % 2 == 1;
    }

    public static string TypeOf(string n)
    {
        var b = Body(n);
        if (Regex.IsMatch(b, "^(回|臨回|試|連|解)")) return "回送";
        return b.Length == 0 ? "普通" : char.ToUpperInvariant(b[^1]) switch { 'A' => "特急", 'B' => "急行", 'C' => "準急", 'D' => "区急", 'K' => "快急", _ => "普通" };
    }
}

/// <summary>時刻。所定ダイヤの "HH:mm:ss"（24時以降もある）と、OuDiaSecond の HMM・HMMSS。</summary>
public static class DayTime
{
    public const int DaySec = 86400;

    public static int? Sec(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var p = s.Split(':');
        if (p.Length is < 2 or > 3 || p.Any(x => !int.TryParse(x, out _))) return null;
        return ((int.Parse(p[0]) * 60 + int.Parse(p[1])) * 60 + (p.Length > 2 ? int.Parse(p[2]) : 0)) % DaySec;
    }

    /// <summary>3時始まりの1日の秒。</summary>
    public static int? Day(string? s) => Sec(s) is { } v ? Day(v) : null;
    public static int Day(int v) => v < 3 * 3600 ? v + DaySec : v;

    public static string Text(int v) { v = Mod(v); return $"{v / 3600:00}:{v / 60 % 60:00}:{v % 60:00}"; }
    public static string Short(string? t) => t == null ? "" : t.EndsWith(":00") && t.Length == 8 ? t[..5] : t;
    public static int Mod(int v) => (v % DaySec + DaySec) % DaySec;

    public static string ToOudia(int v) { v = Mod(v); return $"{v / 3600}{v / 60 % 60:00}" + (v % 60 == 0 ? "" : $"{v % 60:00}"); }

    /// <summary>OuDiaSecond の時刻を読む。空は null、読めなければ <see cref="FormatException"/>。</summary>
    public static int? FromOudia(string s)
    {
        if (s.Length == 0) return null;
        if (s.Length is < 3 or > 6 || !s.All(char.IsAsciiDigit)) throw new FormatException($"時刻「{s}」を読めません");
        var hm = s.Length <= 4 ? s : s[..^2];
        int h = int.Parse(hm[..^2]), m = int.Parse(hm[^2..]), sec = s.Length <= 4 ? 0 : int.Parse(s[^2..]);
        if (h > 29 || m > 59 || sec > 59) throw new FormatException($"時刻「{s}」を読めません");
        return ((h * 60 + m) * 60 + sec) % DaySec;
    }
}

/// <summary>駅の番線・線の1つ。番号のある番線は No、番号のない本線はどちらも null、引上線などは Line。</summary>
public sealed record StationTrack(string Name, int? No = null, string? Line = null)
{
    public bool IsMain => No == null && Line == null;
    /// <summary>同じ線かを比べるキー（「5番線（引上線）」は5番線）。</summary>
    public string Key => No?.ToString() ?? Line ?? "";

    /// <summary>番線の名前から読む。読めなければ null。</summary>
    public static StationTrack? Of(string name, IEnumerable<StationTrack> known)
    {
        if (known.FirstOrDefault(t => t.Name == name) is { } same) return same;
        var m = Regex.Match(name.Normalize(NormalizationForm.FormKC), @"^(\d+)(番線|番のりば|番|$)");
        return m.Success && m.Groups[1].Length <= 2 ? new StationTrack(name, int.Parse(m.Groups[1].Value)) : null;
    }
}

public sealed class BaseStation
{
    public string Id = "", Name = "";
    public List<StationTrack> Tracks = new();
    /// <summary>向きごとの本線（Tracks の番号）。</summary>
    public int DownMain, UpMain;
    /// <summary>終着の入換: 向き・着いた番線 → 入る線（書いてある順）。</summary>
    public List<(bool Down, int From, string Label)> Outs = new();
    /// <summary>始発の入換: 向き・いる番線か線 → 入る番線。</summary>
    public List<(bool Down, string From, int To)> Shunts = new();

    public static string KeyOf(string label) => Regex.Match(label, @"^(\d+)番線") is { Success: true } m ? m.Groups[1].Value : label;
}

/// <summary>所定ダイヤと駅の番線。サーバーと同じ Timetable.json・LineData.json・TrackRoutes.json から読む。</summary>
public sealed class BaseDia
{
    public string Hash { get; }
    public List<BaseTrain> Trains { get; } = new();
    public Dictionary<string, BaseTrain> ByNumber { get; } = new();
    public List<BaseStation> Stations { get; } = new();
    public Dictionary<string, int> Order { get; } = new();
    /// <summary>種別の並び（種別と種別表記の組。OuDiaSecond の種別は種別表記ごとに分ける）。</summary>
    public List<(string Type, string Label)> Kinds { get; } = new();

    private static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly string[] TypeOrder = ["特急", "快急", "急行", "区急", "準急", "普通", "回送", "試運転"];

    public BaseDia(string timetableJson, string lineJson, string routesJson)
    {
        _source = [timetableJson, lineJson, routesJson];
        Hash = TimetableHash.Of(timetableJson);
        using var table = JsonDocument.Parse(timetableJson.TrimStart('\uFEFF'), JsonOptions);
        using var line = JsonDocument.Parse(lineJson.TrimStart('\uFEFF'), JsonOptions);
        using var routes = JsonDocument.Parse(routesJson.TrimStart('\uFEFF'), JsonOptions);
        ReadTrains(table.RootElement);
        ReadStations(line.RootElement, routes.RootElement);
        Kinds.AddRange(Trains.Select(t => (t.Type, t.Label)).Distinct()
            .OrderBy(k => Array.IndexOf(TypeOrder, k.Type)).ThenBy(k => k.Label, StringComparer.Ordinal));
    }

    // ---- ベースのファイル ----

    private readonly string[] _source;
    /// <summary>.oud2 のコメントで、所定ダイヤのデータの前に付けるマーカー。</summary>
    public const string DataMark = "所定ダイヤのデータ:";
    private const int MaxSource = 32 * 1024 * 1024;

    /// <summary>
    /// 元のデータ（gzip・base64）。.oud2 の列車だけでは運転停車や折り返し方を復元できないので、書き出すファイルに埋め込み、
    /// そのファイルをベースに選べるようにする。
    /// </summary>
    public string Pack()
    {
        using var m = new MemoryStream();
        using (var z = new GZipStream(m, CompressionLevel.SmallestSize)) z.Write(Encoding.UTF8.GetBytes(string.Join('\0', _source)));
        return Convert.ToBase64String(m.ToArray());
    }

    /// <summary>
    /// ベースのファイルを読む。書き出した .oud2 か、Timetable.json（同じフォルダーに LineData.json・TrackRoutes.json があれば、それも使う）。
    /// 使えないファイルは <see cref="FormatException"/>。
    /// </summary>
    public static BaseDia Load(string path)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return FromOud2(Oud2Node.Load(path));
        static string Text(string p) => new FileInfo(p).Length > MaxSource ? throw new FormatException("ファイルが大きすぎます") : File.ReadAllText(p, Encoding.UTF8);
        string Beside(string name) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, name) is var p && File.Exists(p) ? Text(p) : Resource(name);
        return Create(Text(path), Beside("LineData.json"), Beside("TrackRoutes.json"));
    }

    public static BaseDia FromOud2(Oud2Node root)
    {
        const string again = "運転課ダイヤ変換の［所定ダイヤを書き出す］で作ったファイルを選んでください";
        var m = Regex.Match(root.First("Rosen")?.Get("Comment") ?? "", Regex.Escape(DataMark) + "([A-Za-z0-9+/=]+)");
        if (!m.Success) throw new FormatException("このファイルには、ベースに必要なデータがありません。" + again);
        string[] parts;
        try
        {
            using var z = new GZipStream(new MemoryStream(Convert.FromBase64String(m.Groups[1].Value)), CompressionMode.Decompress);
            using var o = new MemoryStream();
            var buf = new byte[81920];
            for (int n; (n = z.Read(buf)) > 0;)
            {
                if (o.Length + n > MaxSource) throw new FormatException("ベースのデータが大きすぎます");
                o.Write(buf, 0, n);
            }
            parts = Encoding.UTF8.GetString(o.ToArray()).Split('\0');
        }
        catch (InvalidDataException) { parts = []; }
        catch (FormatException e) when (e.Message != "ベースのデータが大きすぎます") { parts = []; }
        if (parts.Length != 3) throw new FormatException("ベースのデータが壊れています。" + again);
        var dia = Create(parts[0], parts[1], parts[2]);
        // データは書き出したときのものなので、そのあとに列車を編集したファイルをベースにすると、差分が正しく出ない
        var diff = Converter.Run(root, dia);
        if (diff.Items.Count > 0 || diff.Errors.Count > 0) throw new FormatException("書き出したあとに編集したファイルは、ベースに使えません。" + again);
        return dia;
    }

    private static BaseDia Create(string timetable, string line, string routes)
    {
        try
        {
            var dia = new BaseDia(timetable, line, routes);
            if (dia.Trains.Count == 0) throw new FormatException("所定ダイヤに列車がありません");
            if (dia.Trains.SelectMany(t => t.Stops).FirstOrDefault(s => !dia.Order.ContainsKey(s.St)) is { } lost)
                throw new FormatException($"駅 {lost.St} が駅の一覧（LineData.json）にありません。Timetable.json と同じフォルダーに、同じバージョンの LineData.json を置いてください");
            return dia;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new FormatException("所定ダイヤ（Timetable.json）として読めません", e);
        }
    }

    private static string Str(JsonElement e, string p) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v)
        ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : "" : "";
    private static string? Opt(JsonElement e, string p) => Str(e, p) is { Length: > 0 } s ? s : null;

    private void ReadTrains(JsonElement root)
    {
        foreach (var t in root.GetProperty("trains").EnumerateArray())
        {
            var number = TrainNo.Normalize(Str(t, "number"));
            if (number.Length == 0 || ByNumber.ContainsKey(number)) continue;
            var d = new BaseTrain
            {
                Number = number, Type = Str(t, "type"), Label = Str(t, "label"), Dest = Str(t, "dest"),
                Unyo = Unyo.Normalize(Str(t, "unyo")) ?? Unyo.FromTrain(number) ?? ""
            };
            if (d.Label.Length == 0) d.Label = d.Type;
            if (t.TryGetProperty("turn", out var tn))
            {
                d.TurnKind = Str(tn, "kind"); d.TurnHow = Str(tn, "how"); d.TurnVia = Str(tn, "via"); d.TurnTime = Opt(tn, "time");
                d.TurnNumber = TrainNo.Normalize(Str(tn, "number"));
            }
            if (t.TryGetProperty("next", out var nx)) d.NextNumber = TrainNo.Normalize(Str(nx, "number"));
            foreach (var s in t.GetProperty("stops").EnumerateArray())
                if (Str(s, "st") is { Length: > 0 } st)
                    d.Stops.Add(new BaseStop(st, Str(s, "stop"), Opt(s, "arr"), Opt(s, "dep"), int.TryParse(Str(s, "track"), out var tk) ? tk : null));
            if (d.Stops.Count == 0) continue;
            Trains.Add(d);
            ByNumber[number] = d;
        }
    }

    // 駅の並び: 路線の駅は LineData.json の line の順、その手前（新大路方）は stations の順。所定ダイヤで使う最初の駅から
    private void ReadStations(JsonElement line, JsonElement routes)
    {
        var used = Trains.SelectMany(t => t.Stops).Select(s => s.St).ToHashSet();
        var names = line.GetProperty("stations").EnumerateObject().Select(p => (Id: p.Name, Name: p.Value.GetString() ?? "")).ToList();
        var main = line.GetProperty("line").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
        var ids = names.Select(x => x.Id).TakeWhile(id => !main.Contains(id)).SkipWhile(id => !used.Contains(id)).Concat(main).ToList();
        var byId = names.ToDictionary(x => x.Id, x => x.Name);
        var rules = routes.GetProperty("stations").EnumerateArray().ToDictionary(x => Str(x, "id"));
        foreach (var id in ids)
        {
            var s = new BaseStation { Id = id, Name = byId.GetValueOrDefault(id, id) };
            var uses = Trains.SelectMany(t => t.Stops.Where(x => x.St == id).Select(x => (t.Down, x.Track))).ToList();
            var nos = uses.Where(u => u.Track != null).Select(u => u.Track!.Value).ToHashSet();
            var lines = new List<string>();
            if (rules.TryGetValue(id, out var r))
                foreach (var (key, down) in new[] { ("down", true), ("up", false) })
                {
                    if (!r.TryGetProperty(key, out var d)) continue;
                    foreach (var p in new[] { "arrive", "depart" })
                        if (d.TryGetProperty(p, out var a)) foreach (var x in a.EnumerateArray()) nos.Add(x.GetProperty("track").GetInt32());
                    if (d.TryGetProperty("shuntOut", out var outs))
                        foreach (var o in outs.EnumerateArray())
                        {
                            s.Outs.Add((down, o.GetProperty("from").GetInt32(), Str(o, "label")));
                            lines.Add(Str(o, "label"));
                        }
                    if (d.TryGetProperty("shunt", out var shunts))
                        foreach (var o in shunts.EnumerateArray())
                        {
                            var from = Opt(o, "fromLabel") ?? Str(o, "from") + "番線";
                            s.Shunts.Add((down, BaseStation.KeyOf(from), o.GetProperty("to").GetInt32()));
                            nos.Add(o.GetProperty("to").GetInt32());
                            lines.Add(from);
                        }
                }
            foreach (var l in lines) if (int.TryParse(BaseStation.KeyOf(l), out var n)) nos.Add(n);
            if (nos.Count > 0) nos.UnionWith(Enumerable.Range(1, nos.Where(n => n < 10).DefaultIfEmpty(0).Max()));
            foreach (var n in nos.Order()) s.Tracks.Add(new StationTrack($"{n}番線", n));
            // 番線の書かれていない列車がある駅は、向きごとの本線を置く
            if (nos.Count == 0 || uses.Any(u => u.Track == null)) { s.Tracks.Add(new("下り本線")); s.Tracks.Add(new("上り本線")); }
            foreach (var l in lines.Distinct().Where(l => !int.TryParse(BaseStation.KeyOf(l), out _))) s.Tracks.Add(new StationTrack(l, Line: l));
            int MainOf(bool down)
            {
                var top = uses.Where(u => u.Down == down).GroupBy(u => u.Track).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
                if (top != null) return s.Tracks.FindIndex(t => t.No == top);
                return s.Tracks.FindIndex(t => t.Name == (down ? "下り本線" : "上り本線")) is var k and >= 0 ? k : 0;
            }
            s.DownMain = MainOf(true);
            s.UpMain = MainOf(false);
            Order[id] = Stations.Count;
            Stations.Add(s);
        }
    }

    public BaseStation Station(string id) => Stations[Order[id]];

    /// <summary>所定で、この列車の前の列車（折り返し・列番の変更でこの列車になる列車。切り離した車両なら、切り離す元の列車）。</summary>
    public string? Predecessor(string number)
    {
        _pred ??= Trains.Where(t => t.Successor.Length > 0).GroupBy(t => t.Successor).ToDictionary(g => g.Key, g => g.First().Number);
        return _pred.TryGetValue(number, out var p) ? p : number.StartsWith('解') && ByNumber.ContainsKey(number[1..]) ? number[1..] : null;
    }
    private Dictionary<string, string>? _pred;

    /// <summary>
    /// 前の列車から、着いた駅で続けて走るか。途中で列番が変わる列車には、変わる前の区間も書いてあるものがあり（回952 と 952）、
    /// それは区間が重なるので、OuDiaSecond ではつなげない。
    /// </summary>
    public bool Joins(BaseTrain t) => ByNumber.TryGetValue(t.Successor, out var n) && n.Stops[0].St == t.Stops[^1].St;

    /// <summary>exe に埋め込んだ所定ダイヤ（ベースを選んでいないときに使う）。</summary>
    public static BaseDia Embedded() => new(Resource("Timetable.json"), Resource("LineData.json"), Resource("TrackRoutes.json"));

    private static string Resource(string name)
    {
        using var s = typeof(BaseDia).Assembly.GetManifestResourceStream(name) ?? throw new FormatException($"{name} がありません");
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }
}

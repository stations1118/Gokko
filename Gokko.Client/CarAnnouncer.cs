using System.Net.Http.Json;
using System.Text.Json;
using Gokko.Common;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using TrainCrew;

namespace Gokko.Client;

/// <summary>
/// 車内放送（試作）: 自動ツーマンのとき、ゲームの自動放送で流れない案内を車内放送で流す。
///
/// ・流すのは、次の駅の「発車後（次は）」の自動放送が終わってから AfterSeconds 秒あと
///   （いつ流れるかはサーバーの表 Data/Announce/Timing.csv。基準の駅から何 m・何秒の放送か）
/// ・途中駅: 出口は左側／右側です。（お降りの際は足元にご注意ください。）〇〇です。
///   足元の注意は、決まった駅（AshimotoAlways）は必ず、ほかの駅は半々
/// ・終点: 出口は左側／右側です。お忘れ物の注意。お礼。終点、〇〇です。
///   終点はサーバーが送る駅（列車別設定・運転士の打ち切りがあればその駅、なければ時刻表の最後の停車駅）
/// ・範囲は館浜〜赤山町（Sta にある駅だけ）
/// ・声の部品はサーバーから使うときに読み、16kHz・モノラルにしてつなげる。部品と部品の間は GapSeconds
/// </summary>
public sealed class CarAnnouncer
{
    public const double AfterSeconds = 5;
    public const double GapSeconds = 0.5;

    /// <summary>駅名 → 声の部品の名前（sta_〇〇）。ここにない駅では流さない。</summary>
    public static readonly IReadOnlyDictionary<string, string> Sta = new Dictionary<string, string>
    {
        ["館浜"] = "tatehama", ["駒野"] = "komano", ["河原崎"] = "kawarazaki", ["海岸公園"] = "kaigankoen", ["虹ケ浜"] = "nijigahama",
        ["津崎"] = "tsuzaki", ["浜園"] = "hamazono", ["羽衣橋"] = "hagoromobashi", ["新井川"] = "araigawa", ["新野崎"] = "shinnozaki",
        ["江ノ原"] = "enohara", ["大道寺"] = "daidoji", ["藤江"] = "fujie", ["水越"] = "mizukoshi", ["高見沢"] = "takamizawa",
        ["日野森"] = "hinomori", ["奥峯口"] = "okumineguchi", ["西赤山"] = "nishiakayama", ["赤山町"] = "akayamacho"
    };

    /// <summary>足元の注意を必ず流す駅。ほかの途中駅は半々。</summary>
    public static readonly IReadOnlySet<string> AshimotoAlways = new HashSet<string> { "駒野", "津崎", "浜園", "藤江", "水越", "高見沢" };

    private List<CarAnnounceTiming>? _timing;
    private bool _loading;
    private readonly Dictionary<string, float[]?> _voices = new();
    private readonly HashSet<string> _done = new();
    private string _train = "";
    private (DateTime At, string Station, List<string> Parts)? _pending;

    /// <summary>流す（声をつなげたもの。16kHz・モノラル）。MainForm が放送装置につなぐ。</summary>
    public Func<float[], Task>? Play { get; set; }

    /// <summary>画面・記録に出す言葉。</summary>
    public Action<string>? Message { get; set; }

    /// <summary>いまの様子（「大道寺: あと 12 秒で流します」など）。</summary>
    public string Note { get; private set; } = "";

    /// <summary>乗務を替えた・自動ツーマンを切った。予定を消す。</summary>
    public void Reset()
    {
        _pending = null;
        _done.Clear();
        Note = "";
    }

    /// <summary>100ms ごと。自動ツーマンで、人の車掌が乗っていないときだけ呼ぶ。</summary>
    public void Step(string train, TrainState raw, float speed, CarAnnounceInfo? info, Func<string, string?> sideOf)
    {
        if (_timing == null) { _ = LoadTimingAsync(); return; }
        if (train != _train) { _train = train; Reset(); }

        if (_pending is { } p)
        {
            var left = (p.At - DateTime.Now).TotalSeconds;
            Note = $"{p.Station}: あと {Math.Max(0, left):0} 秒で流します";
            if (left <= 0)
            {
                _pending = null;
                Note = "";
                _ = PlayPartsAsync(p.Station, p.Parts);
            }
            return;
        }
        if (info == null || speed < 1) return;

        var list = raw.stationList;
        if (list == null || list.Count == 0) return;
        var next = raw.nextStaName ?? "";
        if (!Sta.ContainsKey(next)) return;
        var i = list.FindIndex(x => x.Name == next && x.stopType != StopType.Passing);
        if (i <= 0) return;
        var key = train + "|" + next;
        if (_done.Contains(key)) return;

        var j = list.FindLastIndex(i - 1, x => x.stopType != StopType.Passing);
        if (j < 0) return;
        var firstIdx = list.FindIndex(x => x.stopType != StopType.Passing);
        var row = Pick(next, info.Up, info.Type, list[j].Name ?? "", j == firstIdx);
        if (row == null) return;
        var baseIdx = row.Base.StartsWith("始発") ? firstIdx : list.FindIndex(x => x.Name == row.Base);
        if (baseIdx < 0) baseIdx = j;
        var traveled = Math.Abs(raw.TotalLength - list[baseIdx].TotalLength);
        if (traveled < row.Distance) return;

        _done.Add(key);
        var parts = Build(next, next == info.Terminal, sideOf(next));
        _pending = (DateTime.Now.AddSeconds(row.Length + AfterSeconds), next, parts);
    }

    /// <summary>流す部品（声の名前）の並び。</summary>
    public static List<string> Build(string station, bool terminal, string? side)
    {
        var parts = new List<string>();
        if (side == "Left") parts.Add("exit_left");
        else if (side == "Right") parts.Add("exit_right");
        if (terminal) parts.AddRange(["wasuremono", "thanks", "shuten"]);
        else if (AshimotoAlways.Contains(station) || Random.Shared.Next(2) == 0) parts.Add("ashimoto");
        if (Sta.TryGetValue(station, out var sta)) parts.Add("sta_" + sta);
        return parts;
    }

    /// <summary>
    /// 次の駅の「次は」の放送の行。種別が合う行から、始発の区間なら始発の行、そうでなければ前の停車駅を基準にした行。
    /// 長さが揃わない行（同じ駅・種別でも長さが違う）は、真ん中の長さの行。
    /// </summary>
    private CarAnnounceTiming? Pick(string station, bool up, string type, string prevStop, bool firstLeg)
    {
        var rows = _timing!.Where(r => r.Station == station && r.Up == up).ToList();
        var typed = rows.Where(r => r.Type == type).ToList();
        if (typed.Count > 0) rows = typed;
        var start = rows.Where(r => r.Base.StartsWith("始発")).ToList();
        var prev = rows.Where(r => r.Base == prevStop).ToList();
        var pick = firstLeg && start.Count > 0 ? start : prev.Count > 0 ? prev : rows.Where(r => !r.Base.StartsWith("始発")).ToList();
        if (pick.Count == 0) pick = rows;
        if (pick.Count == 0) return null;
        var sorted = pick.OrderBy(r => r.Length).ToList();
        return sorted[sorted.Count / 2];
    }

    private async Task LoadTimingAsync()
    {
        if (_loading) return;
        _loading = true;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            _timing = await http.GetFromJsonAsync<List<CarAnnounceTiming>>(Url("timing"), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        }
        catch
        {
            await Task.Delay(30000); // 読めなければ、しばらくしてから読み直す
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task PlayPartsAsync(string station, List<string> parts)
    {
        var rate = TrainRadioFormat.SampleRate;
        var all = new List<float>();
        var missing = new List<string>();
        foreach (var name in parts)
        {
            var v = await VoiceAsync(name);
            if (v == null) { missing.Add(name); continue; }
            if (all.Count > 0) all.AddRange(new float[(int)(rate * GapSeconds)]);
            all.AddRange(v);
        }
        if (missing.Count > 0) Message?.Invoke($"車内放送: ない部品を飛ばしました（{string.Join(", ", missing)}）");
        if (all.Count == 0 || Play == null) return;
        Message?.Invoke($"車内放送: {station}");
        await Play(all.ToArray());
    }

    /// <summary>声の部品（16kHz・モノラル）。サーバーにない部品は null（読み直さない）。</summary>
    private async Task<float[]?> VoiceAsync(string name)
    {
        if (_voices.TryGetValue(name, out var cached)) return cached;
        float[]? samples = null;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var res = await http.GetAsync(Url("voice/" + name));
            if (res.IsSuccessStatusCode)
            {
                var bytes = await res.Content.ReadAsByteArrayAsync();
                samples = Decode(bytes);
            }
            _voices[name] = samples;
        }
        catch
        {
            // つながらなければ、次に流すときに読み直す
        }
        return samples;
    }

    /// <summary>wav を 16kHz・モノラルの float にする。</summary>
    private static float[] Decode(byte[] wav)
    {
        using var ms = new MemoryStream(wav);
        using var reader = new WaveFileReader(ms);
        ISampleProvider p = reader.ToSampleProvider();
        if (p.WaveFormat.Channels == 2) p = new StereoToMonoSampleProvider(p) { LeftVolume = .5f, RightVolume = .5f };
        if (p.WaveFormat.SampleRate != TrainRadioFormat.SampleRate) p = new WdlResamplingSampleProvider(p, TrainRadioFormat.SampleRate);
        var result = new List<float>();
        var buf = new float[4096];
        int n;
        while ((n = p.Read(buf, 0, buf.Length)) > 0) result.AddRange(buf.AsSpan(0, n).ToArray());
        return result.ToArray();
    }

    private static string Url(string path) => ServerAddress.Current.TrimEnd('/') + "/api/car-announce/" + path;
}

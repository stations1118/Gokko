using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gokko.Server.Services;

/// <summary>
/// 催物用の臨時列車（運転課の画面 untenka.html で作り、司令用管理画面で適用する）。Data/TempTrains.json に保存する。
///
/// ・グループ（例「野球臨」）に、運行番号ごとの列車（列番・種別・行先・駅ごとの停車/通過・着・発・番線）をまとめる
/// ・状態: 下書き → 申請中 → 承認（差戻しは理由を付けて下書きと同じく直せる）。申請は誰でも、承認は運転課課長代理だけ
/// ・承認したグループを司令用管理画面で適用すると、所定のダイヤに重ねる（<see cref="RailData.SetExtraTrains"/>）。
///   所定のダイヤ（Timetable.json）は変えない。取消で外す（走っている自動運転の列車も消す）
/// ・同じ運行番号の中で、ある列車の終点から次の列車が出るなら、折返でつなぐ（自動運転の列車がそのまま続けて走る）
/// ・適用中かどうかも保存し、サーバーを起動したときに重ね直す
/// </summary>
public sealed class TempTrains
{
    public const string FileName = "TempTrains.json";

    public const string Draft = "下書き";
    public const string Pending = "申請中";
    public const string Approved = "承認";
    public const string Rejected = "差戻し";
    public const string FerryPurpose = "検査の回送";

    /// <summary>種別 → 列番の末尾の文字（RouteEngine の列番の読み方と同じ）。普通は文字なし、回送は頭に「回」。</summary>
    public static readonly (string Type, string Suffix)[] Types =
        [("特急", "A"), ("快急", "K"), ("急行", "B"), ("区急", "D"), ("準急", "C"), ("普通", ""), ("回送", "")];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _lock = new();
    private readonly string _path;
    private readonly RailData _rail;
    private readonly ILogger<TempTrains>? _log;
    private List<Group> _groups = new();
    private int _seq;
    private long _version;

    /// <summary>グループの内容の版。変更のたびに増える。</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>所定の列車の発車の時刻（BaseStart）と、運行番号ごとの所定の列車。所定のダイヤは読み込んだあと変わらないので、1回だけ作る。</summary>
    private readonly Lazy<(Dictionary<string, double?> Starts, ILookup<string, DiaTrain> ByUnyo)> _base;

    public sealed class FileShape
    {
        public int Seq { get; set; }
        public List<Group> Groups { get; set; } = new();
    }

    public sealed class Group
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Status { get; set; } = Draft;
        public string Owner { get; set; } = "";
        public string OwnerName { get; set; } = "";
        /// <summary>用途（空はふつうの臨時列車。「検査の回送」は、承認すると司令の適用なしでダイヤに重ね、車両部が編成を充てた運行だけ走る）。</summary>
        public string Purpose { get; set; } = "";
        /// <summary>差戻しの理由・承認のひとこと。</summary>
        public string Comment { get; set; } = "";
        public string ApprovedBy { get; set; } = "";
        public DateTime UpdatedUtc { get; set; }
        /// <summary>司令用管理画面で適用しているか。</summary>
        public bool Applied { get; set; }
        /// <summary>司令用管理画面で「走らせない」にした運行番号（適用しても、この運行番号の列車は出さない）。</summary>
        public List<string> OffUnyo { get; set; } = new();
        /// <summary>
        /// 終夜運転（終電から始発までの間に走らせる）。1日は3時〜翌3時の1周で、3時をまたぐつなぎ（2:50 着 → 3:10 発）は翌朝のこととして扱う。
        /// 2日・3日続けて走らせるときは、同じ1周をくり返す。前運用に留置になる所定の列車、後運用に翌朝の所定の列車（始発）を選べる。
        /// </summary>
        public bool Overnight { get; set; }
        public List<TrainSpec> Trains { get; set; } = new();

        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsFerry => Purpose == FerryPurpose;

        /// <summary>走らせる列車（走らせないにした運行番号の列車を除く）。</summary>
        public IEnumerable<TrainSpec> Running() => Trains.Where(t => !OffUnyo.Contains(t.Unyo));
    }

    public sealed class TrainSpec
    {
        /// <summary>運行番号（"24"・"24S"）。前の形の数字も読む。</summary>
        [System.Text.Json.Serialization.JsonConverter(typeof(UnyoJsonConverter))]
        public string Unyo { get; set; } = "";
        public string Number { get; set; } = "";
        public string Type { get; set; } = "";
        /// <summary>種別表記（出発信号機の列選に出す。C特1・急行 など）。空なら種別。</summary>
        public string Label { get; set; } = "";
        public string Dest { get; set; } = "";
        public List<StopSpec> Stops { get; set; } = new();

        /// <summary>
        /// 終点のあと。空は自動（同じ運行番号で、終点から次に出る列車へそのまま折り返す）、「なし」は折り返さない、
        /// 「発」はそのまま（着いた番線から）TurnNext として出る、「入換」は TurnVia の線へ入換してから TurnNext として出る、
        /// 「種別変更」は向きを変えずに、着いた番線から列番・種別を変えて TurnNext として続けて走る（時刻表の途中駅で列番が変わる列車と同じ）。
        /// </summary>
        public string TurnHow { get; set; } = "";
        /// <summary>後運用の列番（同じグループの列車。増結車の連結する相手は所定の列車でもよい）。</summary>
        public string TurnNext { get; set; } = "";
        /// <summary>入換の時刻（入換のときだけ。空なら後運用の発車の2分前）。</summary>
        public string? TurnTime { get; set; }
        /// <summary>入換で入る線（TrackRoutes.json の shuntOut の名前。空なら着いた番線からの最初のもの）。</summary>
        public string TurnVia { get; set; } = "";
        /// <summary>両数（0 なら運行番号ごとの既定。自動運転の列車の長さ・連結の位置に使う）。</summary>
        public int Cars { get; set; }
        /// <summary>
        /// 前運用: 留置になる所定の列車（滞泊など、終点のあとがない列車）の列番。空ならなし。
        /// その列車が発駅の同じ番線に着いたあと、そのままこの列車として出る（所定の列車の「終点のあと」を、この列車への折返にする）。
        /// </summary>
        public string From { get; set; } = "";
        /// <summary>
        /// 所定の列車の変更（時変・着発線変更・停車／通過）。列番は所定の列車の列番で、駅の並びは所定のまま（路線の駅）。
        /// 適用している間だけ、その所定の列車の時刻・番線・停車を差し替える。種別・運行番号・終点のあと（後運用）は所定のまま
        /// </summary>
        public bool Base { get; set; }

        /// <summary>
        /// 所定の列車の運休（空なら運休ではない）。列番は所定の列車の列番。全（全区間）・先（CancelAt の駅から先を運休＝そこで打ち切り）・
        /// まで（CancelAt の駅まで運休＝そこから走る）。全区間と打ち切りは、運行番号でつながる後の列車も全部運休にする（<see cref="CancelPlan"/>）
        /// </summary>
        public string Cancel { get; set; } = "";
        /// <summary>打ち切り・途中始発の駅（駅 ID）。差し替え（差替）なら、差し替える駅（運休の列車の発駅なら、全区間を差し替える）。</summary>
        public string CancelAt { get; set; } = "";
        /// <summary>
        /// 差し替え（Cancel が「差替」）: 運休の列車に車両を回す列車（所定の列車か、このグループの臨時列車）。
        /// その列車は差し替える駅で終わる（途中の駅なら、そこで自動で打ち切る）。もとの後運用は運休になる
        /// </summary>
        public string SwapFrom { get; set; } = "";

        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsCancel => Cancel.Length > 0;
    }

    /// <summary>1駅。Stop は「停」か「通」。所定の列車の変更では、所定で運転停車の駅だけ「運停」もある。時刻は "HH:mm:ss"（"HH:mm" でもよい）。Track は番線。</summary>
    public sealed class StopSpec
    {
        public string St { get; set; } = "";
        public string Stop { get; set; } = "通";
        public string? Arr { get; set; }
        public string? Dep { get; set; }
        public int? Track { get; set; }
    }

    /// <summary>ダイヤ（窓口が運休の一覧を作るのに使う）。</summary>
    public RailData Rail => _rail;

    /// <summary>
    /// 司令用管理画面で変えた番線（列番, 駅 ID → 番線。変えていなければ null）。前運用の列車が着く番線を確かめるのに使う（Program.cs でつなぐ）
    /// </summary>
    public Func<string, string, int?>? TrackOverride { get; set; }

    /// <summary>
    /// 前運用にした所定の列車が、駅 stationId（終点か打ち切りの駅）に着く番線: 司令用管理画面で変えた番線 → このグループで変えた番線（所定の列車の変更）
    /// → ほかの適用中のグループで変えた番線（重ねたダイヤ）→ 所定の番線。
    /// </summary>
    private int? FromArrivalTrack(string from, string stationId, List<TrainSpec> trains, DiaStop baseStop)
    {
        if (TrackOverride?.Invoke(from, stationId) is { } tk) return tk;
        if (trains.FirstOrDefault(x => x.Base && x.Number == from) is { Stops.Count: > 0 } bc && bc.Stops.LastOrDefault(s => s.St == stationId)?.Track is { } bt) return bt;
        if (_rail.Dia.TryGetValue(from, out var cd) && cd.Stops.LastOrDefault(s => s.StationId == stationId)?.Track is { } dt) return dt;
        return baseStop.Track;
    }

    /// <summary>
    /// 前運用が「打ち切りにした列車」か: このグループで、列車 t の発駅から先を運休（打ち切り）にした所定の列車を、t の前運用にしているなら、その運休の行。
    /// 打ち切った列車は、打ち切りの駅に着いたあと、そのまま t として出る。
    /// </summary>
    private static TrainSpec? CutFromOf(TrainSpec t, IEnumerable<TrainSpec> trains) =>
        t.From.Length == 0 || t.Base || t.IsCancel || t.Stops.Count == 0 ? null
            : trains.FirstOrDefault(x => x.Cancel == CancelInfo.After && x.Number == t.From && x.CancelAt == t.Stops[0].St);

    public TempTrains(string dataDir, RailData rail, ILogger<TempTrains>? log = null)
    {
        _path = Path.Combine(dataDir, FileName);
        _rail = rail;
        _log = log;
        _base = new(() => (
            rail.BaseDia.ToDictionary(kv => kv.Key, kv => kv.Value.Stops.Select(s => DaySec(s.Dep ?? s.Arr)).FirstOrDefault(x => x != null)),
            rail.BaseDia.Values.Where(d => d.Unyo != null).ToLookup(d => d.Unyo!)));
        try
        {
            if (File.Exists(_path) && JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path), Json) is { } f)
            {
                _groups = f.Groups;
                _seq = Math.Max(f.Seq, _groups.Count);
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} を読めませんでした", FileName);
        }

        lock (_lock)
        {
            // 起動したとき: 適用していたグループを重ね直す（承認でなくなっていたものは外す）
            foreach (var g in _groups.Where(g => g.Applied && g.Status != Approved)) g.Applied = false;
            if (_groups.Any(g => g.Applied || g.IsFerry && g.Status == Approved))
            {
                var msg = ApplyLayer();
                if (msg != null) _log?.LogWarning("臨時列車: {Message}", msg);
            }
        }
    }

    /// <summary>適用・取消で、ダイヤから外した列番（走っている自動運転の列車を消すため）。</summary>
    public event Action<IReadOnlyCollection<string>>? Removed;

    /// <summary>
    /// 運休を入れた・外した（適用・取消）。on・グループの名前・列番 → 運休の中身（運行番号でつながって運休になった列車も）。運転整理の記録が受ける。
    /// </summary>
    public event Action<bool, string, IReadOnlyDictionary<string, CancelInfo>>? CancelsChanged;

    /// <summary>保存する（_lock の中で）。書けなければ理由を返す（呼ぶ側は変更を戻して、その理由を画面へ返す）。</summary>
    private string? Save()
    {
        Interlocked.Increment(ref _version); // 書けずに変更を戻すときも、同じ _lock の中なので、戻す前の内容は読まれない
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new FileShape { Seq = _seq, Groups = _groups }, Json));
            File.Move(tmp, _path, overwrite: true);
            return null;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} に保存できませんでした", FileName);
            return $"{FileName} に保存できなかったので、変更を取りやめました（{ex.Message}）";
        }
    }

    /// <summary>保存し、書けなければ before（変更の前に写したもの）に戻して理由を返す（_lock の中で。ダイヤに重ねていない変更だけ）。</summary>
    private string? SaveOrUndo(List<Group> before, int seqBefore)
    {
        if (Save() is not { } err) return null;
        _groups = before;
        _seq = seqBefore;
        return err;
    }

    // =========================================================================================
    // 一覧・編集（運転課の画面）
    // =========================================================================================

    public List<Group> Groups()
    {
        lock (_lock) return _groups.Select(Clone).ToList();
    }

    /// <summary>司令用管理画面に出すグループ（承認したものと適用中のもの）。</summary>
    public List<Group> ApprovedGroups()
    {
        lock (_lock) return _groups.Where(g => !g.IsFerry && (g.Status == Approved || g.Applied)).Select(Clone).ToList();
    }

    public Group? Get(string? id)
    {
        lock (_lock) return _groups.FirstOrDefault(g => g.Id == id) is { } g ? Clone(g) : null;
    }

    private static Group Clone(Group g) => JsonSerializer.Deserialize<Group>(JsonSerializer.Serialize(g, Json), Json)!;

    /// <summary>1つのグループの列車の上限。</summary>
    public const int MaxTrains = 200;

    /// <summary>送られてきた列車が多すぎる・文字が長すぎるなら、その理由（チェックの前に拒否する。ファイルから読み込んだグループもあるため）。</summary>
    public static string? TooBig(List<TrainSpec>? trains)
    {
        if (trains == null) return null;
        if (trains.Count > MaxTrains) return $"1つのグループの列車は{MaxTrains}本までにしてください";
        foreach (var t in trains)
            if (new[] { t.Unyo, t.Number, t.Type, t.Label, t.Dest, t.TurnHow, t.TurnNext, t.TurnTime, t.TurnVia, t.From, t.Cancel, t.CancelAt, t.SwapFrom }
                .Concat(t.Stops.SelectMany(s => new[] { s.St, s.Stop, s.Arr, s.Dep })).Any(x => x?.Length > 40))
                return "列番・行先などの文字が長すぎます（40文字まで）";
        return null;
    }

    private static bool Editable(Group g) => g.Status is Draft or Rejected;

    /// <summary>グループを作る・直す（下書き・差戻しのものだけ、作った人が）。うまくいけば (id, 注意) を返す。</summary>
    public (string? Id, string? Error, List<string> Warnings) Save(string? id, string name, List<TrainSpec> trains, string user, string userName, bool overnight = false, string purpose = "")
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) return (null, "グループの名前を入れてください", new());
        if (name.Length > 30) return (null, "グループの名前は30文字までにしてください", new());
        if (TooBig(trains) is { } big) return (null, big, new());
        trains = Normalize(trains ?? new());
        var (errors, warnings) = Check(trains, id, overnight);
        purpose = purpose == FerryPurpose ? FerryPurpose : "";
        if (purpose == FerryPurpose) CheckFerry(trains, errors, warnings);
        if (errors.Count > 0) return (null, string.Join("\n", errors), warnings);
        lock (_lock)
        {
            var before = _groups.Select(Clone).ToList();
            var seqBefore = _seq;
            Group g;
            if (string.IsNullOrEmpty(id))
            {
                g = new Group { Id = $"g{++_seq}", Owner = user, OwnerName = userName };
                _groups.Add(g);
            }
            else
            {
                g = _groups.FirstOrDefault(x => x.Id == id)!;
                if (g == null) return (null, "そのグループはありません", warnings);
                if (g.Owner != user) return (null, "作った人だけが直せます", warnings);
                if (!Editable(g)) return (null, $"{g.Status}のグループは直せません（取り下げて下書きに戻してください）", warnings);
            }
            g.Name = name;
            g.Overnight = overnight;
            g.Purpose = purpose;
            g.Trains = trains;
            g.UpdatedUtc = DateTime.UtcNow;
            if (SaveOrUndo(before, seqBefore) is { } saveErr) return (null, saveErr, warnings);
            return (g.Id, null, warnings);
        }
    }

    /// <summary>
    /// 状態を変える。action: submit（申請。作った人）・withdraw（取り下げて下書きへ。作った人か課長代理。適用中は不可）・
    /// approve / reject（課長代理。申請中のものだけ）・delete（作った人。適用中・承認は不可）。
    /// </summary>
    public string? Act(string? id, string action, string user, bool approver, string? comment)
    {
        lock (_lock)
        {
            var g = _groups.FirstOrDefault(x => x.Id == id);
            if (g == null) return "そのグループはありません";
            // 適用中のグループは、状態を変えられない（取り下げ・削除は断る）ので、戻すときにダイヤを重ね直さなくてよい
            var before = _groups.Select(Clone).ToList();
            var seqBefore = _seq;
            var mine = g.Owner == user;
            switch (action)
            {
                case "submit":
                    if (!mine) return "作った人だけが申請できます";
                    if (!Editable(g)) return $"{g.Status}のグループは申請できません";
                    if (g.Trains.Count == 0) return "列車がありません";
                    var (errors, _) = Check(g.Trains, g.Id, g.Overnight);
                    if (errors.Count > 0) return string.Join("\n", errors);
                    g.Status = Pending;
                    g.Comment = "";
                    break;
                case "withdraw":
                    if (!mine && !approver) return "作った人か運転課課長代理だけが取り下げられます";
                    if (g.Applied) return "適用中です。先に司令用管理画面で取り消してください";
                    if (g.IsFerry && g.Running().Any(t => _rail.FerriesOn.Contains(t.Unyo)))
                        return "編成を充てた回送があります。先に司令用管理画面で運休にしてください";
                    if (g.Status is not (Pending or Approved)) return "申請中・承認のグループだけ取り下げられます";
                    g.Status = Draft;
                    g.ApprovedBy = "";
                    if (g.IsFerry) return SaveAndLayer(g, before, seqBefore);
                    break;
                case "approve":
                    if (!approver) return "運転課課長代理だけが承認できます";
                    if (g.Status != Pending) return "申請中のグループだけ承認できます";
                    var (errs, _) = Check(g.Trains, g.Id, g.Overnight);
                    if (errs.Count > 0) return string.Join("\n", errs);
                    g.Status = Approved;
                    g.ApprovedBy = user;
                    g.Comment = (comment ?? "").Trim();
                    if (g.IsFerry) return SaveAndLayer(g, before, seqBefore);
                    break;
                case "reject":
                    if (!approver) return "運転課課長代理だけが差し戻せます";
                    if (g.Status != Pending) return "申請中のグループだけ差し戻せます";
                    g.Status = Rejected;
                    g.Comment = (comment ?? "").Trim();
                    break;
                case "delete":
                    if (!mine && !approver) return "作った人か運転課課長代理だけが消せます";
                    if (g.Applied || g.Status == Approved) return "承認したグループは消せません（取り下げてから消してください）";
                    _groups.Remove(g);
                    return SaveOrUndo(before, seqBefore);
                default:
                    return "その操作はありません";
            }
            g.UpdatedUtc = DateTime.UtcNow;
            return SaveOrUndo(before, seqBefore);
        }
    }

    // 検査の回送の承認・取り下げ: ダイヤに重ね直してから保存する（_lock の中で）
    private string? SaveAndLayer(Group g, List<Group> before, int seqBefore)
    {
        g.UpdatedUtc = DateTime.UtcNow;
        var error = ApplyLayer() ?? Save();
        if (error == null) return null;
        _groups = before;
        _seq = seqBefore;
        ApplyLayer();
        return error;
    }

    // 検査の回送の確かめ: 所定の運行番号は使えない。回送の向きにならない運行は注意
    public void CheckFerry(List<TrainSpec> trains, List<string> errors, List<string> warnings)
    {
        var used = _rail.BaseDia.Values.Select(d => d.Unyo).OfType<string>().ToHashSet();
        foreach (var g in trains.GroupBy(t => t.Unyo))
        {
            if (used.Contains(g.Key)) errors.Add($"運行{g.Key}: 所定の運行番号は、検査の回送に使えません");
            var run = g.Where(t => t.Stops.Count > 0).OrderBy(t => DaySec(t.Stops[0].Dep ?? t.Stops[0].Arr) ?? 0).ToList();
            if (run.Count == 0) continue;
            if (RailData.FerryDirection(StopName(run[0].Stops[0]), StopName(run[^1].Stops[^1])) == null)
                warnings.Add($"運行{g.Key}: {RailData.FerryDepotStop}と新大路か大路を結ぶ運行ではないので、検査の回送に使えません");
        }
    }

    // =========================================================================================
    // 適用・取消（司令用管理画面）
    // =========================================================================================

    /// <summary>グループを適用する（on）・取り消す。うまくいかなければ理由を返す。</summary>
    public string? Apply(string? id, bool on)
    {
        List<string> removed;
        Dictionary<string, CancelInfo> cancels;
        string name;
        lock (_lock)
        {
            var g = _groups.FirstOrDefault(x => x.Id == id);
            if (g == null) return "そのグループはありません";
            if (g.IsFerry) return "検査の回送は、適用しなくても車両部が使えます";
            if (on && g.Status != Approved) return "承認されたグループだけ適用できます";
            if (g.Applied == on) return null;
            if (on)
            {
                // ほかの適用中のグループ・所定のダイヤと列番がかぶらないか
                var used = _groups.Where(x => x.Applied).SelectMany(x => x.Running()).Where(t => !t.IsCancel).Select(t => t.Number).ToHashSet();
                var dup = g.Running().Where(t => !t.Base && !t.IsCancel).Select(t => t.Number).Where(n => used.Contains(n) || _rail.BaseDia.ContainsKey(n)).ToList();
                if (dup.Count > 0) return $"列番がほかの列車とかぶっています: {string.Join("、", dup)}";
            }
            g.Applied = on;
            cancels = CancelPlan(g.Trains, g.Name);
            // 適用: 全区間の運休・途中始発の列車は、走っていれば消す（途中始発の列車は、また出せるように出した印も外れる）。
            // 取消: 臨時列車を消す。所定の列車の変更・運休は、元に戻るだけ（走っている列車は消さない）
            removed = on ? cancels.Where(c => c.Value.Kind != CancelInfo.After).Select(c => c.Key).ToList()
                : g.Trains.Where(t => !t.Base && !t.IsCancel).Select(t => t.Number).ToList();
            var msg = ApplyLayer() ?? (on ? AssignedFerryClash() : null);
            if (msg != null) { g.Applied = !on; ApplyLayer(); return msg; }
            // 保存できなければ適用・取消を戻す（再起動すると保存の中身に戻るので、画面と食い違わないように）
            if (Save() is { } saveErr) { g.Applied = !on; ApplyLayer(); return saveErr; }
            name = g.Name;
        }
        if (removed.Count > 0) Removed?.Invoke(removed);
        if (cancels.Count > 0) CancelsChanged?.Invoke(on, name, cancels);
        return null;
    }

    /// <summary>
    /// グループの運行番号ごとに、走らせるか（on）・走らせないかを決める（適用の前でも後でもよい）。
    /// 適用中なら、すぐダイヤに重ね直す（走らせないにした運行番号の、走っている自動運転の列車は消す）。うまくいかなければ理由を返す。
    /// </summary>
    public string? SetUnyo(string? id, string? unyo, bool on)
    {
        List<string> removed;
        lock (_lock)
        {
            var g = _groups.FirstOrDefault(x => x.Id == id);
            if (g == null) return "そのグループはありません";
            var u = (unyo ?? "").Trim();
            if (!g.Trains.Any(t => t.Unyo == u)) return $"このグループに運行番号 {u} の列車はありません";
            if (g.OffUnyo.Contains(u) != on) return null;
            if (on && g.Applied)
            {
                var used = _groups.Where(x => x.Applied).SelectMany(x => x.Running()).Select(t => t.Number).ToHashSet();
                var dup = g.Trains.Where(t => t.Unyo == u && !t.Base).Select(t => t.Number).Where(n => used.Contains(n) || _rail.BaseDia.ContainsKey(n)).ToList();
                if (dup.Count > 0) return $"列番がほかの列車とかぶっています: {string.Join("、", dup)}";
            }
            if (on) g.OffUnyo.Remove(u); else g.OffUnyo.Add(u);
            removed = !on && g.Applied ? g.Trains.Where(t => t.Unyo == u && !t.Base).Select(t => t.Number).ToList() : new();
            if (g.Applied && (ApplyLayer() ?? (on ? AssignedFerryClash() : null)) is { } msg)
            {
                if (on) g.OffUnyo.Add(u); else g.OffUnyo.Remove(u);
                ApplyLayer();
                return msg;
            }
            if (Save() is { } saveErr)
            {
                if (on) g.OffUnyo.Add(u); else g.OffUnyo.Remove(u);
                if (g.Applied) ApplyLayer();
                return saveErr;
            }
        }
        if (removed.Count > 0) Removed?.Invoke(removed);
        return null;
    }

    // 重ねたことで、編成を充てた回送が走れなくなるなら、その理由（_lock の中）
    private string? AssignedFerryClash() => _rail.Ferries.FirstOrDefault(f => f.Blocked.Length > 0 && _rail.FerriesOn.Contains(f.Unyo)) is { } f
        ? $"回送の運行{f.Unyo} に編成を充てています（{f.Blocked}）。先に回送を運休にしてください" : null;

    // 検査の回送を重ねる（_lock の中）。適用中の臨時列車・ほかの回送と、列番・運行番号・車庫の番線と時刻が重なる運行は、重ねずに理由を付ける
    private List<RailData.Ferry> LayerFerries(List<DiaTrain> extra)
    {
        var ferries = new List<RailData.Ferry>();
        var others = _groups.Where(g => g.Applied && !g.IsFerry).SelectMany(g => g.Running().Where(t => !t.IsCancel).Select(t => (Group: g.Name, t.Number, t.Unyo, t.Base))).ToList();
        var depot = extra.SelectMany(d => DepotTimes(d).Select(x => (d.Number, x.Track, x.At))).ToList();
        foreach (var g in _groups.Where(g => g.IsFerry && g.Status == Approved))
            foreach (var u in g.Running().Where(t => !t.Base && !t.IsCancel).GroupBy(t => t.Unyo))
            {
                var (built, _) = Build(u.ToList(), g.Overnight);
                var run = built.Where(d => d.Stops.Count > 0).OrderBy(d => DaySec(d.Stops[0].Dep ?? d.Stops[0].Arr) ?? 0).ToList();
                if (run.Count == 0) continue;
                if (RailData.FerryDirection(run[0].Stops[0].Name, run[^1].Stops[^1].Name) is not { } outbound) continue;
                var numbers = run.Select(d => d.Number).ToList();
                var blocked = others.FirstOrDefault(o => !o.Base && numbers.Contains(o.Number)) is { Group: { } n } ? $"臨時列車「{n}」と列番が重なります"
                    : others.FirstOrDefault(o => o.Unyo == u.Key) is { Group: { } m } ? $"臨時列車「{m}」と運行番号が重なります"
                    : ferries.Any(f => f.Unyo == u.Key || f.Numbers.Intersect(numbers).Any()) ? "ほかの回送と列番か運行番号が重なります"
                    : numbers.Any(_rail.BaseDia.ContainsKey) ? "所定の時刻表と列番が重なります"
                    : run.SelectMany(DepotTimes).SelectMany(x => depot.Where(o => o.Track == x.Track && (o.At - x.At).Duration() <= RailData.DepotGap)).Select(o => o.Number).FirstOrDefault() is { } c ? $"{RailData.FerryDepotStop}で {c} と重なります"
                    : "";
                if (blocked.Length == 0) extra.AddRange(built);
                ferries.Add(new RailData.Ferry(u.Key, outbound, TimeSpan.TryParse(run[0].Stops[0].Dep ?? run[0].Stops[0].Arr, out var dep) ? dep : TimeSpan.Zero, numbers, blocked));
            }
        return ferries;
    }

    private static IEnumerable<(int Track, TimeSpan At)> DepotTimes(DiaTrain d) => d.Stops.Where(s => s.Name == RailData.FerryDepotStop && s.Track != null)
        .Select(s => (s.Track!.Value, TimeSpan.TryParse(s.Dep ?? s.Arr, out var t) ? t : TimeSpan.Zero));

    /// <summary>適用中のグループの列車を、所定のダイヤに重ねる（_lock の中）。うまくいかなければ理由を返す。走らせないにした運行番号の列車は除く。</summary>
    private string? ApplyLayer()
    {
        var extra = new List<DiaTrain>();
        var replace = new List<DiaTrain>();
        var swapped = new List<DiaTrain>();
        var cancels = new Dictionary<string, CancelInfo>();
        foreach (var g in _groups.Where(g => g.Applied && !g.IsFerry))
        {
            var (e, r) = Build(g.Running().ToList(), g.Overnight);
            var errs = new List<string>();
            var plan = CancelPlan(g.Trains, g.Name, errs);
            if (errs.Count > 0) return $"グループ「{g.Name}」の差し替え: {errs[0]}";
            var own = r.Count;
            AddSwapLinks(g.Trains, plan, e, r);
            extra.AddRange(e);
            replace.AddRange(r.Take(own));
            swapped.AddRange(r.Skip(own));
            foreach (var (n, c) in plan) PutCancel(cancels, n, c);
        }
        // 運休にした列車を、ほかの適用中のグループで変えていないか・臨時列車でつないでいないか（差し替えのつなぎは除く）
        bool Gone(string n) => cancels.TryGetValue(n, out var c) && c.Kind != CancelInfo.Swap;
        var clash = replace.Select(d => d.Number).Where(Gone)
            .Concat(extra.Where(d => d.Turn is { Kind: "折返" or "併結", Number: { } tn } && Gone(tn) && cancels[tn].From != d.Number).Select(d => d.Turn!.Number!))
            .Concat(swapped.Select(d => d.Number).Where(n => replace.Any(d => d.Number == n)))
            .Distinct().ToList();
        replace.AddRange(swapped);
        if (clash.Count > 0)
            return $"運休にした所定の列車 {string.Join("、", clash)} を、ほかの適用中のグループで変えているか、臨時列車でつないでいます";
        // 終夜運転: 同じ所定の列車を、2つの臨時列車の前運用・後運用にしない
        var twice = replace.GroupBy(d => d.Number).Where(x => x.Count() > 1).Select(x => x.Key)
            .Concat(extra.Where(d => d.Turn is { Kind: "折返", Number: { } tn } && _rail.BaseDia.ContainsKey(tn)).GroupBy(d => d.Turn!.Number!).Where(x => x.Count() > 1).Select(x => x.Key)).ToList();
        if (twice.Count > 0)
            return $"所定の列車 {string.Join("、", twice)} を、2つのグループで変えているか、2本の臨時列車でつないでいます（ほかの適用中のグループと重なっています）";
        var ferries = LayerFerries(extra);
        var skipped = _rail.SetExtraTrains("催物", extra, replace, cancels);
        _rail.SetFerries(ferries);
        return skipped.Count > 0 ? $"所定のダイヤにある列番は足せませんでした: {string.Join("、", skipped)}" : null;
    }

    // =========================================================================================
    // 駅の並び: 路線の駅（ゾーン）に、時刻表に載っている路線の外の駅（大路〜三郷の手前など）を足したもの。
    // 路線の外の駅には、時刻表の列車の駅の並びから、路線の端の外側へ続くゾーン（2ずつ）を振る。進路は扱わない
    // =========================================================================================

    public sealed record ExtStation(string Id, string Name, int Zone, bool Control);

    private List<ExtStation>? _ext;
    private Dictionary<string, ExtStation>? _extById;

    /// <summary>駅の並び（ゾーンの順）。所定の時刻表から1回だけ作る。</summary>
    public IReadOnlyList<ExtStation> Stations
    {
        get
        {
            if (_ext != null) return _ext;
            var line = _rail.Line;
            var list = line.StationIds.Where(id => line.ZoneOfStation(id) >= 0)
                .Select(id => new ExtStation(id, line.StationName(id), line.ZoneOfStation(id), _rail.Stations.TryGetValue(id, out var d) && d.RouteControl)).ToList();
            if (list.Count > 0)
            {
                int zmin = list.Min(s => s.Zone), zmax = list.Max(s => s.Zone);
                string minId = list.First(s => s.Zone == zmin).Id, maxId = list.First(s => s.Zone == zmax).Id;
                var names = new Dictionary<string, string>();
                List<string> before = new(), after = new();
                foreach (var dia in _rail.BaseDia.Values)
                {
                    var ids = dia.Stops.Where(s => s.StationId != null).Select(s => s.StationId!).ToList();
                    foreach (var s in dia.Stops) if (s.StationId is { } sid && line.ZoneOfStation(sid) < 0) names.TryAdd(sid, s.Name);
                    // 路線の端の駅から外へ、路線の外の駅が続く所（いちばん長く続く列車の並び）
                    foreach (var (edge, isBefore) in new[] { (minId, true), (maxId, false) })
                    {
                        var i = ids.IndexOf(edge);
                        if (i < 0) continue;
                        foreach (var step in new[] { -1, 1 })
                        {
                            var seq = new List<string>();
                            for (var j = i + step; j >= 0 && j < ids.Count && line.ZoneOfStation(ids[j]) < 0; j += step) seq.Add(ids[j]);
                            ref var best = ref isBefore ? ref before : ref after;
                            if (seq.Count > best.Count) best = seq;
                        }
                    }
                }
                for (var k = 0; k < before.Count; k++)
                    if (list.All(s => s.Id != before[k])) list.Add(new ExtStation(before[k], names.GetValueOrDefault(before[k], before[k]), zmin - 2 * (k + 1), false));
                for (var k = 0; k < after.Count; k++)
                    if (list.All(s => s.Id != after[k])) list.Add(new ExtStation(after[k], names.GetValueOrDefault(after[k], after[k]), zmax + 2 * (k + 1), false));
            }
            _extById = list.ToDictionary(s => s.Id);
            return _ext = list.OrderBy(s => s.Zone).ToList();
        }
    }

    /// <summary>駅の並びのゾーン（路線の外の駅も）。並びにない駅は null。</summary>
    public int? ZoneOf(string? id) { _ = Stations; return id != null && _extById!.TryGetValue(id, out var s) ? s.Zone : null; }

    private Dictionary<(string From, string To), double>? _minRuns;

    /// <summary>
    /// 駅間の最速タイム（秒）: 所定の時刻表で、隣り合う駅（駅の並びの順）の間を走るのにかかったいちばん短い時間
    /// （前の駅を出て〔通過して〕から、次の駅に着く〔通過する〕まで）と、標準運転時分のいちばん短いもの。向きごと。所定の時刻表は変わらないので、1回だけ作る
    /// </summary>
    public IReadOnlyDictionary<(string From, string To), double> MinRuns
    {
        get
        {
            if (_minRuns != null) return _minRuns;
            var m = new Dictionary<(string, string), double>();
            foreach (var d in _rail.BaseDia.Values)
            {
                var pts = d.Stops.Where(s => s.StationId != null && ZoneOf(s.StationId) != null).ToList();
                for (var i = 1; i < pts.Count; i++)
                {
                    if (DaySec(pts[i - 1].Dep ?? pts[i - 1].Arr) is not { } ta || DaySec(pts[i].Arr ?? pts[i].Dep) is not { } tb || tb <= ta) continue;
                    var key = (pts[i - 1].StationId!, pts[i].StationId!);
                    if (!m.TryGetValue(key, out var cur) || tb - ta < cur) m[key] = tb - ta;
                }
            }
            // 標準運転時分（RunTimes.json）のほうが短い区間は、そちら（所定の時刻表には余裕があるため。どの種別・停車／通過でもいちばん短いもの）
            foreach (var r in _rail.RunTimes)
            {
                if (StationIdByName(r.From) is not { } f || StationIdByName(r.To) is not { } to || r.Seconds <= 0) continue;
                if (!m.TryGetValue((f, to), out var cur) || r.Seconds < cur) m[(f, to)] = r.Seconds;
            }
            return _minRuns = m;
        }
    }

    public string StationName(string id) { _ = Stations; return _extById!.TryGetValue(id, out var s) ? s.Name : _rail.Line.StationName(id); }

    private HashSet<(string St, int Track)>? _depotStops;

    /// <summary>ダイヤに載せる停車駅の名前。車庫（江原検）の番線は、所定の時刻表と同じく「江原検」にする（駅の ID は江ノ原信号場と同じ）。</summary>
    private string StopName(StopSpec s)
    {
        _depotStops ??= _rail.BaseDia.Values.SelectMany(d => d.Stops)
            .Where(x => x.Name == RailData.FerryDepotStop && x.StationId != null && x.Track != null).Select(x => (x.StationId!, x.Track!.Value)).ToHashSet();
        return s.Track is { } t && _depotStops.Contains((s.St, t)) ? RailData.FerryDepotStop : StationName(s.St);
    }

    /// <summary>駅名 → 駅 ID（路線の外の駅も）。</summary>
    public string? StationIdByName(string name) => _rail.Line.StationIdByName(name) ?? Stations.FirstOrDefault(s => s.Name == name)?.Id;

    // =========================================================================================
    // 入力の確かめ・ダイヤの列車に直す
    // =========================================================================================

    private static readonly Regex TimeRe = new(@"^(\d{1,2}):(\d{2})(?::(\d{2}))?$");

    /// <summary>"H:mm" "HH:mm:ss" → "HH:mm:ss"。読めなければ null。</summary>
    public static string? NormTime(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = TimeRe.Match(s.Normalize(System.Text.NormalizationForm.FormKC).Trim());
        if (!m.Success) return null;
        int h = int.Parse(m.Groups[1].Value), mi = int.Parse(m.Groups[2].Value), se = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        if (h > 47 || mi > 59 || se > 59) return null; // 27:30・29:00 のような書き方も読む（3:30・5:00 にする）
        return $"{h % 24:00}:{mi:00}:{se:00}";
    }

    // 臨時列車の1日は3時〜26時台の1周（3・4・…・24・25・26）。27時を過ぎた分は、翌朝の3時として朝の側に入る。
    // 3時をまたぐ前後は、下の Next（同じ列車の中）と After（つなぎ）で見る。画面（untenka.html）の sec・near・after も同じ決まり。
    // 進路・自動運転列車の側の運転日（DiaTime。4時で切り替わる）とは別。ダイヤに重ねる時刻は "HH:mm:ss"（0時〜23時台）なので、食い違わない
    private const double Day = 86400, DayStart = 3 * 3600;

    /// <summary>運転日の秒（3時前は翌日。24時以降として数える）。</summary>
    private static double? DaySec(string? s)
    {
        if (NormTime(s) is not { } t) return null;
        var p = t.Split(':');
        var v = int.Parse(p[0]) * 3600 + int.Parse(p[1]) * 60 + int.Parse(p[2]);
        return v < DayStart ? v + Day : v;
    }

    /// <summary>同じ列車の中で、時刻 prev の次の時刻 v（3時をまたいだら 24時間を足して続ける）。prev より前（12時間より離れている）なら null。</summary>
    private static double? Next(double prev, double v)
    {
        var gap = ((v - prev) % Day + Day) % Day;
        return gap <= Day / 2 ? prev + gap : null;
    }

    /// <summary>
    /// つなぎの前（from。着）から見た、あとの時刻 v（発）。3時をまたぐつなぎは翌日の時刻（24時間を足す）にする。前後がおかしければ v のまま（from より前）。
    /// 翌日とみなすのは、ふだんは6時間後まで、終夜は21時間後まで。運転日を4時（終夜は6時）で区切っていたころに作ったつなぎは、間が長くてもそのまま通す
    /// </summary>
    private static double? After(double? from, double? v, bool overnight)
    {
        if (from is not { } a || v is not { } b || b >= a) return v;
        return b + Day - a <= (overnight ? 21 : 6) * 3600 || OldDay(b, overnight) >= OldDay(a, overnight) ? b + Day : v;
    }

    /// <summary>前の区切り（ふだんは4時、終夜は6時）での運転日の秒。自動の折り返しの並びと、前に作ったグループのつなぎを保つのに使う。</summary>
    private static double OldDay(double sec, bool overnight)
    {
        var v = sec % Day;
        return v < (overnight ? 6 : 4) * 3600 ? v + Day : v;
    }

    /// <summary>
    /// 自動の折り返しの相手（終点のあとが「自動」のとき）: 同じ運行番号の並び（ordered。前の区切りでの発車の順）で次の列車。
    /// いちばん最後の列車は、着いてから3時間以内に出るなら、最初の列車へつなぐ（1周して翌日も続けて走る・区切りの時刻をまたいで続く）。
    /// 3時間より長く空くものはつながない（翌朝に終わる列車が、その日の夜の列車へ折り返さないように）
    /// </summary>
    private static TrainSpec? AutoNext(List<TrainSpec> ordered, int i)
    {
        if (i + 1 < ordered.Count) return ordered[i + 1];
        if (i == 0 || ordered[i].Stops.Count == 0 || ordered[0].Stops.Count == 0) return null;
        var (a, b) = (ordered[i].Stops[^1], ordered[0].Stops[0]);
        if (DaySec(a.Arr ?? a.Dep) is not { } arr || DaySec(b.Dep ?? b.Arr) is not { } dep) return null;
        return Next(arr, dep) is { } next && next - arr <= 3 * 3600 ? ordered[0] : null;
    }

    /// <summary>自動の折り返しの並び（同じ運行番号の臨時列車を、前の区切りでの発車の順に）。</summary>
    private static List<TrainSpec> UnyoOrder(IEnumerable<TrainSpec> sameUnyo, bool overnight) =>
        sameUnyo.OrderBy(t => DaySec(t.Stops.FirstOrDefault()?.Dep ?? t.Stops.FirstOrDefault()?.Arr) is { } v ? OldDay(v, overnight) : 0).ToList();

    private List<TrainSpec> Normalize(List<TrainSpec> trains)
    {
        foreach (var t in trains)
        {
            t.Number = RailData.NormalizeTrain(t.Number);
            // 運休: 列番と運休の区間だけ（種別は所定のもの。駅の並び・後運用は持たない。運行番号は空にして「走らせない」の対象にしない）
            t.Cancel = t.Cancel is CancelInfo.All or CancelInfo.After or CancelInfo.Until or CancelInfo.Swap ? t.Cancel : "";
            t.SwapFrom = t.Cancel == CancelInfo.Swap ? RailData.NormalizeTrain(t.SwapFrom) : "";
            if (t.IsCancel)
            {
                t.CancelAt = t.Cancel == CancelInfo.All ? "" : (t.CancelAt ?? "").Trim();
                t.Base = false;
                t.Unyo = "";
                t.Type = _rail.BaseDia.TryGetValue(t.Number, out var cd) ? cd.Type : "";
                t.Label = ""; t.Dest = ""; t.Cars = 0; t.From = "";
                t.TurnHow = ""; t.TurnNext = ""; t.TurnTime = null; t.TurnVia = "";
                t.Stops = new();
                continue;
            }
            t.CancelAt = "";
            t.Unyo = Gokko.Common.Unyo.Normalize(t.Unyo) ?? "";
            t.Type = (t.Type ?? "").Trim();
            t.Label = (t.Label ?? "").Trim();
            t.Dest = (t.Dest ?? "").Trim();
            t.TurnHow = t.TurnHow is "なし" or "発" or "入換" or "種別変更" or "連結" ? t.TurnHow : "";
            t.Cars = Math.Clamp(t.Cars, 0, 10);
            t.TurnNext = t.TurnHow is "発" or "入換" or "種別変更" or "連結" ? RailData.NormalizeTrain(t.TurnNext) : "";
            t.TurnTime = t.TurnHow == "入換" ? NormTime(t.TurnTime) ?? (string.IsNullOrWhiteSpace(t.TurnTime) ? null : t.TurnTime) : null;
            t.TurnVia = t.TurnHow == "入換" ? (t.TurnVia ?? "").Trim() : "";
            t.From = RailData.NormalizeTrain(t.From);
            // 所定の列車の変更: 種別・運行番号・終点のあとは所定のまま（変えられるのは時刻・番線・停車だけ）
            if (t.Base && _rail.BaseDia.TryGetValue(t.Number, out var bd))
            {
                t.Unyo = bd.Unyo ?? t.Unyo;
                t.Type = bd.Type;
                t.TurnHow = ""; t.TurnNext = ""; t.TurnTime = null; t.TurnVia = ""; t.From = "";
            }
            t.Stops ??= new();
            foreach (var s in t.Stops)
            {
                s.St = (s.St ?? "").Trim();
                // 運転停車（運停）は、所定の列車の変更で、所定でも運転停車の駅だけ。それ以外の駅の「運停」は停車にする
                s.Stop = s.Stop == "運停" ? t.Base && HeldInBase(t.Number, s.St) ? "運停" : "停" : s.Stop == "停" ? "停" : "通";
                s.Arr = s.Stop != "通" ? NormTime(s.Arr) ?? (string.IsNullOrWhiteSpace(s.Arr) ? null : s.Arr) : null;
                s.Dep = NormTime(s.Dep) ?? (string.IsNullOrWhiteSpace(s.Dep) ? null : s.Dep);
            }
        }
        // 運休は、所定の時刻（発駅の発車）の順に、臨時列車のあとに並べる
        return trains.OrderBy(t => t.IsCancel).ThenBy(t => t.Unyo, Gokko.Common.Unyo.Comparer)
            .ThenBy(t => t.IsCancel ? BaseStart(t.Number) ?? 0 : t.Stops.Select(s => DaySec(s.Dep ?? s.Arr)).FirstOrDefault(x => x != null) ?? 0).ToList();
    }

    // =========================================================================================
    // 運休（所定の列車の運転休止）
    // =========================================================================================

    /// <summary>所定の列車の、最初に時刻の書かれた駅の時刻（運転日の秒）。なければ null。</summary>
    private double? BaseStart(string number) =>
        _base.Value.Starts.GetValueOrDefault(number);

    /// <summary>所定の列車の発車の時刻（運転日の秒。並べる用。なければ 0）。</summary>
    public double BaseStartOf(string number) => BaseStart(number) ?? 0;

    /// <summary>運休を足す（全区間の運休がいちばん強い。打ち切り・途中始発どうしは、自分で入れたもの〔By なし〕を残す）。</summary>
    private static void PutCancel(Dictionary<string, CancelInfo> map, string number, CancelInfo c)
    {
        if (!map.TryGetValue(number, out var have) || c.Kind == CancelInfo.All && have.Kind != CancelInfo.All || have.By != null && c.By == null && have.Kind != CancelInfo.All)
            map[number] = c;
    }

    /// <summary>
    /// 運休にした列車から、運行番号でつながる後の列車（折返・途中で列番が変わる・切り離した車両〔解＋列番〕と、同じ運行番号でもっと後に出る所定の列車）。
    /// after は打ち切りの駅（その駅より前で切り離した車両は、運休の外なので入れない）。
    /// </summary>
    private List<string> Followers(DiaTrain root, string? after)
    {
        var seen = new HashSet<string> { root.Number };
        var queue = new Queue<DiaTrain>();
        queue.Enqueue(root);
        var result = new List<string>();
        void Push(string? n)
        {
            if (n == null || !_rail.BaseDia.TryGetValue(RailData.NormalizeTrain(n), out var d) || !seen.Add(d.Number)) return;
            result.Add(d.Number);
            queue.Enqueue(d);
        }
        while (queue.Count > 0)
        {
            var d = queue.Dequeue();
            Push(d.Next?.Number);
            if (d.Turn is { Kind: "折返", Number: { } tn }) Push(tn);
            if (_rail.BaseDia.TryGetValue("解" + d.Number, out var child))
            {
                // 打ち切りの列車は、打ち切りの駅より先で切り離す車両だけ
                var at = child.Stops.FirstOrDefault(s => s.StationId != null)?.StationId;
                var ids = d.Stops.Select(s => s.StationId).ToList();
                if (d != root || after == null || at == null || ids.IndexOf(at) > ids.IndexOf(after)) Push(child.Number);
            }
            if (d.Unyo is { } u && BaseStart(d.Number) is { } t0)
                foreach (var o in _base.Value.ByUnyo[u])
                    if (BaseStart(o.Number) is { } t1 && t1 > t0) Push(o.Number);
        }
        return result.OrderBy(n => BaseStart(n) ?? 0).ToList();
    }

    /// <summary>
    /// グループの運休で、運休になる列車（列番 → 運休の中身）。全区間・打ち切りは、運行番号でつながる後の列車も全区間の運休にする。
    /// 途中始発は、その列車だけ（後の運行は走る）。
    /// </summary>
    public Dictionary<string, CancelInfo> CancelPlan(IEnumerable<TrainSpec> trains, string groupName) => CancelPlan(trains, groupName, null);

    /// <summary>
    /// 運休の一覧を作る（errors があれば、差し替えの誤りを入れる）。差し替えは、運休の一覧を作ったあとで入れる:
    /// 差し替えた列車は「差替」にし、その後の運行（運行番号でつながって運休になっていた列車）は運休から外す。
    /// 車両を回す列車は、途中の駅なら「先」（To に差し替えた列車）にし、もとの後運用を運休にする（By にその列車、To に差し替えた列車）。
    /// 差し替えで運休になった列車にも差し替えられるので、運休になった順に入れる。
    /// </summary>
    private Dictionary<string, CancelInfo> CancelPlan(IEnumerable<TrainSpec> trainsIn, string groupName, List<string>? errors)
    {
        var trains = trainsIn.ToList();
        var map = new Dictionary<string, CancelInfo>();
        foreach (var t in trains.Where(t => t.IsCancel && t.Cancel != CancelInfo.Swap))
        {
            if (!_rail.BaseDia.TryGetValue(RailData.NormalizeTrain(t.Number), out var b)) continue;
            var at = t.Cancel == CancelInfo.All || t.CancelAt.Length == 0 ? null : t.CancelAt;
            if (t.Cancel != CancelInfo.All && at == null) continue;
            PutCancel(map, b.Number, new CancelInfo(t.Cancel, at, null, groupName));
            if (t.Cancel == CancelInfo.Until) continue;
            foreach (var f in Followers(b, at)) PutCancel(map, f, new CancelInfo(CancelInfo.All, null, b.Number, groupName));
        }
        // 打ち切りにした列車を臨時列車の前運用にしたなら、打ち切りの駅からその臨時列車として続ける（To に臨時列車）
        foreach (var t in trains.Where(t => CutFromOf(t, trains) != null))
            if (map.TryGetValue(t.From, out var c) && c is { Kind: CancelInfo.After, By: null, To: null } && c.StationId == t.Stops[0].St)
                map[t.From] = c with { To = t.Number };
        var pending = trains.Where(t => t.Cancel == CancelInfo.Swap).ToList();
        var used = new HashSet<string>();
        for (var progress = true; pending.Count > 0 && progress;)
        {
            progress = false;
            foreach (var s in pending.ToList())
            {
                if (!map.TryGetValue(s.Number, out var cn) || cn.Kind != CancelInfo.All) continue; // まだ運休になっていない（あとの差し替えで運休になるかもしれない）
                pending.Remove(s);
                progress = true;
                if (Swap(map, s, trains, groupName, used) is { } err) errors?.Add(err);
            }
        }
        foreach (var s in pending) errors?.Add($"{s.Number}: 全区間の運休になる列車ではありません（差し替えられるのは、全区間の運休になる列車だけです）");
        return map;
    }

    /// <summary>差し替えを1つ入れる。うまくいかなければ理由を返す（運休の一覧はそのまま）。</summary>
    private string? Swap(Dictionary<string, CancelInfo> map, TrainSpec s, List<TrainSpec> trains, string groupName, HashSet<string> used)
    {
        var n = s.Number;
        if (!_rail.BaseDia.TryGetValue(n, out var nd)) return $"{n}: 所定の時刻表にない列番です（差し替え）";
        var ns = nd.Stops.Where(x => x.StationId != null && (x.Arr != null || x.Dep != null)).ToList();
        if (ns.Count < 2) return $"{n}: 時刻の入った駅が足りません（差し替え）";
        var at = s.CancelAt.Length == 0 ? ns[0].StationId! : s.CancelAt;
        var k = ns.FindIndex(x => x.StationId == at);
        if (k < 0 || k == ns.Count - 1 || (k > 0 && ns[k].Stop != "停")) return $"{n}: 差し替える駅は、この列車の発駅か途中の停車駅にしてください";
        var sName = StationName(at);
        var depS = DaySec(ns[k].Dep ?? ns[k].Arr);
        var m = s.SwapFrom;
        if (m.Length == 0) return $"{n}: 車両を回す列車を選んでください";
        if (m == n) return $"{n}: 自分の車両は回せません";
        if (!used.Add(m)) return $"{n}: {m} の車両は、ほかの差し替えにも回しています";
        double? arr;
        var temp = trains.FirstOrDefault(x => !x.IsCancel && !x.Base && x.Number == m);
        if (temp != null)
        {
            // このグループの臨時列車: 差し替える駅で終わり、終点のあとが空いていること
            if (temp.Stops.Count == 0 || temp.Stops[^1].St != at) return $"{n}: 臨時列車 {m} は{sName}で終わる列車ではありません（{sName}を終点にしてください）";
            if (temp.TurnHow is not ("" or "なし")) return $"{n}: 臨時列車 {m} は終点のあとが決まっています（「自動」か「なし」にしてください）";
            if (temp.TurnHow == "" && trains.Any(x => x != temp && !x.IsCancel && !x.Base && x.Unyo == temp.Unyo && x.Stops.Count > 0 && x.Stops[0].St == at
                    && DaySec(temp.Stops[^1].Arr ?? temp.Stops[^1].Dep) is var ta && (After(ta, DaySec(x.Stops[0].Dep), false) ?? 0) >= (ta ?? 0)))
                return $"{n}: 臨時列車 {m} は、同じ運行番号の次の臨時列車へ折り返します（終点のあとを「なし」にしてください）";
            arr = DaySec(temp.Stops[^1].Arr ?? temp.Stops[^1].Dep);
        }
        else if (_rail.BaseDia.TryGetValue(m, out var md))
        {
            if (map.TryGetValue(m, out var mc)) return $"{n}: {m} は運休になる列車です（{CancelText(mc)}）";
            var ms = md.Stops.Where(x => x.StationId != null && (x.Arr != null || x.Dep != null)).ToList();
            var j = ms.FindIndex(x => x.StationId == at);
            if (j <= 0) return $"{n}: {m} は{sName}に着く列車ではありません";
            var end = j == ms.Count - 1;
            if (!end && ms[j].Stop != "停") return $"{n}: {m} は{sName}を通過します（停車する駅でしかつなげません）";
            arr = DaySec(ms[j].Arr ?? ms[j].Dep);
            // 途中の駅なら、そこで打ち切る。もとの後運用（打ち切りなら、その先で切り離す車両も）は運休
            if (!end) map[m] = new CancelInfo(CancelInfo.After, at, null, groupName, To: n);
            foreach (var f in Followers(md, end ? null : at).Where(f => f != n))
                PutCancel(map, f, new CancelInfo(CancelInfo.All, null, m, groupName, To: n));
        }
        else return $"{n}: 車両を回す {m} が、所定の時刻表にもこのグループにもありません";
        depS = After(arr, depS, false);
        if (arr != null && depS != null && arr > depS) return $"{n}: {m} が{sName}に着くのは、{n} の発車より後です";
        // 差し替えた列車と、その後の運行（運行番号でつながって運休になっていた列車）は走る
        map[n] = new CancelInfo(CancelInfo.Swap, at, null, groupName, From: m);
        foreach (var f in Followers(nd, null))
            if (map.TryGetValue(f, out var fc) && fc.By != null && fc.To == null) map.Remove(f);
        return null;
    }

    /// <summary>
    /// 差し替えのつなぎを、ダイヤに重ねる列車に入れる（ApplyLayer の中）: 車両を回す列車が差し替える駅で終わるなら、その列車の「終点のあと」を
    /// 差し替えた列車にする（途中の駅なら、打ち切りの運休〔先・To〕でつなぐ）。差し替えた列車とその後の運行は、車両を回す列車の運行番号を受け継ぐ。
    /// </summary>
    private void AddSwapLinks(IEnumerable<TrainSpec> trains, Dictionary<string, CancelInfo> plan, List<DiaTrain> extra, List<DiaTrain> replace)
    {
        foreach (var (n, c) in plan.Where(x => x.Value.Kind == CancelInfo.Swap && x.Value.From != null))
        {
            if (!_rail.BaseDia.TryGetValue(n, out var nd)) continue;
            var m = c.From!;
            string? unyo;
            int? cars;
            if (extra.FindIndex(d => d.Number == m) is var ei and >= 0)
            {
                extra[ei] = RailData.LinkTo(extra[ei], nd, c.StationId!);
                (unyo, cars) = (extra[ei].Unyo, extra[ei].Cars);
            }
            else if (_rail.BaseDia.TryGetValue(m, out var md))
            {
                (unyo, cars) = (md.Unyo, md.Cars);
                if (!plan.ContainsKey(m))
                {
                    var ri = replace.FindIndex(d => d.Number == m);
                    var cur = ri >= 0 ? replace[ri] : md;
                    var linked = RailData.LinkTo(cur, nd, c.StationId!);
                    if (ri >= 0) replace[ri] = linked; else replace.Add(linked);
                }
            }
            else continue;
            foreach (var f in Followers(nd, null).Where(f => !plan.ContainsKey(f)).Prepend(n))
            {
                if (replace.Any(d => d.Number == f) || !_rail.BaseDia.TryGetValue(f, out var fd)) continue;
                var copy = fd.WithTurn(fd.Turn);
                copy.Unyo = unyo;
                if (cars != null) copy.Cars = cars;
                replace.Add(copy);
            }
        }
    }

    /// <summary>運休の文（「全区間運休」「浜園から先を運休」「浜園まで運休」）。</summary>
    public string CancelText(CancelInfo c, string? number = null) => c.Kind switch
    {
        CancelInfo.After when c.To != null => $"{StationName(c.StationId!)}から先を運休（車両を {c.To} に回す）",
        CancelInfo.After => $"{StationName(c.StationId!)}から先を運休",
        CancelInfo.Until => $"{StationName(c.StationId!)}まで運休",
        CancelInfo.Swap when number != null && _rail.BaseDia.TryGetValue(number, out var d) && d.Stops.FirstOrDefault(s => s.StationId != null)?.StationId == c.StationId
            => $"{c.From} の車両で運転（差し替え）",
        CancelInfo.Swap => $"{StationName(c.StationId!)}まで運休・{StationName(c.StationId!)}から {c.From} の車両で運転（差し替え）",
        _ when c.To != null => $"全区間運休（{c.By} の車両を {c.To} に回したため）",
        _ => "全区間運休"
    };

    /// <summary>運休の行を確かめる: 所定の列車があり、打ち切り・途中始発の駅が、発駅・終点でない停車駅であること。</summary>
    private void CheckCancel(TrainSpec t, List<string> errors)
    {
        var n = t.Number;
        if (!_rail.BaseDia.TryGetValue(n, out var b)) { errors.Add($"{n}: 所定の時刻表にない列番です（運休）"); return; }
        if (t.Cancel is CancelInfo.All or CancelInfo.Swap) return; // 差し替えは運休の一覧を作るときに確かめる
        var what = t.Cancel == CancelInfo.After ? "打ち切り" : "途中始発";
        var stops = b.Stops.Where(s => s.StationId != null && (s.Arr != null || s.Dep != null)).ToList();
        var k = stops.FindIndex(s => s.StationId == t.CancelAt);
        if (t.CancelAt.Length == 0) errors.Add($"{n}: {what}の駅を選んでください");
        else if (k < 0) errors.Add($"{n}: {StationName(t.CancelAt)}は、この列車の止まる・通る駅ではありません");
        else if (k == 0 || k == stops.Count - 1) errors.Add($"{n}: {what}の駅に、発駅・終点は選べません（全区間の運休にしてください）");
        else if (stops[k].Stop != "停") errors.Add($"{n}: {StationName(t.CancelAt)}は通過する駅です（{what}の駅は、停車する駅にしてください）");
    }

    /// <summary>列番の列車: このグループの列車、なければ所定の時刻表の列車（駅の時刻・番線だけ。連結・切り離しの相手を確かめるのに使う）。</summary>
    private TrainSpec? FindTrain(string number, List<TrainSpec> trains)
    {
        if (number.Length == 0) return null;
        if (trains.FirstOrDefault(x => x.Number == number) is { } mine) return mine;
        if (!_rail.BaseDia.TryGetValue(number, out var d)) return null;
        return new TrainSpec
        {
            Number = d.Number, Type = d.Type, Unyo = d.Unyo ?? "", Cars = d.Cars ?? 0,
            Stops = d.Stops.Where(s => s.StationId != null).Select(s => new StopSpec { St = s.StationId!, Stop = s.Stop is "停" or "運停" ? s.Stop : "通", Arr = s.Arr, Dep = s.Dep, Track = s.Track }).ToList()
        };
    }

    /// <summary>所定の時刻表で、その列車がその駅に運転停車するか。</summary>
    private bool HeldInBase(string number, string st) =>
        _rail.BaseDia.TryGetValue(number, out var d) && d.Stops.Any(s => s.StationId == st && s.Stop == "運停");

    /// <summary>所定の列車の前の列車（所定の時刻表で、折り返し・途中で列番が変わってその列車になる列車）。なければ null。</summary>
    private string? BasePred(string number) =>
        _rail.BaseDia.Values.FirstOrDefault(d => d.Turn is { Kind: "折返", Number: { } tn } && tn == number || d.Next?.Number == number)?.Number;

    /// <summary>所定の列車を写して、「終点のあと」だけ差し替えたもの（終夜運転で、留置になる列車を臨時列車につなぐ）。</summary>
    private static DiaTrain WithTurn(DiaTrain d, DiaTurn turn) => d.WithTurn(turn);

    /// <summary>
    /// 構内入換: 1駅だけの列車で、このグループの列車の終点のあと「入換」の後運用になっているもの（その列車の終点と同じ駅）。
    /// 江ノ原信号場の 10番線 → 13番線 → 11番線 のように、駅の中で番線を移るのに使う（入換1回が1列車）。
    /// </summary>
    private static bool IsYardShunt(TrainSpec t, List<TrainSpec> trains) =>
        t.Stops.Count == 1 && t.Number.Length > 0
        && trains.Any(p => p != t && p.TurnHow == "入換" && p.TurnNext == t.Number && p.Stops.Count > 0 && p.Stops[^1].St == t.Stops[0].St);

    /// <summary>
    /// 所定の列車の変更を確かめる: 所定の列車があり、駅の並び（路線の駅）が所定と同じで、時刻の形と順、停車する駅の番線（所定で番線のある駅）、入れる番線。
    /// </summary>
    private void CheckBase(TrainSpec t, List<string> errors, List<string> warnings)
    {
        var n = t.Number;
        if (FindTrain(n, new()) is not { } b) { errors.Add($"{n}: 所定の時刻表にない列番です（所定の列車の変更）"); return; }
        // 駅の並びは、運転課に出す所定の列車と同じ（駅の並びにある駅で、時刻の書かれた駅）
        b.Stops = b.Stops.Where(s => ZoneOf(s.St) != null && (s.Arr != null || s.Dep != null)).ToList();
        if (!t.Stops.Select(s => s.St).SequenceEqual(b.Stops.Select(s => s.St))) { errors.Add($"{n}: 所定の列車の変更では、駅の並びは所定のままにしてください"); return; }
        var dir = RouteEngine.TrainInfo(n)?.Dir;
        if (t.Stops[0].Stop == "通" || t.Stops[^1].Stop == "通") errors.Add($"{n}: 発駅と終点は停車にしてください");
        double? prev = null;
        for (var i = 0; i < t.Stops.Count; i++)
        {
            var s = t.Stops[i];
            var bs = b.Stops[i];
            var name = StationName(s.St);
            var first = i == 0;
            var last = i == t.Stops.Count - 1;
            if (s.Arr != null && DaySec(s.Arr) == null || s.Dep != null && DaySec(s.Dep) == null) { errors.Add($"{n} {name}: 時刻の形が違います（例 10:05 か 10:05:30）"); continue; }
            if (last ? s.Arr == null && s.Dep == null : s.Dep == null && bs.Dep != null) { errors.Add($"{n} {name}: {(last ? "着" : s.Stop != "通" ? "発" : "通過")}の時刻を入れてください"); continue; }
            foreach (var v in new[] { DaySec(s.Arr), DaySec(s.Dep) })
            {
                if (v is not { } v1) continue;
                var t1 = prev is { } p1 ? Next(p1, v1) : v1; // 3時をまたいだら翌日の時刻として続ける
                if (t1 == null) { errors.Add($"{n} {name}: 前の駅より早い時刻になっています"); break; }
                prev = t1;
            }
            if (_rail.Stations.TryGetValue(s.St, out var st) && st.RouteControl)
            {
                // 所定で番線が書かれていない駅（番線を使わずに通る・止まる駅）は、空のままでよい
                if (s.Track == null && bs.Track != null && (s.Stop != "通" || first)) errors.Add($"{n} {name}: 停車する駅の番線を入れてください");
                if (s.Track is { } tk && tk != bs.Track && dir is { } d && !TrackAllowed(st.Routes[d], tk, first, last))
                    errors.Add($"{n} {name}: {(d == Dir.Down ? "下り" : "上り")}は{tk}番線に入れません");
            }
        }
        TooFast(t, warnings);
    }

    private Dictionary<(string From, string To, bool Stops), double>? _minSpans;

    /// <summary>
    /// 区間の最速タイム（秒）: 所定の時刻表で、駅 From を出て〔通過して〕から駅 To に着く〔通過する〕までのいちばん短い時間。隣り合う駅でなくてもよい。
    /// Stops = true は、From と To の両方に止まる列車だけで見たもの（途中は止まっても通過してもよい）。標準運転時分（止まる駅どうし）も入れる。
    /// 所定の特急の時刻表は小さな駅を載せていないので、隣り合う駅の最速は各駅停車のもの（止まる分だけ遅い）になる。通過する列車は、止まる駅どうしの区間で比べる
    /// </summary>
    private IReadOnlyDictionary<(string From, string To, bool Stops), double> MinSpans
    {
        get
        {
            if (_minSpans != null) return _minSpans;
            var m = new Dictionary<(string, string, bool), double>();
            void Put(string f, string to, bool stops, double sec)
            {
                foreach (var k in stops ? new[] { true, false } : new[] { false })
                    if (!m.TryGetValue((f, to, k), out var cur) || sec < cur) m[(f, to, k)] = sec;
            }
            foreach (var d in _rail.BaseDia.Values)
            {
                var pts = d.Stops.Where(s => s.StationId != null && ZoneOf(s.StationId) != null && (s.Arr != null || s.Dep != null)).ToList();
                for (var i = 0; i < pts.Count; i++)
                {
                    if (DaySec(pts[i].Dep ?? pts[i].Arr) is not { } ta) continue;
                    var aStop = pts[i].Stop is "停" or "運停" || i == 0;
                    for (var j = i + 1; j < pts.Count; j++)
                        if (DaySec(pts[j].Arr ?? pts[j].Dep) is { } tb && tb > ta)
                            Put(pts[i].StationId!, pts[j].StationId!, aStop && (pts[j].Stop is "停" or "運停" || j == pts.Count - 1), tb - ta);
                }
            }
            foreach (var r in _rail.RunTimes)
                if (StationIdByName(r.From) is { } f && StationIdByName(r.To) is { } to && r.Seconds > 0) Put(f, to, r.FromStops && r.ToStops, r.Seconds);
            return _minSpans = m;
        }
    }

    /// <summary>
    /// 速すぎる区間を知らせる: 止まる駅（発駅・終点も）から次の止まる駅までの時間を、所定の同じ区間の最速（両方に止まる列車。なければどの列車でも）と比べる。
    /// 通過駅の時刻（線が通る時刻を割り振ったものなど）は比べない。種別は見ない（通過する列車は、途中を通過する所定の列車と比べることになる）
    /// </summary>
    private void TooFast(TrainSpec t, List<string> warnings)
    {
        var idx = Enumerable.Range(0, t.Stops.Count).Where(i => i == 0 || i == t.Stops.Count - 1 || t.Stops[i].Stop != "通").ToList();
        for (var k = 1; k < idx.Count; k++)
        {
            var a = t.Stops[idx[k - 1]]; var b = t.Stops[idx[k]];
            if (DaySec(a.Dep ?? a.Arr) is not { } ta || DaySec(b.Arr ?? b.Dep) is not { } tbDay) continue;
            var tb = Next(ta, tbDay) ?? tbDay; // 3時をまたぐ列車は続けて数える
            if (!MinSpans.TryGetValue((a.St, b.St, true), out var min) && !MinSpans.TryGetValue((a.St, b.St, false), out min)) continue;
            if (tb - ta < min) warnings.Add($"{t.Number} {StationName(a.St)}→{StationName(b.St)}: {tb - ta:0}秒は、所定の最速（{min:0}秒）より短いです");
        }
    }

    /// <summary>所定の列車を、変更（時刻・番線・停車）を入れて写したもの。路線の外の駅はそのまま。</summary>
    private DiaTrain BaseChanged(DiaTrain d, TrainSpec t)
    {
        var c = d.WithTurn(d.Turn);
        var bySt = t.Stops.Where(s => s.St.Length > 0).GroupBy(s => s.St).ToDictionary(g => g.Key, g => g.First());
        c.Stops.Clear();
        foreach (var s in d.Stops)
        {
            // 変えていない駅は所定のまま（停車の書き方・注記も）
            if (s.StationId is not { } id || !bySt.TryGetValue(id, out var x)
                || x.Stop == (s.Stop is "停" or "運停" ? s.Stop : "通") && NormTime(x.Arr) == NormTime(s.Arr) && NormTime(x.Dep) == NormTime(s.Dep) && x.Track == s.Track) { c.Stops.Add(s); continue; }
            c.Stops.Add(s with { Stop = x.Stop, Arr = x.Stop != "通" ? NormTime(x.Arr) : null, Dep = NormTime(x.Dep), Track = x.Track });
            c.Stations[id] = (x.Stop switch { "停" => "停車", "運停" => "運転停車", _ => "通過" }, x.Track);
        }
        return c;
    }

    /// <summary>種別に合う列番の形か（末尾の文字・回送の「回」）。</summary>
    private static string? NumberTypeError(TrainSpec t)
    {
        if (RouteEngine.TrainInfo(t.Number) is not { } info) return $"{t.Number}: 列番に数字がありません";
        if (info.Type == t.Type) return null;
        var suffix = Types.FirstOrDefault(x => x.Type == t.Type).Suffix;
        return t.Type == "回送" ? $"{t.Number}: 回送の列番は「回」で始めてください"
            : t.Type == "普通" ? $"{t.Number}: 普通の列番は、数字のあとに種別の文字（A・B・C・D・K）を付けないでください"
            : $"{t.Number}: {t.Type}の列番は、末尾を {suffix} にしてください";
    }

    /// <summary>
    /// 入力を確かめる。errors があれば保存・申請・承認できない。warnings は知らせるだけ。
    /// 確かめること: 列番の形（種別・向き）・列番のかぶり・駅の並び・時刻の順・停車駅の番線
    /// </summary>
    public (List<string> Errors, List<string> Warnings) Check(List<TrainSpec> trains, string? groupId, bool overnight = false)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var downUp = DownIncreasing();
        var seen = new HashSet<string>();
        var types = Types.Select(x => x.Type).ToHashSet();
        foreach (var t in trains)
        {
            var n = t.Number;
            if (n.Length == 0) { errors.Add("列番が空の列車があります"); continue; }
            if (!seen.Add(n)) errors.Add($"{n}: 同じ列番が2本あります");
            if (t.IsCancel) { CheckCancel(t, errors); continue; }
            if (t.Base) { CheckBase(t, errors, warnings); continue; }
            if (_rail.BaseDia.ContainsKey(n)) errors.Add($"{n}: 所定の時刻表にある列番です");
            if (t.Unyo.Length == 0) errors.Add($"{n}: 運行番号を入れてください（24・24S など）");
            if (!types.Contains(t.Type)) { errors.Add($"{n}: 種別を選んでください"); continue; }
            if (NumberTypeError(t) is { } te) errors.Add(te);
            // 増結車（連結）と構内入換（前の列車の終点のあと「入換」の後運用で、その駅の1駅だけ）は、1駅だけでよい。
            // 切り離した車両（解＋元の列番）も、切り離した駅で後運用の列車になるなら1駅だけでよい（前運用の「切り離し」で作る）
            var yard = IsYardShunt(t, trains) || n.StartsWith("解") && t.TurnHow is "発" or "入換" or "種別変更" && t.TurnNext.Length > 0;
            if (t.Stops.Count < (t.TurnHow == "連結" || yard ? 1 : 2))
            {
                errors.Add(t.Stops.Count == 1
                    ? $"{n}: 駅を2つ以上入れてください（駅の中だけで入換する列車なら、前の列車の終点のあとを「入換」にして、この列車を後運用に選んでください）"
                    : $"{n}: 駅を{(t.TurnHow == "連結" ? 1 : 2)}つ以上入れてください");
                continue;
            }

            // 駅は路線の駅で、向きに沿って並んでいること
            var zs0 = t.Stops.Select(s => ZoneOf(s.St)).ToList();
            if (zs0.Any(z => z == null)) { errors.Add($"{n}: 路線にない駅があります"); continue; }
            var zones = zs0.Select(z => z!.Value).ToList();
            var inc = zones[^1] > zones[0];
            // 1駅だけの列車（構内入換・増結車）は、列番の数字の最後（奇数＝下り、偶数＝上り）で向きを決める
            Dir? trainDir = zones.Count < 2 ? RouteEngine.TrainInfo(n)?.Dir : downUp is { } du0 ? (inc == du0 ? Dir.Down : Dir.Up) : null;
            for (var i = 1; i < zones.Count; i++)
                if ((zones[i] > zones[i - 1]) != inc || zones[i] == zones[i - 1]) { errors.Add($"{n}: 駅の並びが逆になっている所があります"); break; }
            if (zones.Count >= 2 && RouteEngine.TrainInfo(n) is { } info && downUp is { } du && (info.Dir == Dir.Down) != (inc == du))
                errors.Add($"{n}: 列番の数字の最後が{(info.Dir == Dir.Down ? "奇数（下り）" : "偶数（上り）")}ですが、駅の並びは{(info.Dir == Dir.Down ? "上り" : "下り")}です");
            if (t.Stops[0].Stop != "停" || t.Stops[^1].Stop != "停") errors.Add($"{n}: 発駅と終点は停車にしてください");

            // 時刻: 停車駅は着・発（始発は発だけ、終点は着だけでよい）、通過駅は通過の時刻。前の駅より前にならないこと
            double? prev = null;
            for (var i = 0; i < t.Stops.Count; i++)
            {
                var s = t.Stops[i];
                var name = StationName(s.St);
                var first = i == 0;
                var last = i == t.Stops.Count - 1;
                if (s.Arr != null && DaySec(s.Arr) == null || s.Dep != null && DaySec(s.Dep) == null) { errors.Add($"{n} {name}: 時刻の形が違います（例 10:05 か 10:05:30）"); continue; }
                if (last ? s.Arr == null && s.Dep == null : s.Dep == null) { errors.Add($"{n} {name}: {(last ? "着" : s.Stop == "停" ? "発" : "通過")}の時刻を入れてください"); continue; }
                foreach (var v in new[] { DaySec(s.Arr), DaySec(s.Dep) })
                {
                    if (v is not { } v1) continue;
                    var t1 = prev is { } p1 ? Next(p1, v1) : v1; // 3時をまたいだら翌日の時刻として続ける
                    if (t1 == null) { errors.Add($"{n} {name}: 前の駅より早い時刻になっています"); break; }
                    prev = t1;
                }
                if (_rail.Stations.TryGetValue(s.St, out var st) && st.RouteControl && s.Stop == "停" && s.Track == null && !first)
                    errors.Add($"{n} {name}: 停車する駅の番線を入れてください");
                if (first && _rail.Stations.TryGetValue(s.St, out var st0) && st0.RouteControl && s.Track == null)
                    errors.Add($"{n} {name}: 発駅の番線を入れてください");
                // 入れない番線（その向きの場内・出発の進路がない番線）
                if (s.Track is { } tk && trainDir is { } td && _rail.Stations.TryGetValue(s.St, out var sr) && sr.RouteControl
                    && !TrackAllowed(sr.Routes[td], tk, first, i == t.Stops.Count - 1))
                    errors.Add($"{n} {name}: {(td == Dir.Down ? "下り" : "上り")}は{tk}番線に入れません");
            }

            // 止まる駅どうしの区間が、所定の同じ区間の最速より短ければ知らせる（通過駅ごとには比べない）
            TooFast(t, warnings);

            // 解放（列番が「解」＋元の列車の列番。時刻表の 解2076C と同じ）: 発駅で元の列車から切り離して出る。
            // 元の列車がこのグループにあれば、その駅に停車し、同じ番線で、元の列車が着いたあとに出るか
            // 元の列車は所定の列車でもよい（終点に限らず、途中の停車駅でも切り離せる）
            if (n.StartsWith("解") && FindTrain(n[1..], trains) is { } src)
            {
                var first = t.Stops[0];
                var fname = StationName(first.St);
                var ss = src.Stops.FirstOrDefault(s => s.St == first.St);
                if (ss != null && ss == src.Stops[0]) errors.Add($"{n}: {src.Number} は{fname}から出る列車です（切り離すのは、着いた駅でです）");
                else if (ss == null || ss.Stop != "停") errors.Add($"{n}: 元の列車 {src.Number} は{fname}に停車しません（切り離す駅に停車させてください）");
                else
                {
                    if (first.Track != null && ss.Track != null && first.Track != ss.Track)
                        errors.Add($"{n}: {src.Number} は{fname} {ss.Track}番線に着きます。切り離した車両も {ss.Track}番線から出してください");
                    if (DaySec(ss.Arr ?? ss.Dep) is { } sa && After(sa, DaySec(first.Dep), overnight) is { } cd && cd < sa)
                        errors.Add($"{n}: {src.Number} が{fname}に着くより前に出ることになっています");
                    if (t.Cars > 0 && src.Cars > 0 && t.Cars >= src.Cars)
                        errors.Add($"{n}: 切り離す両数（{t.Cars}両）が、{src.Number} の両数（{src.Cars}両）以上です");
                }
            }

            // 前運用（終夜運転など）: 留置になる所定の列車が、発駅の同じ番線に着いたあと、そのままこの列車として出る。
            // このグループで発駅から先を運休（打ち切り）にした所定の列車なら、打ち切りの駅に着いたあと、そのままこの列車として出る
            if (t.From.Length > 0)
            {
                var first = t.Stops[0];
                var fname = StationName(first.St);
                var cut = CutFromOf(t, trains) != null;
                if (!_rail.BaseDia.TryGetValue(t.From, out var fd)) errors.Add($"{n}: 前運用の {t.From} は所定の時刻表にありません");
                else if (!cut && (fd.Turn is { Kind: not "滞泊" } || fd.Next != null))
                    errors.Add($"{n}: 所定の {t.From} は終点のあとも走る列車です（前運用にできるのは、留置になる列車か、このグループで{fname}から先を運休〔打ち切り〕にした列車だけです）");
                else if ((cut ? fd.Stops.FirstOrDefault(s => s.StationId == first.St) : fd.Stops.LastOrDefault()) is not { } fl || fl.StationId != first.St)
                    errors.Add($"{n}: 所定の {t.From} は{fname}で終わる列車ではありません");
                else if (cut && fl.Stop != "停") errors.Add($"{n}: 所定の {t.From} は{fname}を通過します");
                else
                {
                    // 番線を変えた（このグループ・司令用管理画面・ほかの適用中のグループ）なら、変えたあとの番線から出す
                    var arrTrack = FromArrivalTrack(t.From, first.St, trains, fl);
                    if (arrTrack != null && first.Track != null && arrTrack != first.Track)
                        errors.Add($"{n}: {t.From} は{fname} {arrTrack}番線に着きます{(arrTrack != fl.Track ? "（番線を変えたあと）" : "")}。この列車も {arrTrack}番線から出してください");
                    if (DaySec(fl.Arr ?? fl.Dep) is { } fa && After(fa, DaySec(first.Dep), overnight) is { } fdp && fdp < fa)
                        errors.Add($"{n}: 所定の {t.From} が{fname}に着くより前に出ることになっています");
                    if (trains.Any(x => x != t && !x.IsCancel && x.From == t.From)) errors.Add($"{n}: 所定の {t.From} は、ほかの列車の前運用にもなっています");
                    if (cut && trains.Any(x => x.Cancel == CancelInfo.Swap && x.SwapFrom == t.From))
                        errors.Add($"{n}: 所定の {t.From} の車両は、差し替えにも回しています");
                    if (trains.Any(x => x != t && x.TurnHow is "発" or "入換" or "種別変更" && x.TurnNext == n))
                        errors.Add($"{n}: このグループの列車の後運用になっている列車には、前運用を決められません");
                }
            }

            // 増結車（連結）: 待つ駅（終点）に止まる後運用の列車に、あとから入ってきてもらって連結する（増結車が先に番線で待つ）
            if (t.TurnHow == "連結")
            {
                var end = t.Stops[^1];
                var endName = StationName(end.St);
                // 連結する相手は、このグループの列車か所定の列車
                var parent = FindTrain(t.TurnNext, trains);
                var ps = parent?.Stops.FirstOrDefault(s => s.St == end.St);
                if (t.TurnNext.Length == 0 || parent == null || parent == t) errors.Add($"{n}: 連結する列車{(t.TurnNext.Length > 0 ? $" {t.TurnNext}" : "")}が、このグループにも所定の時刻表にもありません");
                else if (ps == null || ps.Stop != "停") errors.Add($"{n}: 連結する列車 {parent.Number} は{endName}に停車しません");
                else
                {
                    if (n != "連" + parent.Number) errors.Add($"{n}: 増結車の列番は「連{parent.Number}」にしてください（連結する列車の列番に「連」を付ける）");
                    if (end.Track != null && ps.Track != null && end.Track != ps.Track) errors.Add($"{n}: {parent.Number} は{endName} {ps.Track}番線に着きます。増結車も {ps.Track}番線で待ってください");
                    // 連結できる番線か（場内が2段あり、番線の場内と同じ所へ入る入換信号機がある番線だけ。止まってから入換信号機で入る）
                    if (ps.Track is { } ptk && RouteEngine.TrainInfo(parent.Number) is { } pinfo && !RouteEngine.CanCoupleAt(_rail, end.St, pinfo.Dir, ptk))
                    {
                        var okTracks = _rail.Stations.TryGetValue(end.St, out var csd) ? csd.Routes[pinfo.Dir].Arrive.Keys.Where(k => RouteEngine.CanCoupleAt(_rail, end.St, pinfo.Dir, k)).Order().ToList() : new List<int>();
                        errors.Add($"{n}: {endName} {ptk}番線は、{(pinfo.Dir == Dir.Down ? "下り" : "上り")}の列車が番線へ入る入換信号機がないので、連結できません"
                            + (okTracks.Count > 0 ? $"（{endName}で連結できる番線: {string.Join("・", okTracks)}番線）" : $"（{endName}では{(pinfo.Dir == Dir.Down ? "下り" : "上り")}の列車に連結できません）"));
                    }
                    double? ready = DaySec(end.Arr ?? end.Dep), parr = After(ready, DaySec(ps.Arr ?? ps.Dep), overnight);
                    if (ready != null && parr != null && parr < ready) errors.Add($"{n}: {parent.Number} が{endName}に着くのは、増結車が番線に入るより前です（増結車が先に入って待ちます）");
                    if (trains.Count(x => x != t && x.TurnHow == "連結" && x.TurnNext == parent.Number) > 0) errors.Add($"{n}: {parent.Number} には、ほかの増結車も連結します");
                    if (t.Cars > 0 && parent.Cars > 0 && t.Cars + parent.Cars > 10) errors.Add($"{n}: 連結すると {t.Cars + parent.Cars}両になります（10両まで）");
                }
            }

            // 終点のあと（そのまま折返・入換して折返）
            if (t.TurnHow is "発" or "入換" or "種別変更")
            {
                var end = t.Stops[^1];
                var endName = StationName(end.St);
                // 終夜運転なら、翌朝の所定の列車（前の列車がない始発）も後運用にできる（そのまま折返・入換だけ）
                var next = trains.FirstOrDefault(x => x.Number == t.TurnNext)
                    ?? (overnight && t.TurnHow is "発" or "入換" && !trains.Any(x => x.Number == t.TurnNext) ? FindTrain(t.TurnNext, trains) : null);
                if (next != null && !trains.Contains(next) && BasePred(next.Number) is { } bp)
                    errors.Add($"{n}: 所定の {next.Number} は、所定の {bp} から続けて走る列車です（後運用にできるのは、前の列車がない所定の列車だけです）");
                if (t.TurnNext.Length == 0 || next == null) errors.Add($"{n}: 後運用の列番{(t.TurnNext.Length > 0 ? $" {t.TurnNext}" : "")}がこのグループに{(overnight ? "も所定の時刻表にも" : "")}ありません");
                else if (next == t) errors.Add($"{n}: 後運用に自分は選べません");
                else if (next.Stops.Count == 0 || next.Stops[0].St != end.St) errors.Add($"{n}: 後運用 {next.Number} は{endName}から出る列車ではありません");
                else
                {
                    if (trains.Count(x => x != t && x.TurnHow is "発" or "入換" or "種別変更" && x.TurnNext == next.Number) > 0)
                        errors.Add($"{n}: 後運用 {next.Number} は、ほかの列車の後運用にもなっています");
                    // 構内入換（1駅だけの列車）は、着の時刻（入換で番線に入る時刻）を発車の代わりにする
                    double? arr = DaySec(end.Arr ?? end.Dep), dep = After(arr, DaySec(next.Stops[0].Dep ?? (next.Stops.Count == 1 ? next.Stops[0].Arr : null)), overnight);
                    if (arr != null && dep != null && dep < arr) errors.Add($"{n}: 後運用 {next.Number} の発車が、{endName}に着くより前です");
                    else if (arr is { } a0 && dep is { } d0 && d0 >= Day + DayStart && d0 - a0 > Day / 2)
                        warnings.Add($"{n}: 後運用 {next.Number} は、{endName}に着いてから {(int)((d0 - a0) / 3600)}時間後の、翌日の発車とみなします");
                    if (t.TurnHow == "種別変更")
                    {
                        // 種別変更: 同じ向きに、着いた番線からそのまま続けて走る（折り返さない）
                        var nz = next.Stops.Select(s => ZoneOf(s.St)).Where(z => z != null).Select(z => z!.Value).ToList();
                        if (nz.Count >= 2 && (nz[^1] > nz[0]) != inc) errors.Add($"{n}: 種別変更の後運用 {next.Number} は、同じ向きに走る列車にしてください（向きが変わるなら折返）");
                        if (end.Track != null && next.Stops[0].Track != null && end.Track != next.Stops[0].Track)
                            errors.Add($"{n}: 種別変更は着いた番線（{end.Track}番線）のまま出ます。{next.Number} の発車の番線を {end.Track}番線にしてください");
                    }
                    if (t.TurnHow == "入換")
                    {
                        var tt = After(arr, DaySec(t.TurnTime), overnight);
                        if (t.TurnTime != null && tt == null) errors.Add($"{n}: 入換の時刻の形が違います（例 10:05）");
                        else if (tt != null && arr != null && dep != null && (tt < arr || tt > dep)) errors.Add($"{n}: 入換の時刻は、着いてから後運用の発車までの間にしてください");
                        if (trainDir is { } td2 && _rail.Stations.TryGetValue(end.St, out var es) && es.RouteControl)
                        {
                            var outs = es.Routes[td2].ShuntOuts.Where(o => o.From == end.Track).Select(o => o.Label).Distinct().ToList();
                            // 引上線がなければ、着いた番線から後運用の発車の番線へ、そのまま入換で移る（駒野 1番線 → 5番線など。後運用の始発の入換）
                            // 後運用の向き（入換は折り返しに限らない。駒野の下りで1番線に着き、5番線へ移って下りで出ることもある）
                            var nzs = next.Stops.Select(s => ZoneOf(s.St)).Where(z => z != null).Select(z => z!.Value).ToList();
                            // 後運用が1駅だけ（構内入換）なら、後運用の列番の向き
                            var nd = nzs.Count >= 2 && downUp is { } du3 ? ((nzs[^1] > nzs[0]) == du3 ? Dir.Down : Dir.Up)
                                : nzs.Count < 2 && RouteEngine.TrainInfo(next.Number) is { } ninfo ? ninfo.Dir
                                : td2 == Dir.Down ? Dir.Up : Dir.Down;
                            var moves = es.Routes[nd].Shunts.Where(s => s.From == end.Track).Select(s => s.To).Distinct().Order().ToList();
                            var odd = nd == Dir.Down ? Dir.Up : Dir.Down;
                            var stabling = outs.Count == 0 && end.Track is { } st0 && IsStabling(es, st0);
                            if (stabling) CheckStabled(t, next, es, endName, end.Track!.Value, nd, errors);
                            else if (outs.Count == 0)
                            {
                                if (next.Stops.Count == 1 && next.Stops[0].Track is { } yt && !moves.Contains(yt)
                                    && es.Routes[odd].Shunts.Any(s => s.From == end.Track && s.To == yt))
                                    errors.Add($"{next.Number}: {endName} {end.Track}番線から{yt}番線への入換は{(odd == Dir.Down ? "下り" : "上り")}の入換です。列番の数字の最後を{(odd == Dir.Down ? "奇数" : "偶数")}にしてください");
                                else if (moves.Count == 0 && !es.Routes[odd].Shunts.Any(s => s.From == end.Track)) errors.Add($"{n}: {endName} {end.Track}番線から入換できる線・番線がありません");
                                else if (t.TurnVia.Length > 0) errors.Add($"{n}: {endName} {end.Track}番線からは「{t.TurnVia}」へ入換できません");
                                else if (next.Stops[0].Track is not { } mt || !moves.Contains(mt))
                                {
                                    var all = es.Routes[Dir.Down].Shunts.Concat(es.Routes[Dir.Up].Shunts).Where(s => s.From == end.Track).Select(s => s.To).Distinct().Order().ToList();
                                    errors.Add(moves.Count > 0
                                        ? $"{n}: {endName} {end.Track}番線からは {string.Join("・", moves.Select(x => x + "番線"))}へ入換できます。{next.Number} の発車の番線をそのどれかにしてください"
                                        : $"{n}: {endName} {end.Track}番線から{(nd == Dir.Down ? "下り" : "上り")}で入換できる番線がありません（{string.Join("・", all.Select(x => x + "番線"))}へは構内入換で移れます）");
                                }
                            }
                            else if (t.TurnVia.Length > 0 && !outs.Contains(t.TurnVia)) errors.Add($"{n}: {endName} {end.Track}番線からは「{t.TurnVia}」へ入換できません");
                            // 入換した線から、後運用の発車の番線へ入れるか。構内入換（1駅だけ）の後運用は、入れないと止まったままになるのでエラー。
                            // ほかは知らせるだけ。留置線へ入れる線（大道寺の「5番線」）は、そこで列番を変えるので、今までどおり知らせるだけ
                            var via = stabling ? null : t.TurnVia.Length > 0 ? t.TurnVia : outs.FirstOrDefault();
                            var enter = es.Routes[td2].ShuntOuts.FirstOrDefault(o => o.From == end.Track && o.Label == via);
                            var strict = next.Stops.Count == 1 && enter is { ThenRoutes.Count: 0 };
                            var line = enter?.Routes.LastOrDefault()?.Circuits.LastOrDefault();
                            List<int> TosOf(Dir d) => es.Routes[d].Shunts
                                .Where(s => s.FromLabel == via || strict && line != null && (s.FromCircuit ?? (s.From is { } f ? es.TrackCircuit.GetValueOrDefault(f) : null)) == line)
                                .Select(s => s.To).Distinct().Order().ToList();
                            var tos = TosOf(nd);
                            if (via != null && (strict || tos.Count > 0) && next.Stops[0].Track is { } nt && !tos.Contains(nt))
                            {
                                var can = tos.Count > 0 ? $"（{string.Join("・", tos.Select(x => x + "番線"))}へは入れます）" : "";
                                if (strict && TosOf(odd).Contains(nt))
                                    errors.Add($"{next.Number}: {endName}の{via}から{nt}番線への入換は{(odd == Dir.Down ? "下り" : "上り")}の入換です。列番の数字の最後を{(odd == Dir.Down ? "奇数" : "偶数")}にしてください");
                                else (strict ? errors : warnings).Add($"{n}: 「{via}」から {next.Number} の発車の {nt}番線へは入換の進路がありません{can}");
                            }
                            // 向きを変える線に収まる両数か（大道寺の E線）。着いた列車と後運用、構内入換の列車なら入換する前の列車も見る（車両は同じ）
                            if (t.TurnVia.Length > 0 && MaxCarsOfLine(es, t.TurnVia) is { } max)
                            {
                                var same = new List<TrainSpec> { t, next };
                                for (var x = t; x != null && IsYardShunt(x, trains);)
                                {
                                    x = trains.FirstOrDefault(p => p.TurnHow == "入換" && p.TurnNext == x!.Number && !same.Contains(p));
                                    if (x != null) same.Add(x);
                                }
                                foreach (var x in same)
                                    if ((CarsFor?.Invoke(x.Number, x.Unyo, x.Cars) ?? x.Cars) is var cars && cars > max)
                                    {
                                        errors.Add($"{n}: {endName}の{t.TurnVia}に入れるのは{max}両までです（{x.Number} は{cars}両）");
                                        break;
                                    }
                            }
                        }
                    }
                }
            }
        }

        // 運休: 運行番号でつながって運休になる列車を知らせる。運休になる列車を、所定の列車の変更・臨時列車の前運用・後運用・連結・切り離しに使っていないか
        var plan = CancelPlan(trains, "", errors);
        foreach (var t in trains.Where(t => t.IsCancel && t.Cancel is not (CancelInfo.Until or CancelInfo.Swap)))
        {
            var follow = plan.Where(c => c.Value.By == t.Number && c.Value.To == null).Select(c => c.Key).ToList();
            if (follow.Count > 0) warnings.Add($"{t.Number} を運休にすると、運行番号でつながる後の列車 {string.Join("・", follow)} も運休になります");
        }
        foreach (var (n, c) in plan.Where(x => x.Value.Kind == CancelInfo.Swap))
        {
            var back = Followers(_rail.BaseDia[n], null).Where(f => !plan.ContainsKey(f)).ToList();
            if (back.Count > 0) warnings.Add($"{n} を {c.From} の車両で差し替えると、後の列車 {string.Join("・", back)} も {c.From} の車両で走ります");
            var lost = plan.Where(x => x.Value.By == c.From && x.Value.To == n).Select(x => x.Key).ToList();
            if (lost.Count > 0) warnings.Add($"{c.From} の車両を {n} に回すと、{c.From} のもとの後運用 {string.Join("・", lost)} は運休になります");
        }
        bool Gone(string n) => plan.TryGetValue(n, out var c) && c.Kind != CancelInfo.Swap;
        foreach (var t in trains.Where(t => !t.IsCancel))
        {
            var n = t.Number;
            if (t.Base && plan.ContainsKey(n)) errors.Add($"{n}: 運休・差し替えになる列車です（所定の列車の変更と運休・差し替えは一緒にできません）");
            if (t.Base) continue;
            if (t.From.Length > 0 && Gone(t.From) && !(CutFromOf(t, trains) != null && plan[t.From] is { Kind: CancelInfo.After } pc && pc.StationId == t.Stops[0].St))
                errors.Add($"{n}: 前運用の {t.From} は運休になる列車です");
            if (t.TurnNext.Length > 0 && Gone(t.TurnNext)) errors.Add($"{n}: {(t.TurnHow == "連結" ? "連結する列車" : "後運用")}の {t.TurnNext} は運休になる列車です");
            if (n.StartsWith("解") && Gone(n[1..])) errors.Add($"{n}: 切り離す元の {n[1..]} は運休になる列車です");
        }

        // ほかのグループの列番とかぶっていないか（知らせるだけ。適用するときに、適用中のものとかぶれば断る）
        lock (_lock)
            foreach (var g in _groups.Where(g => g.Id != groupId))
            foreach (var n in g.Trains.Where(x => !x.IsCancel).Select(x => x.Number).Where(seen.Contains))
                warnings.Add($"{n}: グループ「{g.Name}」にも同じ列番があります（同時には適用できません）");

        // 所定の運行番号とかぶっていないか（知らせるだけ）
        var baseUnyo = _rail.BaseDia.Values.Select(d => d.Unyo).Where(u => u != null).ToHashSet();
        foreach (var u in trains.Where(t => !t.Base).Select(t => t.Unyo).Distinct().Where(u => baseUnyo.Contains(u)))
            warnings.Add($"運行番号 {u} は所定の時刻表でも使っています（乗務員の行路と重なるおそれがあります）");
        return (errors, warnings);
    }

    /// <summary>
    /// 留置線から出る入換の番線か（大道寺の5・6番線）: 引上げの入換（shuntOut）がなく、番線の軌道回路から出て途中の線で向きを変える入換がある。
    /// </summary>
    private static bool IsStabling(StationDef st, int track) =>
        st.TrackCircuit.TryGetValue(track, out var c) && !st.Routes.Values.Any(r => r.ShuntOuts.Any(o => o.From == track))
        && st.Routes.Values.Any(r => r.Shunts.Any(s => s.ThenRoutes.Count > 0 && s.FromCircuit == c));

    // 留置線から出る入換: 後運用の向きの入換で、後運用の発車の番線へ、選んだ線を通って入れること
    private static void CheckStabled(TrainSpec t, TrainSpec next, StationDef st, string endName, int track, Dir dir, List<string> errors)
    {
        var circuit = st.TrackCircuit[track];
        List<ShuntDef> Of(Dir d) => st.Routes[d].Shunts.Where(s => s.ThenRoutes.Count > 0 && s.FromCircuit == circuit).ToList();
        var moves = Of(dir);
        var odd = dir == Dir.Down ? Dir.Up : Dir.Down;
        var to = next.Stops[0].Track;
        var tracks = string.Join("・", moves.Select(s => s.To).Distinct().Order().Select(x => x + "番線"));
        if (next.Stops.Count == 1 && to is { } yt && !moves.Any(s => s.To == yt) && Of(odd).Any(s => s.To == yt))
            errors.Add($"{next.Number}: {endName} {track}番線から{yt}番線への入換は{(odd == Dir.Down ? "下り" : "上り")}の入換です。列番の数字の最後を{(odd == Dir.Down ? "奇数" : "偶数")}にしてください");
        else if (moves.Count == 0)
            errors.Add($"{t.Number}: {endName} {track}番線から{(dir == Dir.Down ? "下り" : "上り")}で入換できる番線がありません");
        else if (to is not { } mt || !moves.Any(s => s.To == mt))
            errors.Add($"{t.Number}: {endName} {track}番線からは {tracks}へ入換できます。{next.Number} の発車の番線をそのどれかにしてください");
        else if (t.TurnVia.Length > 0 && !moves.Any(s => s.To == mt && s.Via == t.TurnVia))
            errors.Add($"{t.Number}: {endName} {track}番線から{mt}番線へは {t.TurnVia}を通って入換できません");
    }

    /// <summary>ダイヤに重ねる前の列車の両数（列番・運行番号・指定した両数。<see cref="AiTrains.CarsFor"/>）。</summary>
    public Func<string, string, int, int>? CarsFor { get; set; }

    /// <summary>軌道回路に収まる両数（<see cref="AiTrains.MaxCarsOn"/>）。</summary>
    public Func<string, int?>? MaxCarsOn { get; set; }

    /// <summary>
    /// 入換の線（大道寺の E線）で向きを変えるときに、収まる両数。収まらないことがない線（10両が入る・長さが分からない）は null。
    /// 向きを変えるのは、途中で向きを変える入換の1つ目の進路の先と、その先へ進む引上げもある線の引上げの先（AiTrains.ShuntReverse）。
    /// </summary>
    public int? MaxCarsOfLine(StationDef st, string line)
    {
        var all = st.Routes.Values;
        static string? End(List<RouteDef> routes) => routes.LastOrDefault()?.Circuits.LastOrDefault();
        var turns = all.SelectMany(r => r.Shunts).Where(s => s.ThenRoutes.Count > 0 && s.Via == line).Select(s => End(s.Routes))
            .Concat(all.SelectMany(r => r.ShuntOuts).Where(o => o.Label == line && o.ThenRoutes.Count == 0).Select(o => End(o.Routes))
                .Where(c => c != null && all.SelectMany(r => r.ShuntOuts).Any(o => End(o.Routes) != c && o.Routes.Any(x => x.Circuits.Contains(c)))));
        var max = turns.OfType<string>().Distinct().Min(c => MaxCarsOn?.Invoke(c));
        return max < 10 ? max : null;
    }

    /// <summary>
    /// その番線に入れるか（RouteEngine の番線の選び方と同じ）: 場内で入れる（発駅は不要）、かつ出発できる（終点は不要。行き止まりは打ち切りとして可）。
    /// </summary>
    public static bool TrackAllowed(StationDirRoutes r, int track, bool first, bool last) =>
        (first || r.Arrive.ContainsKey(track)) && (last || r.Depart.ContainsKey(track) || (!first && r.Turnback.Contains(track)));

    /// <summary>下り（列番が奇数）は、路線の駅の並び（ゾーン）が増える向きか。所定のダイヤから読む。</summary>
    public bool? DownIncreasing()
    {
        int votes = 0;
        foreach (var d in _rail.BaseDia.Values.Take(400))
        {
            var zs = d.Stops.Select(s => s.StationId is { } id ? _rail.Line.ZoneOfStation(id) : -1).Where(z => z >= 0).ToList();
            if (zs.Count < 2 || zs[0] == zs[^1] || RouteEngine.TrainInfo(d.Number) is not { } info) continue;
            votes += (zs[^1] > zs[0]) == (info.Dir == Dir.Down) ? 1 : -1;
        }
        return votes == 0 ? null : votes > 0;
    }

    /// <summary>入力した列車を、ダイヤの列車に直す。同じ運行番号で、終点から次の列車が出るなら折返でつなぐ。</summary>
    /// <summary>手で決めた終点のあと（発・入換）。自動・なし・後運用がないときは null。</summary>
    private DiaTurn? TurnOf(TrainSpec t, List<TrainSpec> trains, bool overnight)
    {
        // 終夜運転なら、後運用は翌朝の所定の列車でもよい
        if (t.TurnHow is not ("発" or "入換") || (trains.FirstOrDefault(x => x.Number == t.TurnNext) ?? (overnight ? FindTrain(t.TurnNext, trains) : null)) is not { } next
            || next.Stops.Count == 0) return null;
        var dep = NormTime(next.Stops[0].Dep);
        if (t.TurnHow == "発") return new DiaTurn("折返", next.Number, dep, "発");
        // 構内入換（後運用が1駅だけで発の時刻がない）: 入換の時刻が空なら、後運用の着の時刻（入換で番線に入る時刻）
        var yardArr = dep == null && next.Stops.Count == 1 ? NormTime(next.Stops[0].Arr) : null;
        var time = NormTime(t.TurnTime) ?? yardArr ?? (DaySec(dep) is { } ds ? NormTime(TimeOfDay(ds - 120)) : null);
        var via = t.TurnVia.Length > 0 ? t.TurnVia : null;
        // 留置線から出る入換（大道寺の5・6番線）: 選んだ線は、そこから出るときに通る線（Out）
        if (via != null && t.Stops.LastOrDefault() is { Track: { } track, St: var sid } && _rail.Stations.TryGetValue(sid, out var st) && IsStabling(st, track))
            return new DiaTurn("折返", next.Number, time, "入換", Out: via);
        return new DiaTurn("折返", next.Number, time, "入換", via);
    }

    private static string TimeOfDay(double sec)
    {
        var v = ((int)Math.Round(sec) % 86400 + 86400) % 86400;
        return $"{v / 3600:00}:{v / 60 % 60:00}:{v % 60:00}";
    }

    /// <summary>
    /// 入力した列車を、ダイヤの列車に直す。Replace は差し替える所定の列車（前運用にした、留置になる所定の列車の「終点のあと」を、その臨時列車への折返にしたもの）。
    /// </summary>
    private (List<DiaTrain> Extra, List<DiaTrain> Replace) Build(List<TrainSpec> trains, bool overnight)
    {
        var list = new List<DiaTrain>();
        var replace = new List<DiaTrain>();
        // 所定の列車の変更: その所定の列車を、変えた時刻・番線・停車に差し替える（臨時列車としては足さない）
        var changed = new Dictionary<string, DiaTrain>();
        foreach (var t in trains.Where(t => t.Base && t.Stops.Count > 0))
            if (_rail.BaseDia.TryGetValue(t.Number, out var bd)) changed[t.Number] = BaseChanged(bd, t);
        var byUnyo = trains.Where(t => !t.Base && t.Unyo.Length > 0).GroupBy(t => t.Unyo).ToList();
        foreach (var g in byUnyo)
        {
            var ordered = UnyoOrder(g, overnight);
            for (var i = 0; i < ordered.Count; i++)
            {
                var t = ordered[i];
                var d = new DiaTrain
                {
                    Number = t.Number, Type = t.Type, TypeLabel = t.Label.Length > 0 ? t.Label : t.Type,
                    Dest = t.Dest.Length > 0 ? t.Dest : StationName(t.Stops[^1].St), Unyo = t.Unyo, Cars = t.Cars > 0 ? t.Cars : null
                };
                foreach (var s in t.Stops)
                {
                    // 注記（Note）は付けない: スタフの駅の欄に「併B」などの停止位置目標が出ないように（新野崎には併A・併B の停止位置目標がない）
                    d.Stops.Add(new DiaStop(StopName(s), s.St, s.Stop, NormTime(s.Arr), NormTime(s.Dep), s.Track));
                    d.Stations[s.St] = (s.Stop == "停" ? "停車" : "通過", s.Track);
                }
                var last = t.Stops[^1].St;
                if (_rail.Stations.TryGetValue(last, out var ts) && ts.RouteControl) d.TerminalId = last;
                // 種別変更: 時刻表の「途中駅で列番が変わる列車」と同じく、次の列番と変わる駅（Next）にする
                if (t.TurnHow == "種別変更" && trains.FirstOrDefault(x => x.Number == t.TurnNext) is { } chg && chg != t)
                    d.Next = (chg.Number, last);
                // 増結車: 時刻表の 連777 と同じく、終点（待つ駅）で後運用の列車に「併結」する
                else if (t.TurnHow == "連結" && t.TurnNext.Length > 0)
                    d.Turn = new DiaTurn("併結", t.TurnNext, NormTime(FindTrain(t.TurnNext, trains)?.Stops.FirstOrDefault(s => s.St == last)?.Dep), null);
                else d.Turn = TurnOf(t, trains, overnight) ?? (t.TurnHow.Length == 0 && AutoNext(ordered, i) is { } an && an.Stops.FirstOrDefault() is { } nf && nf.St == last
                    ? new DiaTurn("折返", an.Number, NormTime(nf.Dep), "発") : null);
                list.Add(d);
                // 打ち切りにした列車からなら、つなぎは運休の側（打ち切りの駅で、この列車として続ける）で入れる
                if (t.From.Length > 0 && t.Stops.Count > 0 && CutFromOf(t, trains) == null && _rail.BaseDia.TryGetValue(t.From, out var fd))
                {
                    // 前運用の所定の列車を変更していれば、変えたものの「終点のあと」を差し替える
                    var turn = new DiaTurn("折返", t.Number, NormTime(t.Stops[0].Dep), "発");
                    if (changed.TryGetValue(t.From, out var ch)) changed[t.From] = ch.WithTurn(turn);
                    else replace.Add(WithTurn(fd, turn));
                }
            }
        }
        replace.AddRange(changed.Values);
        return (list, replace);
    }
}

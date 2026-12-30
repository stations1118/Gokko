using System.Text;
using System.Text.Json;

namespace Gokko.Server.Services;

/// <summary>
/// 日をまたぐ車両の運用。ロープレ時刻を2時間より前へ戻すか（20時→6時など）、時計が動いて0時を越えたあと3時になると次の日。同じ日のうちは、決めた車両（手で決めたものも）をそのまま使う。
///
/// ・Data/CarCycle.csv: 運用の輪。見出し「運行番号」「分類」「翌日の運行」「交換点」「1日の走行キロ（目安）」。
///   運行 N の編成は、次の日に「翌日の運行」へそのまま入る（駅で留置・路線の外・車庫で夜を越す、どれも同じ）。
///   交換点（○）の夜だけは、編成を江ノ原検車区に戻し、次の日の運行には車庫から編成を出し直す（2+4 も 2 と 4 に分けて戻す）。
///   代わりの組成（CarRules.csv の割合 0。ブツ4・ブツ6・長野区の代走）で走った運行は、交換点でなくても車庫で夜を越すときに戻し、ふだんの組成に戻す。
///   車庫から出す編成は、CarRules.csv のルーレットで組成を決め、走行キロのいちばん少ない編成から取る。
/// ・Data/CarInspect.csv: 検査。見出し「検査」「周期（日）」「抜ける日数」「前倒し（日）」「走行キロ（km）」。運転会用に周期を縮めてある。
///   周期は「○日以内」。車庫から出すときは、次に車庫へ戻る日までに周期を過ぎる編成を、ほかに出せる編成がある限り使わない。
///   列車検査は車庫で夜を越すときに済ませ、運用から抜けない。重要部検査・全般検査は、前の重要部検査・全般検査からの走行キロが上限に近づいたときも入場させる。
///   検査は、次の日に車庫から出す運行を埋めたあと、車庫に残った編成のうち日が来ているもの（月検査から「周期−前倒し」日・重要部検査・全般検査の予定の日）を入場させる。
///   周期に達した編成は、運用に出さずに、車庫で夜を越すときに必ず入場させる。
///   重要部検査と全般検査は交互に、重要部検査の周期ごとに来る（周期は出場した日から数える）。出場したあとは、試運転と車両部の承認が済むまで運用に戻さない（CarAssign.Depots.cs）。
///   試運転は、休車明けの編成も、車両部が充当した編成もない日は走らせない（司令が試運転を選べば、余った車両で走る）。
/// ・休車（CarAssign.Rest.cs）: 決めた日数だけ運用に入れず、その日数だけ月検査・重要部検査・全般検査の期限を延ばす。休車明けは、試運転が済むまで運用に戻さない。
/// ・Data/CarSpare.csv: 最低予備。見出し「表」「最低予備」。臨時列車には、車庫に残る編成がこの本数を下回るときは自動で入れない（手で決める）。
/// ・Data/CarDays.json: 日ごとの記録（何日目・その日の割り当て・手で決めたもの・編成ごとの走行キロと検査）。git には上げない。反映で消さない。
/// </summary>
public sealed partial class CarAssign
{
    public const string CycleFile = "CarCycle.csv";
    public const string InspectFile = "CarInspect.csv";
    public const string SpareFile = "CarSpare.csv";
    public const string DaysFile = "CarDays.json";
    /// <summary>前運用（留置になる列車の編成がそのまま出る臨時列車）の出るものの頭。同じ編成を2つの運行に出してよい。</summary>
    public const string FromPrevious = "前運用";
    private const string Depot = "江ノ原検車区";
    private const string TrialOff = "運休（走らない日）";
    private const string FromPlan = "車両部の計画";
    private const string FromWeek = "週予定";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Timer _timer;
    private DayState? _state;
    private DayTables _day = new();
    private DateTime _savedUtc;
    private List<string>? _pendingTrials; // 日が変わって決めた試運転（ロックの外で TrialsDecided に渡す）

    /// <summary>次の日の試運転を決めたとき（走らせる運行番号。空なら1本も出さない）。自動運転の列車に伝える。</summary>
    public event Action<IReadOnlyCollection<string>>? TrialsDecided;

    // ---- 記録の形（CarDays.json） ----
    internal sealed class DayState
    {
        public int Day { get; set; } = 1;
        /// <summary>検査の予定の版（InspectVersion）。古い記録にはないので 0 になり、検査の予定を振り直す。</summary>
        public int InspectVersion { get; set; }
        /// <summary>最後に見たロープレ時刻（"HH:mm:ss"）。これより2時間以上前に設定し直したら次の日。</summary>
        public string? LastGameTime { get; set; }
        /// <summary>時計が動いて0時を越え、まだ次の日にしていない（3時になったら次の日にする）。</summary>
        public bool PastMidnight { get; set; }
        /// <summary>夜のうちに［次の日へ］を押した。このあと0時を越えても、その夜の分はもう進めてある。</summary>
        public bool NightDone { get; set; }
        public Dictionary<string, DayRun> Today { get; set; } = new();
        /// <summary>手で決めたもの（運行番号 → 編成番号・「形式 N両」）。次の日に、実際に走った車両として輪へつなぐ。</summary>
        public Dictionary<string, List<string>> Manual { get; set; } = new();
        /// <summary>手で決めたのは誰か（運行番号 → 「車両部」。前の版の記録には「司令」もある）。</summary>
        public Dictionary<string, string> ManualBy { get; set; } = new();
        /// <summary>車両部の、次の日の計画（次の日の運行番号 → 編成番号・「形式 N両」）。車庫で夜を越す運行だけ。次の日になったら消す。</summary>
        public Dictionary<string, List<string>> Plan { get; set; } = new();
        /// <summary>車両部の週予定の差し替え（CarAssign.Week.cs）。その日になったら当て、過ぎた日のものは消す。</summary>
        public List<WeekChange> Week { get; set; } = new();
        /// <summary>車両部の週予定の確定の予定（ピン）。絶対の日 → 編成 → マスの字（運行番号・「月検査」「重要部検査」「全般検査」「修繕」「休車」「試運転」、予備は ""）。次に表を作るとき、できるかぎりこのとおりにする。</summary>
        public Dictionary<int, Dictionary<string, string>> WeekPlan { get; set; } = new();
        public Dictionary<string, SetState> Sets { get; set; } = new();
        public List<string> TrialsOn { get; set; } = new();
        /// <summary>今日の検査の回送（運行番号 → 充てた編成。CarAssign.Ferry.cs）。次の日になったら消す。</summary>
        public Dictionary<string, string> Ferries { get; set; } = new();
        /// <summary>江ノ原の試運転の予約（編成 → 日と運行。CarAssign.Booking.cs）。</summary>
        public Dictionary<string, TrialBooking> Bookings { get; set; } = new();
        /// <summary>検査の回送の予約（編成 → 日と運行。CarAssign.FerryBooking.cs）。</summary>
        public Dictionary<string, FerryBooking> FerryBookings { get; set; } = new();
        /// <summary>出庫の特発臨に充てた編成（CarAssign.Rinji.cs）。次の日になったら消す。</summary>
        public List<RinjiCars> Rinji { get; set; } = new();
        /// <summary>後運用の差し替えで運行番号が変わった列車 → その運行番号（CarAssign.Turns.cs）。次の日になったら消す。</summary>
        public Dictionary<string, string> Turns { get; set; } = new();
        /// <summary>入場・出場などの記録（新しいものが後ろ。古いものは消す）。</summary>
        public List<string> Log { get; set; } = new();
    }

    internal sealed class DayRun
    {
        public List<string> Parts { get; set; } = new();
        public string Outcome { get; set; } = "";
        /// <summary>前の日からのつながり（「運行78 から」「江ノ原検車区から」）。</summary>
        public string From { get; set; } = "";
    }

    internal sealed class SetState
    {
        public double Km { get; set; }
        /// <summary>最後に月検査（か重要部・全般検査）をした日。</summary>
        public int MonthlyDay { get; set; }
        /// <summary>次の重要部検査・全般検査の日。</summary>
        public int MajorDay { get; set; }
        public string MajorKind { get; set; } = Major;
        /// <summary>車庫から出られるようになる日（0 なら出られる）。</summary>
        public int OutUntil { get; set; }
        /// <summary>手で早めた検査（月検査・重要部検査・全般検査。空ならなし）。次に車庫で夜を越すときに入場する。</summary>
        public string? Early { get; set; }
        public string? OutReason { get; set; }
        /// <summary>最後に列車検査（か、それより大きい検査）をした日。</summary>
        public int DailyDay { get; set; }
        /// <summary>前の重要部検査・全般検査のときの走行キロ。</summary>
        public double MajorKm { get; set; }
        /// <summary>今の検査・修繕・休車に入った日。</summary>
        public int OutFrom { get; set; }
        /// <summary>最後に検査・修繕・休車から出場した日と、何から出場したか。</summary>
        public int BackDay { get; set; }
        public string? BackFrom { get; set; }
        /// <summary>修繕明け・重要部検査明け・全般検査明けの試運転に充当した運行と日（承認した当日まで使う）。</summary>
        public string? TrialUnyo { get; set; }
        public int TrialDay { get; set; }
        /// <summary>重要部・全般検査のあと、検車区の側の試運転を済ませて江ノ原に戻った（次の試運転は線区内）。</summary>
        public bool Returned { get; set; }
    }

    private const string Daily = "列車検査";
    private const string Monthly = "月検査";
    private const string Major = "重要部検査";
    private const string Overhaul = "全般検査";
    private const string Repair = "修繕";

    /// <summary>輪の1行。DepotNight は、その夜を車庫で越す（交換点でなくても、代わりの組成なら車庫で入れ替えられる）。</summary>
    internal sealed record CycleRow(string Unyo, string Kind, string Next, bool Exchange, double Km, bool DepotNight = false);
    /// <summary>Km は、日数より先にこの走行キロに達したら検査する上限（0 なら日数だけ）。</summary>
    internal sealed record InspectRule(int Period, int Out, int Early, double Km = 0);

    /// <summary>日をまたぐ運用の表。</summary>
    internal sealed class DayTables
    {
        public Dictionary<string, CycleRow> Cycle { get; } = new();
        public Dictionary<string, InspectRule> Inspect { get; } = new()
        {
            [Daily] = new(10, 0, 0), [Monthly] = new(30, 1, 6), [Major] = new(90, 14, 14, 300_000), [Overhaul] = new(180, 21, 0),
        };
        public Dictionary<string, int> Spare { get; } = new();
        public List<string> Problems { get; } = [];
        /// <summary>いちばん長い輪の日数（特急の14日など）。</summary>
        public int LongestRing { get; private set; } = 1;
        /// <summary>運行ごとの輪の日数（交換点から次に車庫へ戻るまで）。</summary>
        public Dictionary<string, int> RingLength { get; } = new();
        /// <summary>その運行に出した編成が、車庫へ戻るまでに外で越す夜の数（その日の夜に車庫へ戻るなら 0）。</summary>
        public int NightsAway(string? unyo)
        {
            var n = 0;
            for (var u = unyo; u != null && n < 100 && Cycle.TryGetValue(u, out var r) && r.Next.Length > 0 && !r.Exchange && !r.DepotNight; u = r.Next) n++;
            return n;
        }
        /// <summary>車庫を出てから戻るまでの、いちばん長い日数。</summary>
        public int LongestAway => Cycle.Count == 0 ? 1 : Cycle.Keys.Max(NightsAway) + 1;

        public static DayTables Load(string dataDir)
        {
            var t = new DayTables();
            foreach (var (row, c) in Tables.Read(dataDir, CycleFile, ["運行番号", "分類", "翌日の運行", "交換点", "1日の走行キロ（目安）", "つながり"], t.Problems))
            {
                if (Gokko.Common.Unyo.Normalize(c[0]) is not { } u) continue;
                var next = Gokko.Common.Unyo.Normalize(c[2]) ?? "";
                double.TryParse(c[4], out var km);
                t.Cycle[u] = new CycleRow(u, c[1], next, c[3].Length > 0, km, c[5].Contains("江原検") || c[5].Contains("車庫"));
            }
            foreach (var start in t.Cycle.Values.Where(r => r.Next.Length > 0))
            {
                var n = 1;
                for (var u = start.Next; u != start.Unyo && n < 100 && t.Cycle.TryGetValue(u, out var r) && r.Next.Length > 0; u = r.Next) n++;
                t.LongestRing = Math.Max(t.LongestRing, n);
                t.RingLength[start.Unyo] = n;
            }
            foreach (var r in t.Cycle.Values.Where(r => r.Next.Length > 0 && !t.Cycle.ContainsKey(r.Next)))
                t.Problems.Add($"{CycleFile}: 運行{r.Unyo} の翌日の運行 {r.Next} が表にありません");
            foreach (var (row, c) in Tables.Read(dataDir, InspectFile, ["検査", "周期（日）", "抜ける日数", "前倒し（日）", "走行キロ（km）"], t.Problems))
            {
                if (!int.TryParse(c[1], out var period) || period < 1 || !int.TryParse(c[2], out var outDays) || outDays < 0)
                { t.Problems.Add($"{InspectFile} {row}行目: 周期・抜ける日数が数字ではありません（読みません）"); continue; }
                int.TryParse(c[3], out var early);
                double.TryParse(c[4], out var limit);
                t.Inspect[c[0]] = new InspectRule(period, outDays, Math.Clamp(early, 0, period - 1), Math.Max(0, limit));
            }
            foreach (var (row, c) in Tables.Read(dataDir, SpareFile, ["表", "最低予備"], t.Problems))
                if (int.TryParse(c[1], out var n) && n >= 0) t.Spare[c[0]] = n;
                else t.Problems.Add($"{SpareFile} {row}行目: 最低予備「{c[1]}」が0以上の数字ではありません（読みません）");
            return t;
        }
    }

    // ---- 日の進め方 ----

    private int _dayChanges;

    /// <summary>起動してから日が変わった回数（次の日へ進んだ・1日目からやり直した）。日ごとに捨てるものがある所が、変わったかを見るのに使う。</summary>
    public int DayChanges
    {
        get
        {
            lock (_lock)
            {
                Refresh();
                return _dayChanges;
            }
        }
    }

    private void OnClockChanged()
    {
        lock (_lock) Refresh();
        FlushTrials();
    }

    /// <summary>1分ごとに、今のロープレ時刻を記録し、0時を越えて3時になったら次の日にする（記録は、サーバーを起動し直したあとでも次の日を見分けるため）。</summary>
    public void Tick()
    {
        try
        {
            lock (_lock)
            {
                Refresh();
                if (_state == null || _clock.Now is not { } now) return;
                if (_clock.Generation != _generation) return; // 読んでいる間に時刻を設定した: 次の Refresh で見る
                var before = _state.PastMidnight;
                var next = DayTurned(now, set: false);
                _state.LastGameTime = now.ToString(@"hh\:mm\:ss");
                if (next) Proceed();
                else if (_state.PastMidnight != before) Save();
                if (DateTime.UtcNow - _savedUtc > TimeSpan.FromMinutes(10)) Save();
            }
            FlushTrials();
        }
        catch (Exception ex) { _log?.LogWarning(ex, "車両の割り当て: 時刻を覚えられませんでした"); }
    }

    private static readonly TimeSpan DayStart = TimeSpan.FromHours(3); // 終電のあと。0時を越えた日は、ここで次の日にする
    private static readonly TimeSpan Evening = TimeSpan.FromHours(20); // 0時を越えたあとにこれ以降へ戻したら、同じ日の夜に戻したものとする

    /// <summary>
    /// 前に見た時刻（LastGameTime）から now になって、次の日にするか（_lock の中で）。set は、時計が動いたのではなく時刻を設定し直したとき。
    /// ・設定し直したとき: 2時間より前へ戻したら次の日。0時を越えたあとなら、3時以降にしたら次の日（夜の時刻に戻したら同じ日のまま）
    /// ・時計が動いたとき: 0時を越えたことを記録し、3時になったら次の日
    /// </summary>
    private bool DayTurned(TimeSpan now, bool set)
    {
        var st = _state!;
        if (!TimeSpan.TryParse(st.LastGameTime, out var last)) return false;
        if (set)
        {
            if (now >= DayStart && now < Evening) st.NightDone = false;
            if (!st.PastMidnight) return now < last - TimeSpan.FromHours(2);
            if (now < DayStart) return false;
            st.PastMidnight = false;
            return now < Evening;
        }
        // 0時を越えると、時刻が大きく戻る（PC の時計合わせによる少しの戻りは数えない）
        if (now < last - TimeSpan.FromHours(12))
        {
            if (st.NightDone) st.NightDone = false;
            else st.PastMidnight = true;
        }
        if (!st.PastMidnight || now < DayStart) return false;
        st.PastMidnight = false;
        return true;
    }

    private void FlushTrials()
    {
        List<string>? trials;
        lock (_lock) { trials = _pendingTrials; _pendingTrials = null; }
        if (trials != null) TrialsDecided?.Invoke(trials);
    }

    /// <summary>起動したとき: 記録を読み、その日の試運転を返す（自動運転の列車に伝える）。</summary>
    public IReadOnlyCollection<string> Start()
    {
        lock (_lock)
        {
            Refresh();
            _pendingTrials = null;
            SyncFerries();
            return _state!.TrialsOn.ToList();
        }
    }

    /// <summary>ロープレ時刻が変わったら、表を読み直し、日をまたいだら次の日にする（_lock の中で）。</summary>
    private void Refresh()
    {
        var generation = _clock.Generation;
        if (generation == _generation && _state != null) { CheckFerryBookings(); return; }
        _generation = generation;
        _tables = Tables.Load(_dataDir);
        _naganoSets = NaganoNames().SelectMany(t => _tables.Sets.GetValueOrDefault(t) ?? []).Select(p => p.Set!).ToHashSet();
        _day = DayTables.Load(_dataDir);
        var problems = new List<string>();
        var advanced = false;
        _state ??= LoadState();
        if (_state is { InspectVersion: < CurrentInspect }) ResetInspections();
        var now = _clock.Now;
        if (_state == null)
        {
            _state = new DayState { InspectVersion = CurrentInspect };
            _log?.LogInformation("車両の割り当て: {File} がないので、1日目から始めます", DaysFile);
        }
        else if (now is { } n && DayTurned(n, set: generation != _clock.ResumedGeneration))
        {
            Advance(problems);
            advanced = true;
        }
        Fixup(problems);
        InspectLeftover();
        if (now is { } t) _state.LastGameTime = t.ToString(@"hh\:mm\:ss");
        Build();
        Save();
        if (advanced) ApplyBookings();
        _problems = [.. _tables.Problems, .. _day.Problems, .. problems];
        _decidedUtc = DateTime.UtcNow;
        _decidedGameTime = _clock.NowText;
        CheckFerryBookings();
        if (advanced) PinWeek();
    }

    /// <summary>日が進んだあと、週予定の明日〜6日後を確定の予定（ピン）として記録する（_lock の中で）。</summary>
    private void PinWeek()
    {
        try { WritePins(); }
        catch (Exception ex) { _log?.LogWarning(ex, "車両の割り当て: 週予定を記録できませんでした"); }
    }

    /// <summary>司令用管理画面の［次の日へ］。</summary>
    public void NextDay()
    {
        lock (_lock)
        {
            Refresh();
            if (_clock.Now is { } now) _state!.LastGameTime = now.ToString(@"hh\:mm\:ss"); // 0時を越えた直後（次の Tick の前）に押しても、その0時越えをあとで数えない
            Proceed();
            if (_clock.Now >= Evening) { _state!.NightDone = true; Save(); }
        }
        FlushTrials();
    }

    /// <summary>時刻の設定によらずに次の日にする（_lock の中で、Refresh のあと。このあと FlushTrials を呼ぶ）。</summary>
    private void Proceed()
    {
        var problems = new List<string>();
        Advance(problems);
        Fixup(problems);
        InspectLeftover();
        Build();
        Save();
        ApplyBookings();
        _problems = [.. _tables.Problems, .. _day.Problems, .. problems];
        PinWeek();
    }

    /// <summary>司令用管理画面の［1日目からやり直す］。走行キロ・検査の予定も決め直す。</summary>
    public void ResetDays()
    {
        List<string> gone;
        lock (_lock)
        {
            Refresh();
            EndRinji(_state!);
            gone = [.. _rail.Ferries.Where(f => _state!.Ferries.ContainsKey(f.Unyo)).SelectMany(f => f.Numbers)];
            _state = new DayState { InspectVersion = CurrentInspect, LastGameTime = _clock.Now?.ToString(@"hh\:mm\:ss"), TrialsOn = [] };
            _dayChanges++;
            SyncFerries();
            var problems = new List<string>();
            Fixup(problems);
            Build();
            Save();
            _problems = [.. _tables.Problems, .. _day.Problems, .. problems];
            _pendingTrials = [];
        }
        if (gone.Count > 0) FerryCanceled?.Invoke(gone);
        FlushTrials();
    }

    /// <summary>
    /// 修繕（車両故障など）: その編成を、今日から days 日のあいだ車庫から出さない（0 なら修繕を取り消す）。
    /// 今日走っている運行はそのまま（当日運用で差し替える）。次の日には、その運行の輪に車庫から別の編成を出す。
    /// </summary>
    public string? SetRepair(string? set, int days)
    {
        lock (_lock)
        {
            Refresh();
            var id = AllSets().FirstOrDefault(p => string.Equals(p.Set, set?.Trim(), StringComparison.OrdinalIgnoreCase))?.Set;
            if (id == null) return $"「{set}」は編成の表にない編成番号です";
            var s = S(id);
            if (days <= 0)
            {
                if (s.OutReason != Repair) return $"{id} は修繕中ではありません";
                s.OutUntil = 0; s.OutReason = null;
                Note($"{id} の修繕を取り消し");
            }
            else
            {
                if (s.OutUntil > 0 && s.OutReason != Repair) return $"{id} は{StateText(s.OutReason)}です";
                if (s.OutUntil == 0) s.OutFrom = _state!.Day;
                s.OutUntil = _state!.Day + Math.Min(days, 60) + 1;
                s.OutReason = Repair;
                Note($"{id} を修繕（{days}日）");
            }
            Save();
            return null;
        }
    }

    /// <summary>次の日にする（_lock の中で）。</summary>
    private void Advance(List<string> problems)
    {
        var st = _state!;
        var newDay = st.Day + 1;
        (st.PastMidnight, st.NightDone) = (false, false);
        _dayChanges++;
        _returnLap.Clear();
        var random = Rng;
        // 週予定（確定の予定）の明日の分を先に作る（状態を変える前）。次の日の輪の運行・検査の入場は、この予定のとおりにする
        WeekInternals? wk = null;
        try { var w1 = new WeekInternals(); BuildWeek(w1); wk = w1; }
        catch (Exception ex) { _log?.LogWarning(ex, "車両の割り当て: 週予定を作れませんでした（明日の運行は車庫からの出庫で決めます）"); }
        // 走行キロ（その日に走った運行の目安を、編成ごとに足す。併結の 30・32 は、併結の分も入れてある）
        AddKm();
        var trialDone = TrialDone();
        var eff = Night(); // 特発臨で入れ替えた運行は、入れ替えたあとの編成をつなぐ（外した編成は車庫に戻っている）
        var swaps = Swaps();
        var moves = Moves(); // eff と swaps は行き先の運行番号で引く。手で決めた車両などは、今走っている運行番号（SourceOf）で引く
        var next = new Dictionary<string, DayRun>();
        var used = new HashSet<string>();
        if (wk != null)
        {
            // 次の日の輪の運行（前の日の運行から・車庫から・車両部の計画・週予定の差し替え）。当てられなかった計画・差し替えはやめた記録を残す
            foreach (var (u, sets) in wk.Runs[1].OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
            {
                var (kind, prev) = wk.Src[1].GetValueOrDefault(u, ("depot", ""));
                if (kind == "chain" && sets.Count == 0) continue; // 編成番号のない車両だけの運行は、下でつなぐ
                DayRun run;
                if (kind == "chain")
                {
                    var was = eff.GetValueOrDefault(prev);
                    var tokens = was != null && was.Where(p => p.Set != null).Select(p => p.Set!).SequenceEqual(sets) ? Tokens(was) : sets.ToList();
                    run = new DayRun { Parts = tokens, Outcome = swaps.TryGetValue(prev, out var sw) ? $"{RinjiPrefix}{sw.Number} で交換" : (_manual.GetValueOrDefault(SourceOf(prev, moves)) ?? _byUnyo.GetValueOrDefault(SourceOf(prev, moves)))?.Outcome ?? "", From = $"運行{prev} から" };
                }
                else if (kind == "plan") run = new DayRun { Parts = st.Plan[u].ToList(), Outcome = FromPlan, From = $"{FromPlan}（車庫で交換）" };
                else if (kind == "week") run = new DayRun { Parts = sets.ToList(), From = $"{FromWeek}（車庫で交換）" };
                else
                {
                    var fromRow = _day.Cycle.Values.FirstOrDefault(c => c.Next == u);
                    run = new DayRun { Parts = sets.ToList(), From = fromRow?.Exchange == true ? $"{Depot}から（交換）" : $"{Depot}から" };
                }
                next[u] = run;
                used.UnionWith(sets);
            }
            foreach (var (u, sets) in wk.BadPlan)
                Note($"{newDay}日目: 運行{u} の計画（{string.Join("+", sets)}）は、検査・修繕・休車で出せないのでやめた", newDay);
            foreach (var (w, why) in wk.BadWeek)
            {
                Note($"{newDay}日目: 週予定の{w.Set}（{(w.Unyo.Length == 0 ? "予備に回す" : $"運行{w.Unyo} に充てる")}）は、{why}やめた", newDay);
                st.Week.Remove(w);
            }
            foreach (var w in st.Week.Where(w => w.Day == newDay))
                Note(w.Unyo.Length == 0 ? $"{newDay}日目: {w.Set} を予備に回す（週予定）" : $"{newDay}日目: 運行{w.Unyo} に {w.Set} を充てる（週予定）", newDay);
        }
        // 形式と両数だけで走っている運行（編成番号のない車両）は、今までどおり次の日へつなぐ
        foreach (var (u, parts) in eff.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
        {
            if (!_day.Cycle.TryGetValue(u, out var c) || c.Next.Length == 0 || parts.Count == 0 || parts.Any(p => p.Set != null) || next.ContainsKey(c.Next) || c.Exchange) continue;
            if (c.DepotNight && (swaps.ContainsKey(u) || IsFallback(SourceOf(u, moves)))) continue;
            if (c.DepotNight && parts.Any(p => (p.Model == ExpressModel) != (TableOf(c.Next) == ExpressTable))) continue; // 手で入れた特急と一般の相互の充当は、車庫で夜を越すところでやめる
            if (c.DepotNight && LooseOff(parts, u, moves)) continue; // 手で入れた長野車も同じ
            next[c.Next] = new DayRun { Parts = Tokens(parts), Outcome = swaps.TryGetValue(u, out var sw) ? $"{RinjiPrefix}{sw.Number} で交換" : (_manual.GetValueOrDefault(SourceOf(u, moves)) ?? _byUnyo.GetValueOrDefault(SourceOf(u, moves)))?.Outcome ?? "", From = $"運行{u} から" };
        }
        st.Week.RemoveAll(w => w.Day < newDay);
        st.Plan.Clear();
        // 検査・修繕から戻る
        var waiting = new List<string>(); // 休車明けの試運転を待つ編成
        st.Ferries.Clear();
        st.TrialsOn = []; // 回送を充てるときに、前の日の試運転を重なりに数えない
        _pendingTrials = [];
        foreach (var (id, s) in st.Sets.Where(kv => kv.Value.OutUntil > 0).OrderBy(kv => !BookedBy(kv.Key, newDay)).ThenBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (s.OutUntil > newDay)
            {
                if (s.OutReason == Rest) { s.MonthlyDay++; s.MajorDay++; } // 休車にした日の分だけ、検査の期限を延ばす
                continue;
            }
            if (s.OutReason == Rest || s.OutReason == Trial && !trialDone.Contains(id))
            {
                if (s.OutReason == Rest)
                {
                    (s.BackDay, s.BackFrom) = (newDay, Rest);
                    Note($"{newDay}日目: {id} の休車が明けた（試運転が済むまで運用に入れない）", newDay);
                }
                s.OutReason = Trial;
                s.OutUntil = newDay + 1;
                waiting.Add(id);
                continue;
            }
            if (IsWait(s.OutReason) || s.OutReason == Approval) { s.OutUntil = newDay + 1; continue; } // 試運転の充当・承認を待つ
            if (s.OutReason == SendRun) { EnterInspection(id, newDay, true, arrived: true); continue; }
            if (s.OutReason == SendWait)
            {
                if (FerryCount(true) == 0) EnterInspection(id, newDay, true, arrived: true);
                else if (!AutoFerry(id, s, true, newDay)) s.OutUntil = newDay + 1;
                continue;
            }
            // 返却: 回送に充てた翌日に江ノ原へ戻る。回送が1本もなければ、次の日に戻ったものとする
            if (s.OutReason == ReturnRun || s.OutReason == ReturnWait && FerryCount(false) == 0) { ArriveHome(id, s, newDay); continue; }
            if (s.OutReason == ReturnWait)
            {
                if (!AutoFerry(id, s, false, newDay)) s.OutUntil = newDay + 1;
                continue;
            }
            // 修繕のあいだに重要部・全般検査の日が来ていれば、続けて入場する（試運転は出場のあとの1回）
            if (s.OutReason == Repair && (s.MajorDay <= newDay || s.Early is Major or Overhaul))
            {
                EnterInspection(id, newDay, true);
                continue;
            }
            if (s.OutReason == Repair)
            {
                (s.BackDay, s.BackFrom) = (newDay, Repair);
                s.OutReason = WaitAfter(Repair);
                s.OutUntil = newDay + 1;
                Note($"{newDay}日目: {id} の修繕が終わる（{s.OutReason}）", newDay);
                continue;
            }
            if (s.OutReason is Major or Overhaul)
            {
                (s.BackDay, s.BackFrom) = (newDay, s.OutReason);
                s.OutReason = WaitAfter(s.OutReason);
                s.OutUntil = newDay + 1;
                Note($"{newDay}日目: {id} が{s.BackFrom}を終えて{ShopOf(id)}を出場し、{HomeOf(id)}に戻る（{s.OutReason}）", newDay);
                continue;
            }
            if (s.OutReason == Trial) Note($"{newDay}日目: {id} が試運転を終えて運用に戻る", newDay);
            else
            {
                (s.BackDay, s.BackFrom) = (newDay, s.OutReason);
                Note($"{newDay}日目: {id} が{s.OutReason}から戻る", newDay);
            }
            s.OutUntil = 0; s.OutReason = null;
        }
        // 検査: 週予定が、明日に入場させる編成（周期を過ぎたもの・前に決めた表で入るもの・日が来ているもの）を決めてある。そのとおりに入れる。
        // 念のため、予定にない周期切れがあればここで入場させる。日が来ているだけの編成は予定が決めるので、InspectLeftover は何もしない
        _inspectDay = wk == null ? newDay : 0; // 週予定を作れなかった日は、今までどおり車庫に残った編成から入場させる
        _started = new();
        if (wk != null)
            foreach (var (id, big) in wk.Enter[1].Where(e => !used.Contains(e.Set) && S(e.Set).OutUntil == 0))
                EnterInspection(id, newDay, big);
        StartInspections(newDay, used, must: true);
        // 試運転: 休車明けの編成は、どの形式も1本ずつ別の運行で走らせる（運行が足りなければ次の日）。
        // 修繕明け・重要部検査明け・全般検査明けの編成は、車両部が当日に充当する（SetTrial）
        // 予約のある運行は、予約の編成が走る
        var trialUnyos = _rail.TrialUnyos().Where(t => !st.Ferries.Keys.Any(f => _rail.DepotClash(t, f))
            && !st.Bookings.Values.Any(b => b.Dropped.Length == 0 && b.Day == newDay && b.Unyo == t)).ToList();
        st.TrialsOn = [];
        foreach (var id in TrialSets(waiting, trialUnyos))
        {
            var u = trialUnyos[random.Next(trialUnyos.Count)];
            trialUnyos.Remove(u);
            next[u] = new DayRun { Parts = [id], Outcome = "休車明け", From = "出場" };
            used.Add(id);
            st.TrialsOn.Add(u);
        }
        _dailyDay = newDay;
        _outside = eff.Where(kv => _day.NightsAway(kv.Key) > 0).SelectMany(kv => kv.Value).Where(p => p.Set != null).Select(p => p.Set!).ToHashSet();
        st.Today = next;
        st.Manual.Clear();
        st.ManualBy.Clear();
        EndRinji(st);
        st.Day = newDay;
        SyncFerries();
        _manual = new();
        MajorByKm(newDay + 1); // 次の週予定から、その日に入場するものとして扱う
        _pendingTrials = st.TrialsOn.ToList();
        Note($"{newDay}日目", newDay);
        _log?.LogInformation("車両の割り当て: {Day}日目にしました（試運転 {Trials}）", newDay, st.TrialsOn.Count > 0 ? string.Join("・", st.TrialsOn) : "なし");
    }

    private int _dailyDay; // 列車検査を見る日（InspectDaily。0 ならなし）
    private HashSet<string> _outside = new(); // 前の夜を車庫の外で越した編成
    private int _inspectDay; // 日が来ているだけの編成を入場させる日（InspectLeftover。0 ならなし）
    private readonly Dictionary<string, int> _returnLap = new(); // 交換点で車庫に戻った編成 → その輪の日数（月検査の前倒しの幅に使う）
    private Dictionary<string, int> _started = new(); // その日に入場させた本数（表ごと。重要部・全般検査は 表#major）

    /// <summary>重要部・全般検査か月検査の日が来ているか（前倒しの幅に入ったか）。</summary>
    private bool Due(string id, int day)
    {
        var s = S(id);
        var mr = _day.Inspect.GetValueOrDefault(Monthly);
        var monthlyDue = mr != null && day - s.MonthlyDay >= mr.Period - Math.Max(mr.Early, _returnLap.GetValueOrDefault(id));
        if (SendBookDay(id) is > 0 and var booked) return day >= booked || monthlyDue; // 送り込みを予約した編成は、予約の日まで入れない
        return s.MajorDay - MajorEarly <= day || monthlyDue;
    }

    /// <summary>重要部・全般検査を、車庫に余っているときに早く入れてよい日数。</summary>
    private int MajorEarly => _day.Inspect.GetValueOrDefault(Major)?.Early ?? 0;

    /// <summary>検査の周期に達したか。</summary>
    private bool Must(string id, int day)
    {
        var s = S(id);
        var mr = _day.Inspect.GetValueOrDefault(Monthly);
        var monthlyMust = mr != null && day - s.MonthlyDay >= mr.Period;
        if (SendBookDay(id) is > 0 and var booked) return day >= booked || monthlyMust;
        return !string.IsNullOrEmpty(s.Early) || s.MajorDay <= day + Math.Min(1, FerryCount(true)) || monthlyMust;
    }

    /// <summary>1本を検査に入場させる（重要部・全般検査の日が来ていたか、早めたのが重要部・全般検査ならそれ、そうでなければ月検査。big は、週予定でどちらに入れると決めたか）。</summary>
    private void ArriveHome(string id, SetState s, int day)
    {
        (s.OutReason, s.OutUntil, s.Returned) = (WaitHome, day + 1, true);
        Note($"{day}日目: {id} が{ShopOf(id)}から{Depot}に戻る（{WaitHome}）", day);
    }

    private void EnterInspection(string id, int day, bool? big = null, bool arrived = false)
    {
        var s = S(id);
        var majorRule = _day.Inspect.GetValueOrDefault(Major) ?? new(90, 14, 14);
        var major = big ?? (s.MajorDay - MajorEarly <= day && s.Early != Monthly || s.Early is Major or Overhaul);
        if (SendBookDay(id) is > 0 and var booked) major = day >= booked;
        // 送り込みの回送があるときは、回送に充てた翌日に入場する。空きがなければ次の日（車庫の外で作業中だった編成は、待ちにする）
        if (major && !arrived && FerryCount(true) > 0)
        {
            if (!AutoFerry(id, s, true, day) && s.OutUntil > 0) (s.OutReason, s.OutUntil) = (SendWait, day + 1);
            return;
        }
        s.OutFrom = s.DailyDay = day; // 大きい検査は、列車検査を兼ねる
        s.Returned = false;
        if (major)
        {
            var rule = _day.Inspect.GetValueOrDefault(s.MajorKind) ?? majorRule;
            s.OutUntil = day + Math.Max(1, rule.Out);
            s.OutReason = s.MajorKind;
            s.MonthlyDay = s.DailyDay = s.OutUntil; // どの検査の周期も、出場した日から数える
            s.MajorDay = s.OutUntil + majorRule.Period;
            s.MajorKm = s.Km;
            s.MajorKind = s.MajorKind == Major ? Overhaul : Major;
            s.Early = null;
            Note($"{day}日目: {id} が{s.OutReason}で{ShopOf(id)}に入場（{rule.Out}日）", day);
        }
        else if (_day.Inspect.GetValueOrDefault(Monthly) is { } mr)
        {
            s.OutUntil = day + Math.Max(1, mr.Out);
            s.OutReason = Monthly;
            s.MonthlyDay = day;
            if (s.Early == Monthly) Note($"{day}日目: {id} が月検査に入場（早めた）", day);
            s.Early = null;
        }
    }

    /// <summary>
    /// 車庫にいる編成（busy・検査中のものを除く）を、検査に入場させる。must なら周期を過ぎたものだけ（本数の上限なし）、
    /// そうでなければ日が来ているもの（同じ表から1日に入れる本数は、重要部・全般検査は1本、月検査は6本に1本まで）。
    /// </summary>
    private void StartInspections(int day, IEnumerable<string> busy, bool must)
    {
        var busySet = busy.ToHashSet();
        var pools = _tables.Sets.SelectMany(kv => kv.Value.Select(p => (Pool: kv.Key, p.Set))).Where(x => x.Set != null).ToDictionary(x => x.Set!, x => x.Pool);
        var depot = pools.Keys.Where(id => !busySet.Contains(id) && S(id).OutUntil == 0 && (must ? Must(id, day) : Due(id, day))).ToList();
        foreach (var id in depot.Where(id => S(id).MajorDay - MajorEarly <= day && S(id).Early != Monthly || S(id).Early is Major or Overhaul).OrderBy(id => S(id).MajorDay).ToList())
        {
            var key = pools[id] + "#major";
            if (!must && _started.GetValueOrDefault(key) >= 1) continue;
            _started[key] = _started.GetValueOrDefault(key) + 1;
            EnterInspection(id, day);
            depot.Remove(id);
        }
        if (!_day.Inspect.ContainsKey(Monthly)) return;
        foreach (var id in depot.Where(id => S(id).OutUntil == 0 && (must || Due(id, day))).OrderBy(id => S(id).MonthlyDay))
        {
            var pool = pools[id];
            var limit = Math.Max(1, (int)Math.Ceiling(_tables.Sets[pool].Count / 6.0));
            if (!must && _started.GetValueOrDefault(pool) >= limit) continue;
            _started[pool] = _started.GetValueOrDefault(pool) + 1;
            EnterInspection(id, day);
        }
    }

    /// <summary>次の日の運行を埋めたあと: 車庫に残った編成のうち、検査の日が来ているものを入場させる（_lock の中で。Fixup のあと）。</summary>
    private void InspectLeftover()
    {
        var st = _state!;
        InspectDaily();
        if (_inspectDay != st.Day) return;
        _inspectDay = 0;
        var busy = st.Today.Values.SelectMany(r => r.Parts).Concat(st.Manual.Values.SelectMany(m => m));
        StartInspections(st.Day, busy, must: false);
        _returnLap.Clear();
    }

    /// <summary>その日の割り当てに足りない所を埋める（1日目・表を変えたとき・交換点の次の日）。輪の運行は車庫から、ほかはルーレットで。</summary>
    private void Fixup(List<string> problems)
    {
        var st = _state!;
        var random = Rng;
        // 編成の表にある編成だけ（新しい編成は、走行キロ・検査の予定を散らして足す）
        var all = AllSets().Select(p => p.Set!).ToHashSet();
        foreach (var id in st.Sets.Keys.Where(id => !all.Contains(id)).ToList()) st.Sets.Remove(id);
        AddSets(all.Where(id => !st.Sets.ContainsKey(id)), random);
        var unyos = _rail.BaseDia.Values.Select(d => d.Unyo).OfType<string>().ToHashSet();
        var trials = _rail.TrialUnyos().ToHashSet();
        // 表にない編成・2回出ている編成を外す（その運行は決め直し）
        var seen = new HashSet<string>();
        var live = LiveUnyos();
        foreach (var (u, run) in st.Today.OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer).ToList())
        {
            var parts = Parse(run.Parts);
            var sets = parts?.Where(p => p.Set != null).Select(p => p.Set!).ToList();
            if (parts == null || !live.Contains(u)) { st.Today.Remove(u); continue; }
            if (run.Outcome.StartsWith(FromPrevious)) continue; // 前運用の臨時列車は、前の列車と同じ編成
            if (sets!.Any(seen.Contains)) { st.Today.Remove(u); continue; }
            seen.UnionWith(sets!);
        }
        foreach (var (u, m) in st.Manual.ToList())
            if (Parse(m) == null) st.Manual.Remove(u);
        var unavailable = seen.Concat(st.Manual.Values.SelectMany(m => m)).Concat(st.Sets.Where(kv => kv.Value.OutUntil > 0).Select(kv => kv.Key)).ToHashSet();
        // 週予定で予備に回した編成は、その日だけ車庫から出さない
        foreach (var w in st.Week.Where(w => w.Day == st.Day && w.Unyo.Length == 0)) unavailable.Add(w.Set);
        var ring = unyos.Where(u => _day.Cycle.TryGetValue(u, out var c) && c.Next.Length > 0 && !st.Today.ContainsKey(u)).ToList();
        if (ring.Count > 0)
        {
            // 検査の日が来ている編成は、ほかに出せる編成がないときだけ使う（車庫に残れば、その日に入場する）。
            // 次に車庫へ戻る前（いちばん長い輪の日数のうち）に月検査の周期を過ぎてしまう編成も、後回しにする
            var mr = _day.Inspect.GetValueOrDefault(Monthly);
            var lap = _day.LongestRing;
            var (got, probs) = Decide(_tables, ring, random, unavailable, id =>
                S(id).Km + (Due(id, st.Day) ? 1e9 : mr != null && st.Day - S(id).MonthlyDay + lap >= mr.Period ? 1e6 : 0));
            problems.AddRange(probs);
            foreach (var (u, a) in got)
            {
                var prev = _day.Cycle.Values.FirstOrDefault(c => c.Next == u);
                st.Today[u] = new DayRun { Parts = Tokens(a.Parts), Outcome = a.Outcome, From = prev?.Exchange == true ? $"{Depot}から（交換）" : $"{Depot}から" };
                unavailable.UnionWith(a.Parts.Where(p => p.Set != null).Select(p => p.Set!));
            }
            if (_dailyDay == st.Day) // 日が進んだとき（どの編成も、まだ走っていない）
                foreach (var u in ring.Where(u => st.Today[u].Parts.Count == 0))
                    if (Borrow(u, unavailable, random)) problems.RemoveAll(x => x.StartsWith($"運行{u}: "));
        }
        foreach (var u in trials.Where(u => !st.Today.ContainsKey(u)))
            st.Today[u] = new DayRun { Outcome = TrialOff };
        var rest = unyos.Where(u => !st.Today.ContainsKey(u) && !trials.Contains(u)).ToList();
        if (rest.Count > 0)
        {
            var (got, probs) = Decide(_tables, rest, random, unavailable);
            problems.AddRange(probs);
            foreach (var (u, a) in got) st.Today[u] = new DayRun { Parts = Tokens(a.Parts), Outcome = a.Outcome };
        }
    }


    /// <summary>
    /// 車両が足りない運行に、前の夜を車庫で越したほかの運行の編成を回す（回した運行は、ブツ4・長野車の代走などの代わりの組成で埋まるときだけ）。
    /// 車両部の計画・週予定で決めた運行からは回さない。返すのは、埋まったか。
    /// </summary>
    private bool Borrow(string u, HashSet<string> unavailable, Random random)
    {
        var st = _state!;
        bool Lendable(string v, DayRun run) => v != u && run.Parts.Count > 0 && _day.Cycle.GetValueOrDefault(v) is { Next.Length: > 0 }
            && _day.Cycle.Values.FirstOrDefault(c => c.Next == v) is { } prev && (prev.Exchange || prev.DepotNight)
            && !run.From.StartsWith("車両部の計画") && !run.From.StartsWith("週予定") && Parse(run.Parts)?.All(p => p.Set != null) == true;
        foreach (var (v, run) in st.Today.Where(kv => Lendable(kv.Key, kv.Value)).OrderBy(_ => random.Next()).ToList())
        {
            var busy = unavailable.Except(run.Parts).ToHashSet();
            // 次に車庫へ戻る日までに検査の期限が来る編成は、できるだけ使わない
            var away = Math.Max(_day.NightsAway(u), _day.NightsAway(v));
            var (got, _) = Decide(_tables, [u, v], random, busy, id => S(id).Km + (Must(id, st.Day + away) ? 1e9 : 0));
            if (new[] { u, v }.Any(x => !got.TryGetValue(x, out var a) || a.Parts.Count == 0 || a.Parts.Any(p => p.Set != null && Must(p.Set, st.Day + _day.NightsAway(x))))) continue;
            foreach (var x in new[] { u, v })
                st.Today[x] = new DayRun { Parts = Tokens(got[x].Parts), Outcome = got[x].Outcome, From = $"{Depot}から" };
            unavailable.ExceptWith(run.Parts);
            unavailable.UnionWith(got.Values.SelectMany(a => a.Parts).Where(p => p.Set != null).Select(p => p.Set!));
            return true;
        }
        return false;
    }

    /// <summary>その日の割り当て（記録）から、画面・乗務員に見せる割り当てを作る。</summary>
    private void Build()
    {
        var st = _state!;
        _byUnyo = new();
        foreach (var (u, run) in st.Today)
            if (Parse(run.Parts) is { } parts)
                _byUnyo[u] = new CarAssignment(u, TableOf(u), parts.Count == 0 && run.Outcome.Length == 0 ? "車両が足りません" : run.Outcome, parts);
        _manual = new();
        foreach (var (u, m) in st.Manual)
            if (Parse(m) is { } parts)
                _manual[u] = new CarAssignment(u, TableOf(u), st.ManualBy.GetValueOrDefault(u, ByDispatcher) is var by && by != ByDispatcher ? $"{by}が決めた" : "手で決めた", parts) { Manual = true };
    }

    /// <summary>その日の運行が、代わりの組成（CarRules.csv の割合 0）で走っているか。手で決めたものは入れ替えない。</summary>
    private bool IsFallback(string u)
    {
        if (_manual.ContainsKey(u) || _byUnyo.GetValueOrDefault(u) is not { } a) return false;
        var first = a.Outcome.Split(" → ")[0];
        return _tables.Rules.TryGetValue(a.Table, out var list) && list.Any(o => o.Name == first && o.Weight == 0);
    }

    /// <summary>その運行の車両を人が決めたか（手で決めた・車両部の計画・特発臨や差し替え。次の日へつないだものも）。</summary>
    private bool ByHand(string u) => _manual.ContainsKey(u)
        || _byUnyo.GetValueOrDefault(u)?.Outcome is { } o && (o == FromPlan || o.EndsWith("決めた") || o.EndsWith("で交換"));

    private string TableOf(string u) => _tables.Unyo.FirstOrDefault(x => Matches(x.Pattern, u)).Table ?? "臨時";

    /// <summary>
    /// 司令が試運転を選んだのに車両がない運行・臨時列車の運行に、車両を入れる（_lock の中で。Refresh のあと）。
    /// 臨時列車は、前運用（留置になる列車の編成がそのまま出る）ならその編成、ほかは車庫の予備から（最低予備は残す）。
    /// </summary>
    private void EnsureExtra()
    {
        var st = _state!;
        var changed = false;
        var random = Rng;
        var trials = (_pendingTrials ?? _rail.TrialsOn).Where(u => !_manual.ContainsKey(u) && (!_byUnyo.TryGetValue(u, out var a) || a.Parts.Count == 0)).ToList();
        // 臨時列車（所定のダイヤにない列車）の運行番号
        var extra = _rail.Dia.Count == _rail.BaseDia.Count ? []
            : _rail.Dia.Values.Where(d => d.Unyo != null && !_rail.BaseDia.ContainsKey(d.Number) && !RailData.IsTrial(d) && !_rail.IsFerry(d))
                .GroupBy(d => d.Unyo!).Where(g => !st.Today.ContainsKey(g.Key) && !_manual.ContainsKey(g.Key) && !_rail.BaseDia.Values.Any(b => b.Unyo == g.Key)).ToList();
        if (trials.Count == 0 && extra.Count == 0) return;
        var busy = Effective().Values.SelectMany(p => p).Where(p => p.Set != null).Select(p => p.Set!).Concat(st.Rinji.SelectMany(r => r.Parts))
            .Concat(st.Sets.Where(kv => kv.Value.OutUntil > 0).Select(kv => kv.Key)).ToHashSet();
        foreach (var u in trials)
        {
            var (got, _) = Decide(_tables, [u], random, busy, id => S(id).Km);
            if (!got.TryGetValue(u, out var a) || a.Parts.Count == 0) continue;
            st.Today[u] = new DayRun { Parts = Tokens(a.Parts), Outcome = "司令が走らせる（" + a.Outcome + "）", From = $"{Depot}から" };
            busy.UnionWith(a.Parts.Where(p => p.Set != null).Select(p => p.Set!));
            changed = true;
        }
        foreach (var g in extra)
        {
            var first = g.OrderBy(d => d.Stops.FirstOrDefault()?.Dep ?? d.Stops.FirstOrDefault()?.Arr ?? "99", StringComparer.Ordinal).First();
            var prev = _rail.Dia.Values.FirstOrDefault(d => d.Unyo != null && d.Unyo != g.Key && (d.Turn?.Number == first.Number || d.Next?.Number == first.Number));
            if (prev != null && (_manual.GetValueOrDefault(prev.Unyo!) ?? _byUnyo.GetValueOrDefault(prev.Unyo!)) is { Parts.Count: > 0 } pa)
            {
                st.Today[g.Key] = new DayRun { Parts = Tokens(pa.Parts), Outcome = $"{FromPrevious}（運行{prev.Unyo}）から", From = $"運行{prev.Unyo} の車両" };
                changed = true;
                continue;
            }
            var cars = first.Cars is > 0 and <= 10 ? first.Cars.Value : 6;
            // 特急の運行番号の臨時列車は、予備の一般の車両ではなく特急の表から
            var why = "";
            var parts = TableOf(g.Key) != ExpressTable ? FromSpare(cars, busy, random, out why)
                : Decide(_tables, [g.Key], random, busy, id => S(id).Km).ByUnyo.GetValueOrDefault(g.Key) is { Parts.Count: > 0 } ex ? ex.Parts.ToList() : null;
            if (parts == null && why.Length == 0) why = "車両が足りません";
            st.Today[g.Key] = parts != null
                ? new DayRun { Parts = Tokens(parts), Outcome = "臨時（予備から）", From = $"{Depot}から" }
                : new DayRun { Outcome = why };
            if (parts != null) busy.UnionWith(parts.Where(p => p.Set != null).Select(p => p.Set!));
            changed = true;
        }
        if (changed) { Build(); Save(); }
    }

    /// <summary>
    /// 臨時列車に、車庫の予備から編成を出す（縛りのない表だけ。6両は 2+4）。どの表も、車庫に最低予備より多く残っているときだけ。
    /// </summary>
    private List<CarPart>? FromSpare(int cars, HashSet<string> busy, Random random, out string why)
    {
        // 入れる分類の縛りのない表（江原2連・江原4連 など）の、車庫にいる編成
        var free = _tables.Sets.Where(kv => kv.Value.All(p => p.Set != null && !_tables.SetTables.ContainsKey(p.Set)))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Where(p => !busy.Contains(p.Set!)).OrderBy(p => S(p.Set!).Km).ToList());
        bool Can(string pool) => free[pool].Count > _day.Spare.GetValueOrDefault(pool);
        CarPart? One(int n, Func<CarPart, bool>? ok = null)
        {
            foreach (var pool in free.Keys.Where(k => free[k].Any(p => p.Cars == n)).OrderByDescending(k => free[k].Count))
                if (Can(pool) && free[pool].FirstOrDefault(p => p.Cars == n && (ok == null || ok(p))) is { } p) { free[pool].Remove(p); return p; }
            return null;
        }
        why = "";
        if (One(cars) is { } single) return [single];
        if (cars == 6 && One(2, p => p.Model is "4500形" or "5500形") is { } two && One(4) is { } four) return [two, four];
        why = $"予備が足りません（{cars}両。最低予備は残すので、手で決めてください）";
        return null;
    }

    /// <summary>その日の運行ごとの車両（手で決めたものを先に）。</summary>
    private Dictionary<string, List<CarPart>> Effective()
    {
        var d = new Dictionary<string, List<CarPart>>();
        foreach (var (u, a) in _byUnyo) d[u] = a.Parts.ToList();
        foreach (var (u, a) in _manual) d[u] = a.Parts.ToList();
        foreach (var (u, id) in _state?.Ferries ?? [])
            if (AllSets().FirstOrDefault(p => p.Set == id) is { } part) d[u] = [part];
        return d;
    }

    /// <summary>今のダイヤにある運行番号（所定の運行・試運転・適用している臨時列車）。</summary>
    private HashSet<string> LiveUnyos() =>
        _rail.BaseDia.Values.Select(d => d.Unyo).Concat(_rail.Dia.Values.Select(d => d.Unyo)).OfType<string>().ToHashSet();

    private SetState S(string id)
    {
        if (!_state!.Sets.TryGetValue(id, out var s)) { AddSets([id], Rng); s = _state.Sets[id]; }
        return s;
    }

    /// <summary>検査中・修繕中なら「月検査中（あと1日）」の「月検査中（…）」の部分。出られるなら null。</summary>
    private string? OutText(string id)
    {
        if (_state == null || !_state.Sets.TryGetValue(id, out var s) || s.OutUntil <= _state.Day) return null;
        if (IsFerryState(s.OutReason)) return _state.Ferries.FirstOrDefault(kv => kv.Value == id).Key is { } f ? $"{s.OutReason}（運行{f}）" : s.OutReason;
        if (s.OutReason == Trial) return "試運転待ち";
        if (IsWait(s.OutReason) || s.OutReason == Approval) return s.OutReason;
        if (s.OutReason is Major or Overhaul) return $"{s.OutReason}中（{ShopOf(id)}・{DateText(s.OutUntil - 1)}まで）";
        return $"{s.OutReason}中（{DateText(s.OutUntil - 1)}まで）";
    }

    private IEnumerable<CarPart> AllSets() => _tables.Sets.Values.SelectMany(l => l).Where(p => p.Set != null);

    private static List<string> Tokens(IEnumerable<CarPart> parts) => parts.Select(p => p.Set ?? $"{p.Model} {p.Cars}両").ToList();

    /// <summary>記録の文字（編成番号か「形式 N両」）を車両に。知らない編成番号があれば null。</summary>
    private List<CarPart>? Parse(IEnumerable<string> tokens)
    {
        var sets = AllSets().ToDictionary(p => p.Set!, StringComparer.OrdinalIgnoreCase);
        var list = new List<CarPart>();
        foreach (var t in tokens)
        {
            if (sets.TryGetValue(t, out var p)) { list.Add(p); continue; }
            var sp = t.LastIndexOf(' ');
            if (sp > 0 && int.TryParse(t[(sp + 1)..].TrimEnd('両'), out var n) && n is >= 1 and <= 10) { list.Add(new CarPart(null, t[..sp].Trim(), n)); continue; }
            return null;
        }
        return list;
    }

    private void Note(string text, int? day = null)
    {
        var st = _state!;
        st.Log.Add(day == null ? $"{st.Day}日目: {text}" : text);
        if (st.Log.Count > 200) st.Log.RemoveRange(0, st.Log.Count - 200);
    }

    // ---- 保存 ----

    private void SaveManual()
    {
        _state!.Manual = _manual.ToDictionary(kv => kv.Key, kv => Tokens(kv.Value.Parts));
        Save();
    }

    private DayState? LoadState()
    {
        var path = Path.Combine(_dataDir, DaysFile);
        if (!File.Exists(path)) return null;
        try
        {
            var st = JsonSerializer.Deserialize<DayState>(File.ReadAllText(path, Encoding.UTF8), Json);
            if (st != null) { st.Week ??= new(); st.WeekPlan ??= new(); } // 古い記録・null と書かれた記録でも読めるように
            return st;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "{File} を読めませんでした（1日目から始めます）", DaysFile);
            try { File.Copy(path, path + ".broken", overwrite: true); } catch { }
            return null;
        }
    }

    private void Save()
    {
        if (_state == null) return;
        try
        {
            var path = Path.Combine(_dataDir, DaysFile);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, Json), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            _savedUtc = DateTime.UtcNow;
        }
        catch (Exception ex) { _log?.LogWarning(ex, "{File} に保存できませんでした", DaysFile); }
    }

    // ---- 司令用管理画面に出すもの ----

    /// <summary>編成ごとの今の様子。</summary>
    public sealed record SetView(string Set, string Pool, string Model, int Cars, double Km, string Where, int SinceMonthly, string NextMajor, int MajorIn, bool Out, bool Repair, string Early = "", string Plan = "", bool Tonight = false,
        int DailyIn = 0, int MonthlyIn = 0, double? MajorKmLeft = null, bool Rest = false, bool Trial = false, string Home = "", string Shop = "", string State = "", string TrialRun = "", string TrialAfter = "", string TrialAt = "");

    /// <summary>何日目・試運転・編成ごとの様子・記録・運行ごとの前の日からのつながりと今夜の交換。</summary>
    public (int Day, IReadOnlyList<string> Trials, IReadOnlyList<SetView> Sets, IReadOnlyList<string> Log, IReadOnlyDictionary<string, (string From, bool Exchange, string Next)> Links) Days()
    {
        lock (_lock)
        {
            Refresh();
            EnsureExtra();
            var st = _state!;
            var where = new Dictionary<string, string>();
            var live = LiveUnyos();
            foreach (var (u, parts) in Effective().Where(kv => live.Contains(kv.Key)).OrderBy(kv => kv.Key, Gokko.Common.Unyo.Comparer))
                foreach (var p in parts.Where(p => p.Set != null)) where.TryAdd(p.Set!, "運行" + u);
            foreach (var r in st.Rinji)
                foreach (var id in r.Parts) where.TryAdd(id, r.Unyo != null ? $"運行{r.Unyo}（{r.From} から）" : RinjiPrefix + r.Number);
            // 今夜 車庫にいるか（夜に走っている運行がないか、その運行が車庫で夜を越す）
            var night = new Dictionary<string, string>();
            foreach (var (u, parts) in Night().Where(kv => live.Contains(kv.Key)))
                foreach (var p in parts.Where(p => p.Set != null)) night.TryAdd(p.Set!, u);
            var sets = _tables.Sets.SelectMany(kv => kv.Value.Where(p => p.Set != null).Select(p =>
            {
                var s = S(p.Set!);
                var out_ = OutText(p.Set!);
                if ((s.OutReason == Trial || s.OutReason == Approval) && where.TryGetValue(p.Set!, out var tu)) out_ = $"試運転（{tu}）" + (s.OutReason == Approval ? "・承認待ち" : "");
                return new SetView(p.Set!, kv.Key, p.Model, p.Cars, Math.Round(s.Km), out_ ?? where.GetValueOrDefault(p.Set!) ?? Depot,
                    Math.Max(0, st.Day - s.MonthlyDay), s.MajorKind, s.MajorDay - st.Day, out_ != null, s.OutReason == Repair && out_ != null, s.Early ?? "",
                    st.Plan.FirstOrDefault(kv => kv.Value.Contains(p.Set!)).Key is { } pu ? "運行" + pu : "",
                    out_ == null && (!night.TryGetValue(p.Set!, out var nu) || _day.Cycle.GetValueOrDefault(nu) is { } nc && (nc.Exchange || nc.DepotNight)),
                    (_day.Inspect.GetValueOrDefault(Daily)?.Period ?? 10) - (st.Day - s.DailyDay), (_day.Inspect.GetValueOrDefault(Monthly)?.Period ?? 30) - (st.Day - s.MonthlyDay),
                    _day.Inspect.GetValueOrDefault(Major)?.Km is > 0 and var limit ? Math.Max(0, Math.Round(limit - (s.Km - s.MajorKm))) : null,
                    out_ != null && s.OutReason == Rest, out_ != null && s.OutReason == Trial,
                    HomeOf(p.Set!), ShopOf(p.Set!), out_ != null ? s.OutReason ?? "" : "", s.OutReason == Approval ? $"{(s.TrialUnyo != null ? "運行" + s.TrialUnyo : TrialAt(p.Set!, s))}（{DateText(s.TrialDay)}）" : "",
                    s.OutReason is Approval or WaitHome or ReturnWait or ReturnRun ? s.BackFrom ?? "" : "",
                    out_ != null && IsWait(s.OutReason) ? TrialAt(p.Set!, s) : "");
            })).ToList();
            var links = new Dictionary<string, (string, bool, string)>();
            var moves = Moves();
            foreach (var u in _byUnyo.Keys.Union(_manual.Keys))
            {
                var c = _day.Cycle.GetValueOrDefault(moves.GetValueOrDefault(u, u)); // 後運用を差し替えた運行は、行き先の運行の翌日につながる
                links[u] = (st.Today.GetValueOrDefault(u)?.From ?? "", c?.Exchange == true, c?.Next ?? "");
            }
            return (st.Day, st.TrialsOn.ToList(), sets, st.Log.TakeLast(30).Reverse().ToList(), links);
        }
    }
}

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>番号帳の1行（電話機1つ）。Listed: 電話帳・ショートカットに出す。Mobile: 駅の携帯電話の何台目か（0 = 固定電話）。</summary>
public sealed record PhoneEntry(string Number, string Place, string Phone, bool Listed, string Note, int Mobile = 0)
{
    public const string DispatcherPhone = "司令", SignalPhone = "信号扱所", GatePhone = "改札";

    /// <summary>司令の場所（「司令」の行がない番号帳では、この場所の初めの行が司令の電話）。</summary>
    public const string OfficePlace = "司令所";

    /// <summary>この場所の電話機は沿線に散らばっているので、同じ場所とみなさない。</summary>
    public const string LineSidePlace = "沿線電話機";

    public bool IsSignal => Phone == SignalPhone;

    /// <summary>電話帳・液晶に出す名前。電話機が「司令」「信号扱所」の行は場所だけにする（「司令所」「津崎駅」「津崎駅 改札」）。携帯電話は「館浜駅 携帯1」。</summary>
    public string Label => Mobile > 0 ? $"{(Place.EndsWith('駅') || Place.EndsWith("信号場") ? Place : Place + "駅")} {Phone}"
        : Phone == DispatcherPhone || IsSignal ? Place : $"{Place} {Phone}";

    /// <summary>場所と電話機の名前が同じか（番号が変わっても同じ電話機とみなす）。</summary>
    public bool SamePhone(PhoneEntry other) => Place == other.Place && Phone == other.Phone;
}

/// <summary>内線番号を持てる駅（連動装置のある駅）。Label は「津崎駅」「江ノ原信号場」、Names は番号帳の「場所」と対応させる名前。</summary>
public sealed record PhoneStation(string Id, string Label, bool InLine, IReadOnlyList<string> Names);

/// <summary>駅のホームの数（駅の携帯電話の台数を決める）。Station は駅係員のホームの表の駅名。</summary>
public sealed record PlatformCount(string Station, int Platforms);

/// <summary>読み込んだ番号帳。読み込んだあとは変わらない（差し替えるときは、丸ごと入れ替える）。</summary>
public sealed class PhoneBook
{
    /// <summary>固定電話のショートカットの数。</summary>
    public const int ShortcutSlots = 23;

    /// <summary>ショートカットに改札を載せる、近くの駅の数。</summary>
    private const int NearStations = 3;

    public IReadOnlyList<PhoneEntry> Entries { get; }

    /// <summary>駅の携帯電話（番号帳の駅の並び、1台目から）。CSV にも <see cref="Entries"/> にも入れない。</summary>
    public IReadOnlyList<PhoneEntry> Mobiles { get; }

    /// <summary>誤りではないが、読み込んだ人に知らせること。</summary>
    public IReadOnlyList<string> Notices { get; }

    /// <summary>司令の電話の番号。</summary>
    public string Dispatcher { get; }

    /// <summary>司令の電話の行（電話機が「司令」の行。なければ、場所が「司令所」の初めの行）。</summary>
    public PhoneEntry DispatcherEntry { get; }

    private readonly Dictionary<string, PhoneEntry> _byNumber = new();
    private readonly Dictionary<string, PhoneEntry> _panels = new(StringComparer.OrdinalIgnoreCase);

    private readonly IReadOnlyList<PhoneStation> _stations;
    private readonly Func<string, double?>? _position;
    private readonly ConcurrentDictionary<string, List<ExtensionShortcut>> _shortcuts = new();

    /// <param name="position">場所の名前から駅の位置（<see cref="ExtensionStations.Positions"/>）。なければ、どの場所も駅でない扱い。</param>
    /// <param name="platforms">駅のホームの数（<see cref="ExtensionStations.PlatformCounts"/>）。なければ携帯電話を作らない。</param>
    public PhoneBook(IReadOnlyList<PhoneEntry> entries, IReadOnlyList<PhoneStation> stations, IReadOnlyList<string>? notices = null,
        Func<string, double?>? position = null, IReadOnlyList<PlatformCount>? platforms = null)
    {
        _stations = stations;
        _position = position;
        Entries = entries;
        Notices = notices ?? [];
        DispatcherEntry = FindDispatcher(entries)!;
        Dispatcher = DispatcherEntry.Number;
        foreach (var e in entries) _byNumber.TryAdd(e.Number, e);
        Mobiles = BuildMobiles(entries, position, platforms).Select(m => m.Mobile).ToList();
        foreach (var m in Mobiles) _byNumber.TryAdd(m.Number, m);
        foreach (var s in stations)
            if (entries.FirstOrDefault(e => e.IsSignal && s.Names.Contains(e.Place)) is { } e) _panels[s.Id] = e;
    }

    /// <summary>司令の電話にする行。どちらの決め方にも当たらなければ null。</summary>
    internal static PhoneEntry? FindDispatcher(IEnumerable<PhoneEntry> entries) =>
        entries.FirstOrDefault(e => e.Phone == PhoneEntry.DispatcherPhone) ?? entries.FirstOrDefault(e => e.Place == PhoneEntry.OfficePlace);

    /// <summary>
    /// 駅の携帯電話を作る。駅は位置が同じ行をまとめ（「館浜」と「館浜駅」）、台数はホームの数＋1（ホームの表にない駅は1台）。
    /// 番号は、何台目（2桁）＋ 駅の代表の行の番号（4桁に0埋め）の6桁。社員番号は0で始まらない8桁なので、重ならない。
    /// Source は代表の行（駅長 → 改札 → 名前に「改札」が入る行 → 海側 → 初めの行。5桁以上の番号と司令の行は除く）。
    /// </summary>
    internal static List<(PhoneEntry Mobile, PhoneEntry Source)> BuildMobiles(IReadOnlyList<PhoneEntry> entries,
        Func<string, double?>? position, IReadOnlyList<PlatformCount>? platforms)
    {
        var list = new List<(PhoneEntry, PhoneEntry)>();
        if (position == null || platforms == null) return list;
        var dispatcher = FindDispatcher(entries);
        foreach (var station in entries.Where(e => e != dispatcher && e.Number.Length <= 4)
                     .Select(e => (Entry: e, Position: position(e.Place)))
                     .Where(x => x.Position != null)
                     .GroupBy(x => x.Position!.Value, x => x.Entry))
        {
            var source = station.FirstOrDefault(e => e.Phone == "駅長")
                         ?? station.FirstOrDefault(e => e.Phone == PhoneEntry.GatePhone)
                         ?? station.FirstOrDefault(e => e.Phone.Contains(PhoneEntry.GatePhone))
                         ?? station.FirstOrDefault(e => e.Phone == "海側")
                         ?? station.First();
            var count = (platforms.FirstOrDefault(p => position(p.Station) == station.Key)?.Platforms ?? 0) + 1;
            for (var i = 1; i <= count; i++)
                list.Add((new PhoneEntry($"{i:00}{source.Number.PadLeft(4, '0')}", source.Place, $"携帯{i}", true, "", i), source));
        }

        return list;
    }

    public bool IsDispatcher(PhoneEntry entry) => entry == DispatcherEntry;

    /// <summary>
    /// 「同じ場所」を見分ける値。場所の文字が同じか、同じ駅の名前（「館浜」「館浜駅」）なら同じ値になる。
    /// 沿線電話機は1か所ではないので null。
    /// </summary>
    public string? Site(string place) => place == PhoneEntry.LineSidePlace
        ? null
        : _stations.FirstOrDefault(s => s.Names.Contains(place))?.Label ?? place;

    /// <summary>その行の電話機の「同じ場所」。携帯電話は持ち歩くので null。</summary>
    public string? Site(PhoneEntry entry) => entry.Mobile > 0 ? null : Site(entry.Place);

    public PhoneEntry? ByNumber(string number) => _byNumber.GetValueOrDefault(number);

    /// <summary>かけた番号の行。番号帳になく「00」＋4桁なら、番号を4桁に0埋めすると一致する固定電話。</summary>
    public PhoneEntry? Dialed(string number)
    {
        if (ByNumber(number) is { } entry) return entry;
        if (number.Length != 6 || !number.StartsWith("00", StringComparison.Ordinal)) return null;
        var tail = number[2..];
        var found = Entries.Where(e => e.Number.Length <= 4 && e.Number.PadLeft(4, '0') == tail).Take(2).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>その番号の固定電話のショートカット（初めて求めたときに作り、あとは同じものを返す）。</summary>
    public List<ExtensionShortcut> Shortcuts(string number) =>
        ByNumber(number) is { Mobile: 0 } ? _shortcuts.GetOrAdd(number, BuildShortcuts) : [];

    private List<ExtensionShortcut> BuildShortcuts(string number)
    {
        var me = _byNumber[number];
        var site = Site(me.Place);
        bool Here(PhoneEntry e) => site != null && Site(e.Place) == site;
        var listed = Entries.Where(e => e.Listed && e.Number != number).ToList();
        var same = listed.Where(Here);
        var signals = listed.Where(e => e.IsSignal);
        // 駅順（赤山町側 → 館浜）。位置の分からない場所は、番号帳の並びのまま後ろ
        IEnumerable<PhoneEntry> InLine(IEnumerable<PhoneEntry> phones) => phones.OrderBy(e => _position?.Invoke(e.Place) ?? double.MaxValue);
        IEnumerable<PhoneEntry> list;
        if (IsDispatcher(me) || me.Place == PhoneEntry.OfficePlace)
            list = InLine(signals).Concat(same).DistinctBy(e => e.Number).Take(ShortcutSlots);
        else
        {
            var here = _position?.Invoke(me.Place);
            if (me.IsSignal)
            {
                var others = signals.Where(e => !Here(e));
                if (here is { } at)
                    others = others.OrderBy(e => _position!(e.Place) is { } p ? Math.Abs(p - at) : double.MaxValue)
                        .ThenByDescending(e => _position!(e.Place) ?? 0); // 同じ距離なら館浜側を先
                // 入りきらなければ遠い駅を落とし、残りを駅順に並べる
                list = same.Concat(InLine(others.Take(Math.Max(0, ShortcutSlots - 1 - same.Count(e => !IsDispatcher(e))))));
            }
            else list = same.Concat(here is { } at ? NearGates(listed.Where(e => !Here(e)), at) : InLine(signals));

            // 最後の1件は司令（入りきらないときも）
            list = list.Where(e => !IsDispatcher(e)).DistinctBy(e => e.Number).Take(ShortcutSlots - 1)
                .Concat(listed.Where(IsDispatcher).Take(1));
        }

        var picked = list.ToList();
        var head = SharedHead(picked.Where(e => Here(e) && !IsDispatcher(e)).Select(e => e.Phone).ToList());
        return picked.Select(e => new ExtensionShortcut
        {
            Number = e.Number,
            Label = IsDispatcher(e) ? PhoneEntry.DispatcherPhone
                : Here(e) ? e.Phone[head..].Trim()
                : e.IsSignal || e.Phone == PhoneEntry.DispatcherPhone ? e.Place
                : $"{e.Place} {e.Phone}",
            Kind = IsDispatcher(e) ? ExtensionExchange.KindDispatcher : ExtensionExchange.KindStation
        }).ToList();
    }

    /// <summary>名前がみな同じ文字で始まるとき（3文字以上）の、その長さ。ショートカットの欄は狭く、同じ始まりのままだと見分けられない。</summary>
    private static int SharedHead(List<string> names)
    {
        if (names.Count < 2) return 0;
        var n = 0;
        while (names.All(x => x.Length > n + 1 && x[n] == names[0][n])) n++;
        return n >= 3 ? n : 0;
    }

    /// <summary>近くの3駅の改札（駅順）。改札の電話がない駅は信号扱所以外の電話機、どちらもない駅は飛ばして次の駅にする。</summary>
    private IEnumerable<PhoneEntry> NearGates(IEnumerable<PhoneEntry> listed, double here) => listed
        .Where(e => !IsDispatcher(e))
        .Select(e => (Entry: e, Position: _position!(e.Place)))
        .Where(x => x.Position != null && x.Position != here)
        .GroupBy(x => x.Position!.Value, x => x.Entry)
        .Select(g =>
        {
            var gates = g.Where(e => e.Phone.Contains(PhoneEntry.GatePhone)).ToList();
            return (Position: g.Key, Phones: gates.Count > 0 ? gates : g.Where(e => !e.IsSignal).ToList());
        })
        .Where(s => s.Phones.Count > 0)
        .OrderBy(s => Math.Abs(s.Position - here)).ThenByDescending(s => s.Position)
        .Take(NearStations)
        .OrderBy(s => s.Position)
        .SelectMany(s => s.Phones);

    /// <summary>その駅の信号制御盤・電子連動装置の電話（信号扱所の行がなければ null）。</summary>
    public PhoneEntry? Panel(string stationId) => _panels.GetValueOrDefault(stationId);

    /// <summary>前の番号帳で選んだ電話機を、この番号帳で探す。番号だけ変わっていれば新しい番号の行、なくなっていれば（同じ名前の行がいくつもあって決められないときも）null。</summary>
    public PhoneEntry? Find(PhoneEntry old)
    {
        if (ByNumber(old.Number) is { } same && same.SamePhone(old) && (old.Mobile == 0 || same.Mobile > 0)) return same;
        // 携帯電話は名前（「館浜駅 携帯1」）で同じものとみなす
        if (old.Mobile > 0) return Mobiles.FirstOrDefault(m => m.Label == old.Label);
        var named = Entries.Where(e => e.SamePhone(old)).Take(2).ToList();
        if (named.Count == 0)
        {
            // 画面から届いた行には Mobile が付いていない。場所の書き方（「館浜」「館浜駅」）が変わっても、携帯電話の名前で探す
            var label = (old with { Mobile = 1 }).Label;
            named = Mobiles.Where(m => m.Label == label).Take(2).ToList();
        }

        return named.Count == 1 ? named[0] : null;
    }
}

/// <summary>
/// 内線の番号帳（Data/PhoneBook.csv。列は 番号,場所,電話機,電話帳,備考）。管理画面で読み込む・書き出す。再起動しなくても反映する。
/// ・電話機が「司令」の行（なければ場所が「司令所」の初めの行）は司令の電話、「信号扱所」の行はその駅の信号制御盤・電子連動装置の電話になる
/// ・運転士・車掌は社員番号（8けた）がそのまま番号になる（番号帳には入れない）。番号は数字1〜7けた
/// ・CSV がない・起動したときに読めないときは、前の形式（Data/Extensions.json。司令と駅ごとの番号）で動く。それもなければ 司令 = 100、駅 = 駅ID の数字
/// </summary>
public sealed class ExtensionBook
{
    public const string FileName = "PhoneBook.csv";
    public const string OldFileName = "Extensions.json";
    public const string DefaultDispatcher = "100";
    private const string Header = "番号,場所,電話機,電話帳,備考";
    private const int MaxErrors = 20;

    private sealed class Saved
    {
        public string Dispatcher { get; set; } = DefaultDispatcher;
        public Dictionary<string, string> Stations { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly object _lock = new();
    private readonly string _path;
    private readonly IReadOnlyList<PhoneStation> _stations;
    private readonly ILogger<ExtensionBook>? _logger;
    private readonly Func<string, double?>? _position;
    private readonly IReadOnlyList<PlatformCount>? _platforms;
    private volatile PhoneBook _current;

    /// <param name="stations">連動装置のある駅（路線の順。赤山町 → 館浜）。</param>
    /// <param name="position">場所の名前から駅の位置（ショートカットの並びに使う）。</param>
    /// <param name="platforms">駅のホームの数（駅の携帯電話の台数）。なければ携帯電話を作らない。</param>
    public ExtensionBook(string dataDir, IReadOnlyList<PhoneStation> stations, ILogger<ExtensionBook>? logger = null,
        Func<string, double?>? position = null, IReadOnlyList<PlatformCount>? platforms = null)
    {
        _position = position;
        _platforms = platforms;
        _path = Path.Combine(dataDir, FileName);
        _stations = stations;
        _logger = logger;
        try
        {
            if (File.Exists(_path))
            {
                var (book, errors) = Parse(File.ReadAllBytes(_path), stations, position, platforms);
                if (book != null)
                {
                    _current = book;
                    FromCsv = true;
                    foreach (var n in book.Notices) logger?.LogInformation("番号帳: {Notice}", n);
                    return;
                }

                LoadErrors = errors;
            }
        }
        catch (Exception e)
        {
            LoadErrors = [e.Message];
        }

        foreach (var e in LoadErrors) logger?.LogWarning("番号帳 {File} を読めません（前の形式の番号を使います）: {Message}", FileName, e);
        _current = Old(Path.Combine(dataDir, OldFileName));
    }

    /// <summary>いまの番号帳。</summary>
    public PhoneBook Current => _current;

    /// <summary>CSV の番号帳で動いているか（false なら前の形式の番号）。</summary>
    public bool FromCsv { get; private set; }

    /// <summary>起動したときに CSV を読めなかったわけ（読めていれば空）。</summary>
    public IReadOnlyList<string> LoadErrors { get; private set; } = [];

    public static bool IsValidNumber(string? n) => n is { Length: >= 1 and <= 7 } && n.All(char.IsAsciiDigit);

    /// <summary>前の形式の番号（Data/Extensions.json）を、番号帳の行に直す。電話帳の並びは、司令所・館浜 → 赤山町。</summary>
    private PhoneBook Old(string path)
    {
        var saved = new Saved();
        try
        {
            if (File.Exists(path)) saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), Json) ?? saved;
        }
        catch (Exception e)
        {
            _logger?.LogWarning("内線番号 {File} を読めません（初めの番号を使います）: {Message}", OldFileName, e.Message);
        }

        var entries = new List<PhoneEntry> { new(saved.Dispatcher, "司令所", PhoneEntry.DispatcherPhone, true, "") };
        foreach (var s in _stations.Reverse())
        {
            var number = saved.Stations.TryGetValue(s.Id, out var n) && n.Length > 0 ? n : DefaultStation(s.Id);
            entries.Add(new PhoneEntry(number, s.Label, PhoneEntry.SignalPhone, s.InLine, ""));
        }

        return new PhoneBook(entries, _stations, position: _position, platforms: _platforms);
    }

    private static string DefaultStation(string stationId)
    {
        var digits = new string(stationId.Where(char.IsAsciiDigit).ToArray());
        return digits.Length > 0 ? digits : stationId;
    }

    /// <summary>番号帳を CSV で差し替える。誤りがあれば、そのわけ（行番号つき）を返し、何も変えない。</summary>
    public IReadOnlyList<string> Import(byte[] csv)
    {
        var (book, errors) = Parse(csv, _stations, _position, _platforms);
        if (book == null) return errors;
        lock (_lock)
        {
            try
            {
                var temp = _path + ".tmp";
                File.WriteAllBytes(temp, ToCsv(book));
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception e)
            {
                _logger?.LogWarning("番号帳を保存できません: {Message}", e.Message);
                return ["保存できませんでした: " + e.Message];
            }

            _current = book;
            FromCsv = true;
            LoadErrors = [];
        }

        return [];
    }

    /// <summary>いまの番号帳の CSV（UTF-8、BOM あり。Excel でそのまま開ける）。</summary>
    public byte[] Export() => ToCsv(_current);

    private static byte[] ToCsv(PhoneBook book)
    {
        static string Cell(string s) => s.IndexOfAny([',', '"', '\n', '\r']) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
        var sb = new StringBuilder(Header).Append("\r\n");
        foreach (var e in book.Entries)
            sb.AppendJoin(',', new[] { e.Number, e.Place, e.Phone, e.Listed ? "○" : "", e.Note }.Select(Cell)).Append("\r\n");
        return [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    /// <summary>UTF-8（BOM あり・なし）で読み、UTF-8 として正しくなければ Shift_JIS で読む。</summary>
    private static string Decode(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetString(bytes);
        }
    }

    /// <summary>CSV を読む。誤りがあれば Book は null で、Errors にわけ（行番号つき）。</summary>
    public static (PhoneBook? Book, IReadOnlyList<string> Errors) Parse(byte[] csv, IReadOnlyList<PhoneStation> stations,
        Func<string, double?>? position = null, IReadOnlyList<PlatformCount>? platforms = null)
    {
        var errors = new List<string>();
        var entries = new List<(int Line, PhoneEntry Entry)>();
        int[]? columns = null;
        var next = 1;
        var text = Decode(csv);
        var rows = UnyoCars.ParseCsv(text);
        if (text.Count(c => c == '"') % 2 != 0) // 閉じていない引用符があると、後ろの行がみな1つの欄になって消える
            return (null, [$"{1 + rows.SkipLast(1).Sum(r => 1 + r.Sum(c => c.Count(ch => ch == '\n')))}行目: 「\"」が閉じていません"]);
        foreach (var row in rows)
        {
            var line = next;
            next += 1 + row.Sum(c => c.Count(ch => ch == '\n')); // 引用符の中の改行の分
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            if (columns == null)
            {
                var names = row.Select(c => c.Trim()).ToList();
                columns = Header.Split(',').Select(h => names.IndexOf(h)).ToArray();
                var missing = Header.Split(',').Take(4).Where(h => !names.Contains(h)).ToList(); // 備考の列はなくてもよい
                if (missing.Count > 0) return (null, [$"{line}行目: 列の名前「{string.Join("」「", missing)}」がありません（1行目は {Header}）"]);
                continue;
            }

            string Cell(int i) => columns[i] >= 0 && columns[i] < row.Count ? string.Join(' ', row[columns[i]].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : "";
            var (number, place, phone, listed, note) = (Cell(0), Cell(1), Cell(2), Cell(3), Cell(4));
            var before = errors.Count;
            if (number.Length == 0) errors.Add($"{line}行目: 番号が空です");
            else if (!IsValidNumber(number)) errors.Add($"{line}行目: 番号「{number}」は数字1〜7桁にしてください");
            if (place.Length == 0) errors.Add($"{line}行目: 場所が空です");
            if (phone.Length == 0) errors.Add($"{line}行目: 電話機が空です");
            if (listed is not ("" or "○" or "〇" or "◯")) errors.Add($"{line}行目: 電話帳「{listed}」は ○ か空欄にしてください");
            if (errors.Count > before) continue;

            var entry = new PhoneEntry(number, place, phone, listed.Length > 0, note);
            if (entries.FirstOrDefault(e => e.Entry.Number == number) is { Entry: not null } dup) errors.Add($"{line}行目: 番号 {number} が {dup.Line}行目と重複しています");
            if (entry.Phone == PhoneEntry.DispatcherPhone && entries.FirstOrDefault(e => e.Entry.Phone == PhoneEntry.DispatcherPhone) is { Entry: not null } d) errors.Add($"{line}行目: 電話機「司令」が {d.Line}行目にもあります（1行だけにしてください）");
            if (entry.IsSignal && entries.FirstOrDefault(e => e.Entry.IsSignal && SamePlace(e.Entry.Place, place)) is { Entry: not null } s) errors.Add($"{line}行目: {place} の「信号扱所」が {s.Line}行目にもあります（1行だけにしてください）");
            entries.Add((line, entry));
        }

        bool SamePlace(string a, string b) => a == b || stations.Any(s => s.Names.Contains(a) && s.Names.Contains(b));

        if (columns == null) errors.Add("番号帳が空です");
        var dispatcher = PhoneBook.FindDispatcher(entries.Select(e => e.Entry));
        if (columns != null && errors.Count == 0 && dispatcher == null) errors.Add("電話機「司令」の行がありません（場所が「司令所」の行もありません）");
        var mobiles = errors.Count == 0 ? PhoneBook.BuildMobiles(entries.Select(e => e.Entry).ToList(), position, platforms) : [];
        if (errors.Count == 0) CheckNumbers(entries, mobiles, errors);
        if (errors.Count > MaxErrors) errors = [.. errors.Take(MaxErrors), $"ほか {errors.Count - MaxErrors}件"];
        if (errors.Count > 0) return (null, errors);

        var notices = new List<string>();
        foreach (var (line, e) in entries.Where(e => e.Entry.IsSignal && !stations.Any(s => s.Names.Contains(e.Entry.Place))))
            notices.Add($"{line}行目: {e.Place} は信号制御盤のある駅ではないので、電話機のページだけで使えます");
        var noPanel = stations.Where(s => !entries.Any(e => e.Entry.IsSignal && s.Names.Contains(e.Entry.Place))).Select(s => s.Label).ToList();
        if (noPanel.Count > 0) notices.Add($"「信号扱所」の行がない駅の信号制御盤では、電話を使えません: {string.Join("、", noPanel)}");
        if (dispatcher!.Phone != PhoneEntry.DispatcherPhone) notices.Add($"司令の電話は {dispatcher.Number}（{dispatcher.Phone}）です");
        if (position != null && platforms != null)
        {
            var noRow = platforms.Where(p => position(p.Station) is { } at && !entries.Any(e => position(e.Entry.Place) == at))
                .Select(p => p.Station + "駅").ToList();
            if (noRow.Count > 0) notices.Add($"番号帳に行がない駅には、携帯電話がありません: {string.Join("、", noRow)}");
        }

        return (new PhoneBook(entries.Select(e => e.Entry).ToList(), stations, notices, position, platforms), []);
    }

    /// <summary>携帯電話の番号どうし・携帯電話の番号と番号帳の行・「00」＋4桁の発信と番号帳の別の行が、重なっていないか。</summary>
    private static void CheckNumbers(List<(int Line, PhoneEntry Entry)> entries, List<(PhoneEntry Mobile, PhoneEntry Source)> mobiles, List<string> errors)
    {
        var rows = entries.ToDictionary(e => e.Entry.Number, e => e.Line);
        var used = new Dictionary<string, PhoneEntry>();
        foreach (var (mobile, source) in mobiles)
        {
            if (rows.TryGetValue(mobile.Number, out var line))
                errors.Add($"{line}行目: 番号 {mobile.Number} は {mobile.Label} の番号と重複しています");
            else if (!used.TryAdd(mobile.Number, mobile))
                errors.Add($"{rows[source.Number]}行目: {mobile.Label} の番号 {mobile.Number} が {used[mobile.Number].Label} の番号と重複しています");
        }

        foreach (var (line, e) in entries.Where(e => e.Entry.Number.Length <= 4))
        {
            var alias = "00" + e.Number.PadLeft(4, '0');
            if (alias != e.Number && rows.TryGetValue(alias, out var other))
                errors.Add($"{other}行目: 番号 {alias} は、{line}行目の番号 {e.Number} にかかる番号（00＋4桁）と重複しています");
        }

        if (errors.Count > MaxErrors) errors.RemoveRange(MaxErrors, errors.Count - MaxErrors);
    }
}

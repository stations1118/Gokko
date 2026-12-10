namespace Gokko.Server.Services.RadioVoice;

/// <summary>
/// 声の文: 部品のキーと、そのあとの間（秒）の並び。<see cref="VoiceComposer"/> がつないで音にする。
/// 部品の作り方・つなぎ方の決まりは、ユーザーと見本を聞いて決めたもの（間の値は <see cref="Gap"/>）。
/// 作れない部品（台本にない英字の列番など）を足そうとしたら <see cref="Ok"/> が false になり、その文は声にしない。
/// </summary>
public sealed class VoiceSentence
{
    /// <summary>つなぎ目の間（秒）。</summary>
    public static class Gap
    {
        /// <summary>1つめの駅名 → 2つめの駅名＋間。</summary>
        public const double Stations = 0.12;

        /// <summary>駅名＋間（または駅名）→ 停車中／走行中。</summary>
        public const double BeforeState = 0.08;

        /// <summary>停車中、／走行中、→ 列番。</summary>
        public const double AfterState = 0.25;

        /// <summary>列番の部品どうし（千・百・十・一・英字・頭）。</summary>
        public const double Number = 0.02;

        /// <summary>列番 → 列車。</summary>
        public const double AfterNumber = 0.12;

        /// <summary>列車 → 運転士です。</summary>
        public const double AfterRessha = 0.08;

        /// <summary>決まった文どうし（「…停止しました。」→「防護無線を発報しました。」など）。</summary>
        public const double Phrase = 0.25;
    }

    private readonly List<(string Key, double GapAfter)> _pieces = new();

    public IReadOnlyList<(string Key, double GapAfter)> Pieces => _pieces;

    /// <summary>声にできる文か（作れない部品を足そうとしたら false）。</summary>
    public bool Ok { get; private set; } = true;

    /// <summary>部品を足す。gapAfter は、この部品のあとの間（秒）。最後の部品の間は使わない。</summary>
    public VoiceSentence Add(string key, double gapAfter = Gap.Phrase)
    {
        _pieces.Add((key, gapAfter));
        return this;
    }

    /// <summary>作れない部品があったことにする（文は声にしない）。</summary>
    public VoiceSentence Fail()
    {
        Ok = false;
        return this;
    }

    /// <summary>直前の部品のあとの間を変える。</summary>
    public VoiceSentence GapBefore(double gap)
    {
        if (_pieces.Count > 0) _pieces[^1] = (_pieces[^1].Key, gap);
        return this;
    }

    /// <summary>
    /// 位置。「高見沢 水越間 停車中、」（駅間）・「高見沢 停車中、」（駅）。
    /// 駅は駅の ID（TH62 など）。部品のキーは「駅の ID」と「駅の ID_KAN」（〜間）。
    /// </summary>
    public VoiceSentence Position(string first, string? second, bool stopped)
    {
        if (second is { Length: > 0 })
        {
            Add(first, Gap.Stations);
            Add(second + "_KAN", Gap.BeforeState);
        }
        else
            Add(first, Gap.BeforeState);
        return Add(stopped ? "POS_STOP" : "POS_RUN", Gap.AfterState);
    }

    /// <summary>列番（位取りで読む）。読めない列番なら <see cref="Ok"/> を false にする。</summary>
    public VoiceSentence TrainNumber(string train)
    {
        var keys = TrainNumberKeys(train);
        if (keys == null) return Fail();
        foreach (var k in keys) Add(k, Gap.Number);
        return GapBefore(Gap.AfterNumber);
    }

    /// <summary>「［列番］列車 運転士です。」（報告の名乗り）。</summary>
    public VoiceSentence DriverName(string train) => TrainNumber(train).Add("RESSHA", Gap.AfterRessha).Add("D_UNTEN");

    /// <summary>台本にある英字（これ以外の英字の列番は声にしない）。</summary>
    public const string Letters = "ABCDKSTX";

    /// <summary>
    /// 列番を部品のキーにする。読めなければ null。
    /// ・頭の「回」「試」→ N_KAI・N_SHI（ほかの頭（臨回・連・解など）は読まない）
    /// ・数字は千・百・十・一の位ごと（N1000_d・N100_d・N10_d・N1_d）。0 の位は読まない
    /// ・英字1つ目は、最後に読む位の部品とまとめて1つの部品にする（N1_1A・N10_5C。見本で決めた形）。
    ///   千・百の位のあとに英字が来るとき（1100C など）と2つ目の英字は、英字だけの部品（NL_C）
    /// </summary>
    public static List<string>? TrainNumberKeys(string train)
    {
        var s = train.Trim();
        var keys = new List<string>();
        if (s.StartsWith('回')) { keys.Add("N_KAI"); s = s[1..]; }
        else if (s.StartsWith('試')) { keys.Add("N_SHI"); s = s[1..]; }

        var digits = new string(s.TakeWhile(char.IsAsciiDigit).ToArray());
        var letters = s[digits.Length..];
        if (digits.Length is 0 or > 4 || !letters.All(c => Letters.Contains(c))) return null;
        var n = int.Parse(digits);
        if (n == 0) return null;

        var places = new List<(string Prefix, int Digit)>();
        if (n / 1000 % 10 > 0) places.Add(("N1000_", n / 1000 % 10));
        if (n / 100 % 10 > 0) places.Add(("N100_", n / 100 % 10));
        if (n / 10 % 10 > 0) places.Add(("N10_", n / 10 % 10));
        if (n % 10 > 0) places.Add(("N1_", n % 10));

        var rest = letters;
        for (var i = 0; i < places.Count; i++)
        {
            var (prefix, digit) = places[i];
            var last = i == places.Count - 1;
            if (last && rest.Length > 0 && prefix is "N10_" or "N1_")
            {
                keys.Add($"{prefix}{digit}{rest[0]}");
                rest = rest[1..];
            }
            else
                keys.Add($"{prefix}{digit}");
        }

        foreach (var c in rest) keys.Add($"NL_{c}");
        return keys;
    }
}

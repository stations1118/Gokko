using System.Globalization;
using System.Text;

namespace Gokko.Server.Services;

/// <summary>
/// 自動運転列車が踏切の特発を見て止まる所（Data/CrossingStops.csv）。
///
/// 1行に「踏切, 信号機, 距離」。信号機は、その踏切の手前で最後に通る信号機（上下・番線ごとに1行。並ぶ信号機は全部書く）、
/// 距離は、その信号機から踏切までの m。自動運転列車は、道筋にこの信号機の区間があれば「区間の始まり（＝信号機）＋距離」を踏切の位置とし、
/// 特発が出ていれば、その手前で止まる（<see cref="AiTrains"/>）。
/// 踏切の m の位置はゲームの通信からは取れない（名前だけ）ので、信号機からの距離で持つ。
/// 行のない踏切の特発では止まらない（読んだときに知らせる）。「#」で始まる行は説明。
/// </summary>
public sealed class CrossingStops
{
    public const string FileName = "CrossingStops.csv";

    /// <param name="Crossing">踏切名（Crossings.json の名前）</param>
    /// <param name="Signal">踏切の手前で最後に通る信号機</param>
    /// <param name="Meters">信号機から踏切までの距離（m）</param>
    public sealed record Guard(string Crossing, string Signal, double Meters);

    private readonly Dictionary<string, List<Guard>> _bySignal;

    private CrossingStops(Dictionary<string, List<Guard>> bySignal, List<string> problems)
    {
        _bySignal = bySignal;
        Problems = problems;
    }

    /// <summary>読んだときのおかしな所（管理画面・記録に出す）。</summary>
    public IReadOnlyList<string> Problems { get; }

    /// <summary>表にある踏切。</summary>
    public IEnumerable<string> Crossings => _bySignal.Values.SelectMany(g => g).Select(g => g.Crossing).Distinct();

    /// <summary>その信号機の先にある踏切（なければ空）。</summary>
    public IReadOnlyList<Guard> After(string signal) => _bySignal.TryGetValue(signal, out var list) ? list : [];

    public static CrossingStops Empty { get; } = new(new(), []);

    /// <summary>表を読む。ファイルがなければ空（どの踏切でも止まらない）。signals は知っている信号機（ない信号機の行は読まない）。</summary>
    public static CrossingStops Load(string dataDir, IReadOnlySet<string>? signals = null)
    {
        var problems = new List<string>();
        var map = new Dictionary<string, List<Guard>>();
        var path = Path.Combine(dataDir, FileName);
        if (!File.Exists(path))
        {
            problems.Add($"{FileName} がありません（自動運転列車は踏切の特発で止まりません）");
            return new CrossingStops(map, problems);
        }

        var lines = File.ReadAllLines(path, Encoding.UTF8);
        var header = true;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim().TrimStart('﻿');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var cells = line.Split(',').Select(c => c.Trim()).ToArray();
            if (header)
            {
                header = false;
                if (cells[0] == "踏切") continue;
            }

            if (cells.Length < 3 || cells[0].Length == 0 || cells[1].Length == 0)
            {
                problems.Add($"{FileName} {i + 1}行目: 「踏切, 信号機, 距離」の形ではありません（読みません）");
                continue;
            }
            if (!double.TryParse(cells[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var m) || m < 0 || m > 3000)
            {
                problems.Add($"{FileName} {i + 1}行目: 距離「{cells[2]}」が 0〜3000 の m ではありません（読みません）");
                continue;
            }
            if (signals != null && !signals.Contains(cells[1]))
            {
                problems.Add($"{FileName} {i + 1}行目: 信号機「{cells[1]}」がありません（読みません）");
                continue;
            }

            if (!map.TryGetValue(cells[1], out var list)) map[cells[1]] = list = new();
            list.Add(new Guard(cells[0], cells[1], m));
        }

        return new CrossingStops(map, problems);
    }
}

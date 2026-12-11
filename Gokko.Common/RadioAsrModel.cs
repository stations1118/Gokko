namespace Gokko.Common;

/// <summary>聞き取りのモデル（Kanaria）の1ファイル。</summary>
public sealed class RadioAsrFile
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
}

/// <summary>
/// 聞き取りのモデル（Kanaria）の目録（GET /api/radio-asr）。モデルは git に入れず、サーバーの Data/Kanaria に置く。
/// クライアントは初めて聞き取るときに取ってきて、AppData に置いて使う（約 280MB。取り終えるまでは exe に入れた Vosk で聞き取る）。
/// </summary>
public sealed class RadioAsrManifest
{
    /// <summary>版（ファイルの大きさと SHA-256 から作る。替えれば取り直す）。モデルがなければ空。</summary>
    public string Version { get; set; } = "";
    public List<RadioAsrFile> Files { get; set; } = new();

    public const string Path = "/api/radio-asr";

    /// <summary>モデルのファイル（これだけ取る。ほかのファイルを置いても配らない）。</summary>
    public static readonly string[] Names = ["encoder.q8.onnx", "decoder.onnx", "joiner.onnx", "tokens.txt", "LICENSE", "NOTICE"];

    /// <summary>
    /// 聞き取りで優先する言葉（Kanaria のホットワード。1 行 1 語、字を空白で区切る）。館浜電鉄の駅名と、列車無線でよく使う言葉。
    /// 試し（2026-12-11。VOICEVOX の 8 人の声に雑音を足した司令員の言い方 184 文）で、Vosk 86% → Kanaria 98% になった。
    /// </summary>
    public static IEnumerable<string> Hotwords() =>
        RadioStations.All.Select(s => s.Name)
            .Concat(["館浜司令", "運転再開", "防護無線", "発報", "復位", "抑止", "待機", "支障", "停車中", "走行中", "列車", "運転士", "車掌",
                     "番線", "踏切", "特発動作", "非常停車", "停止位置", "安全を確認", "復帰扱い", "了解しました", "感銘不明瞭"])
            .Distinct()
            .Select(w => string.Join(' ', w.EnumerateRunes().Select(r => r.ToString())));
}

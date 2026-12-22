namespace Gokko.Common;

/// <summary>号車ごとの空調の運転モード。</summary>
public enum AcMode
{
    /// <summary>切</summary>
    Off,
    /// <summary>送風</summary>
    Vent,
    /// <summary>冷房自動</summary>
    CoolAuto,
    /// <summary>強制冷房</summary>
    CoolForce,
    /// <summary>暖房自動</summary>
    HeatAuto
}

/// <summary>空調の操作の種類。</summary>
public enum AcAction
{
    /// <summary>運転モードを <see cref="AcCommand.Mode"/> にする。</summary>
    Mode,
    /// <summary>ラインデリアの入・切（対象に切の車両が1両でもあれば全部入、なければ全部切）。</summary>
    Fan,
    /// <summary>設定温度を 0.5 度上げる。</summary>
    Up,
    /// <summary>設定温度を 0.5 度下げる。</summary>
    Down,
    /// <summary>設定温度を標準（冷房26・暖房20）に戻す。</summary>
    Standard
}

/// <summary>空調の操作（運転士・車掌 → サーバー）。</summary>
public sealed class AcCommand
{
    /// <summary>対象の号車（1〜）。null なら全車。</summary>
    public int[]? Cars { get; set; }

    public AcAction Action { get; set; }

    /// <summary><see cref="AcAction.Mode"/> のときの運転モード。</summary>
    public AcMode Mode { get; set; }
}

/// <summary>号車1両分のモニターの表示。</summary>
public sealed class CarMonitor
{
    /// <summary>編成番号（"4321F" など）。分からなければ null。</summary>
    public string? Set { get; set; }

    public AcMode Mode { get; set; }

    /// <summary>設定温度。</summary>
    public double Target { get; set; }

    /// <summary>温度補正（0.5度ずつ）ができない形式なら true（大まかな運転モードだけ選べる）。古いサーバーは送らない（false）。</summary>
    public bool NoTempStep { get; set; }

    /// <summary>ラインデリアが入っているか。</summary>
    public bool Fan { get; set; }

    /// <summary>室温（0.1度刻み）。</summary>
    public double Temp { get; set; }

    /// <summary>乗車率（%）。分からなければ null。</summary>
    public int? Load { get; set; }
}

/// <summary>列車のモニター（運転士・車掌・添乗へ）。</summary>
public sealed class TrainMonitorState
{
    /// <summary>号車ごとの状態。<b>1号車から順</b>。</summary>
    public List<CarMonitor> Cars { get; set; } = new();

    /// <summary>ゲームの CarStates の並びが、1号車からの順の逆なら true。</summary>
    public bool Reversed { get; set; }

    /// <summary>行先表示の種別（<see cref="TrainDisplay.Types"/> のどれか。分からなければ空）。古いサーバーは送らない（空）。</summary>
    public string Type { get; set; } = "";

    /// <summary>行先表示の行先（駅名。ダイヤにある名前なら <see cref="TrainDisplay.Dests"/> 以外でもそのまま入る）。分からなければ空。</summary>
    public string Dest { get; set; } = "";
}

/// <summary>行先表示の設定（種別・行先）の選び方。</summary>
public static class TrainDisplay
{
    /// <summary>行先表示の種別。</summary>
    public static readonly string[] Types = ["特急", "快急", "急行", "区急", "準急", "普通", "回送", "試運転", "非表示"];

    /// <summary>行先（駅番号の順。28）。駅名と駅番号。「↔」は、短い区間で幕が回らないときの行先。</summary>
    public static readonly (string Name, string Code)[] Dests =
    [
        ("大手橋", "TH01"), ("三番街", "TH02"), ("神宮橋", "TH06"), ("南吉岡", "TH08"), ("高井戸八幡", "TH14"), ("五日市", "TH16"),
        ("出屋敷前", "TH19"), ("緑ヶ丘", "TH24"), ("長野本町", "TH30"), ("長野本町↔大師", "TH30"), ("新長野公園", "TH31"),
        ("六日市町", "TH39"), ("六日市町↔三原台", "TH39"),
        ("大路", "TH45"), ("新大路", "TH46"), ("東井", "TH48"), ("名田", "TH52"), ("下吉沢", "TH53"), ("上吉沢", "TH54"),
        ("赤山町", "TH58"), ("日野森", "TH61"), ("大道寺", "TH65"), ("江ノ原", "TH66"), ("江原検", "TH66S"), ("新野崎", "TH67"),
        ("浜園", "TH70"), ("駒野", "TH75"), ("館浜", "TH76")
    ];

    /// <summary>画面に出す文字（「普通 館浜」「回送 江原検」など。モニターでは回送・試運転にも行先を出す）。非表示は何も出さない（空）。</summary>
    public static string Text(string? type, string? dest)
    {
        type ??= "";
        dest ??= "";
        if (type == "非表示") return "";
        return (type + " " + dest).Trim();
    }
}

/// <summary>行先表示の操作（運転士・車掌 → サーバー）。null の項目は変えない（種別だけ・行先だけを変えられる）。</summary>
public sealed class DisplayCommand
{
    /// <summary>新しい種別（<see cref="TrainDisplay.Types"/> のどれか）。null なら変えない。</summary>
    public string? Type { get; set; }

    /// <summary>新しい行先（<see cref="TrainDisplay.Dests"/> の駅名）。null なら変えない。</summary>
    public string? Dest { get; set; }
}

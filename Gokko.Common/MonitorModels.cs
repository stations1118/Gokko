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

    /// <summary>ラインデリアが入っているか。</summary>
    public bool Fan { get; set; }

    /// <summary>室温（0.1度刻み）。</summary>
    public double Temp { get; set; }

    /// <summary>乗車率（%）。分からなければ null。</summary>
    public int? Load { get; set; }

    /// <summary>空調装置が故障しているか。</summary>
    public bool Fault { get; set; }
}

/// <summary>故障の段階。</summary>
public enum FaultStage
{
    /// <summary>発生中</summary>
    Active,
    /// <summary>リセット中</summary>
    Resetting,
    /// <summary>復帰せず</summary>
    Failed
}

/// <summary>列車に起きている故障（原因は含めない）。</summary>
public sealed class TrainFaultView
{
    public long Id { get; set; }

    /// <summary>故障の種類（"空調装置故障"）。</summary>
    public string Kind { get; set; } = "";

    /// <summary>号車（1〜）。</summary>
    public int Car { get; set; }

    /// <summary>発生したロープレ時刻（"HH:mm:ss"）。時刻がなければ空。</summary>
    public string StartedGameTime { get; set; } = "";

    public FaultStage Stage { get; set; }
}

/// <summary>列車のモニター（運転士・車掌・添乗へ）。</summary>
public sealed class TrainMonitorState
{
    /// <summary>号車ごとの状態。<b>1号車から順</b>。</summary>
    public List<CarMonitor> Cars { get; set; } = new();

    /// <summary>ゲームの CarStates の並びが、1号車からの順の逆なら true。</summary>
    public bool Reversed { get; set; }

    public List<TrainFaultView> Faults { get; set; } = new();
}

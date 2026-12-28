namespace Gokko.Common;

/// <summary>駅係員が勤務できる駅1つ（GET /api/station-platforms）。</summary>
public sealed class StationInfo
{
    /// <summary>駅名（「館浜」など）。</summary>
    public string Name { get; set; } = "";

    /// <summary>駅番号（トランシーバーのチャンネル。古いサーバーは 0）。</summary>
    public int Number { get; set; }

    /// <summary>立てるホーム（担当ホーム）。並びが放送範囲のスイッチの F1〜F3 になる。</summary>
    public List<StationPlatformInfo> Platforms { get; set; } = new();

    /// <summary>放送範囲のスイッチ F1〜F4（いつも4つ）。</summary>
    public List<StationTargetInfo> Targets { get; set; } = new();

    /// <summary>在線を出す番線（「1番線」「上り」など。並びのまま出す）。</summary>
    public List<string> Tracks { get; set; } = new();
}

/// <summary>駅係員が立てるホーム1つ。</summary>
public sealed class StationPlatformInfo
{
    /// <summary>ホームの ID（「館浜 1/2番のりば」など）。</summary>
    public string Id { get; set; } = "";

    /// <summary>ホームの名前（「1/2番のりば」「3番線」「上り」など）。</summary>
    public string Name { get; set; } = "";
}

/// <summary>放送範囲のスイッチの位置1つ（F1〜F4）。</summary>
public sealed class StationTargetInfo
{
    /// <summary>銘板の数字（「1/2」など。ないときは ""）。</summary>
    public string Number { get; set; } = "";

    /// <summary>銘板の縦書きの部分（「番線」「番のりば」「コンコース」「一斉」「上り」など。使わない位置は ""）。</summary>
    public string Text { get; set; } = "";

    /// <summary>放送範囲の表示（「1/2番のりば」「コンコース」など。使わない位置は ""）。</summary>
    public string Name { get; set; } = "";
}

/// <summary>駅にいる列車1本（駅係員の画面の在線に出す）。</summary>
public sealed class StationStaffTrain
{
    public string TrainNumber { get; set; } = "";

    /// <summary>番線の表示（「1番線」「上り」など。<see cref="StationInfo.Tracks"/> のどれか）。</summary>
    public string Track { get; set; } = "";

    /// <summary>止まっているか。</summary>
    public bool Stopped { get; set; }

    /// <summary>扉が開いているか（どこか1つでも）。</summary>
    public bool DoorsOpen { get; set; }

    /// <summary>担当ホームの範囲にいるか（映す列車に選べる）。</summary>
    public bool Standing { get; set; }

    /// <summary>この列車の扉とブレーキを、自分のゲームで映しているか。</summary>
    public bool Mirrored { get; set; }
}

/// <summary>駅係員から見た状態（配信で 0.5 秒ごとに届く）。</summary>
public sealed class StationStaffState
{
    /// <summary>担当ホームの ID（選んでいなければ ""）。</summary>
    public string PlatformId { get; set; } = "";

    /// <summary>勤務駅（担当ホームの駅。選んでいなければ ""）。</summary>
    public string Station { get; set; } = "";

    /// <summary>放送範囲（スイッチの位置。0〜3 が F1〜F4）。</summary>
    public int Target { get; set; }

    /// <summary>自分が放送を流しているか。</summary>
    public bool Broadcasting { get; set; }

    /// <summary>扉とブレーキを映す列車の列番（いなければ ""）。中継（/crew）でこの列番に入り直す。</summary>
    public string MirrorTrain { get; set; } = "";

    /// <summary>映す列車を自分で選んでいれば、その列番（自動なら ""）。</summary>
    public string MirrorChoice { get; set; } = "";

    /// <summary>勤務駅にいる列車（どのホームでも。列番のある運転士の列車だけ）。</summary>
    public List<StationStaffTrain> Trains { get; set; } = new();

    /// <summary>同じ駅に立っている、ほかの駅係員の人数。</summary>
    public int OtherStaff { get; set; }

    /// <summary>発報中の非常停止ボタン（担当駅のものと、自分が押したもの）。</summary>
    public List<StationEmergencyView> Emergencies { get; set; } = new();

    /// <summary>トランシーバーのチャンネル（サーバーがまだ知らなければ 0）。</summary>
    public int TransceiverChannel { get; set; }

    /// <summary>トランシーバー: 同じチャンネルのほかの人が送信中。</summary>
    public bool TransceiverBusy { get; set; }
}

/// <summary>発報中の非常停止ボタン1つ。</summary>
public sealed class StationEmergencyView
{
    public string Station { get; set; } = "";

    /// <summary>「館浜駅 1/2番のりば 非常停止ボタン」。</summary>
    public string Label { get; set; } = "";
}

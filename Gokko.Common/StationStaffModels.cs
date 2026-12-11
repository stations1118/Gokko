namespace Gokko.Common;

/// <summary>駅係員が立てるホーム1つ（GET /api/station-platforms）。</summary>
public sealed class StationPlatformInfo
{
    /// <summary>ホームの ID（表の名前のまま）。</summary>
    public string Id { get; set; } = "";

    /// <summary>表示名（「館浜駅1/2番のりば」など）。</summary>
    public string Name { get; set; } = "";
}

/// <summary>ホームの範囲にいる列車1本（駅係員の画面に出す）。</summary>
public sealed class StationStaffTrain
{
    public string TrainNumber { get; set; } = "";

    /// <summary>番線（番線のない駅は ""）。</summary>
    public string Track { get; set; } = "";

    /// <summary>先頭から6両停目までの残り（m。過ぎていれば負）。</summary>
    public float Head { get; set; }

    /// <summary>最後尾から6両停目までの残り（m）。</summary>
    public float Tail { get; set; }

    /// <summary>運転士（先頭）が範囲の中にいるか。</summary>
    public bool HeadInside { get; set; }

    /// <summary>車掌（最後尾）が範囲の中にいるか。</summary>
    public bool TailInside { get; set; }

    /// <summary>この列車の扉とブレーキを、自分のゲームで映しているか。</summary>
    public bool Mirrored { get; set; }
}

/// <summary>駅係員から見た状態（配信で 0.5 秒ごとに届く）。</summary>
public sealed class StationStaffState
{
    /// <summary>立っているホームの ID（選んでいなければ ""）。</summary>
    public string PlatformId { get; set; } = "";

    public string PlatformName { get; set; } = "";

    /// <summary>自分が放送を流しているか。</summary>
    public bool Broadcasting { get; set; }

    /// <summary>扉とブレーキを映す列車の列番（いなければ ""）。中継（/crew）でこの列番に入り直す。</summary>
    public string MirrorTrain { get; set; } = "";

    /// <summary>ホームの範囲にいる列車（列番のある運転士の列車だけ）。</summary>
    public List<StationStaffTrain> Trains { get; set; } = new();

    /// <summary>同じホーム（同じ番線を受け持つホームも）に立っている、ほかの駅係員の人数。</summary>
    public int OtherStaff { get; set; }
}

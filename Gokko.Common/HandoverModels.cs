namespace Gokko.Common;

/// <summary>
/// 駅での乗務員の交代の状態（その人から見たもの）。
/// 交代する2人がどちらも交代ボタンを押し、乗ってきた列車が停車してブレーキが入っていれば、サーバーが交代を成立させる。
/// </summary>
public sealed class HandoverState
{
    /// <summary>交代の相手（「運転士　山田」など）。空なら、いまは交代ボタンを押せない。</summary>
    public string Partner { get; set; } = "";

    /// <summary>自分が交代ボタンを押したか。</summary>
    public bool Pressed { get; set; }

    /// <summary>相手が交代ボタンを押したか。</summary>
    public bool PartnerPressed { get; set; }

    /// <summary>まだ成立できない理由（停車していないなど）。空なら、双方が押せば成立する。</summary>
    public string Blocked { get; set; } = "";

    /// <summary>交代した人へ: 交代が成立した（成立から数秒の間だけ true。お知らせに使う）。</summary>
    public bool Completed { get; set; }

    /// <summary>交代を待つ人へ: 到着する列車の列番。自分のゲームのブレーキとドアを、この列車の運転士に合わせる。なければ null。</summary>
    public string? WatchTrain { get; set; }

    /// <summary>
    /// 交代を終えた人へ: 自分のゲームで追従する列車の列番（添乗と同じ扱いになる）。"" なら追従しない（折り返す列車・追従を終えた）。
    /// 交代していなければ null。運転画面を出ると、サーバーが元の役に戻して null になる。
    /// </summary>
    public string? FollowTrain { get; set; }
}

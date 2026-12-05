namespace Gokko.Server.Services;

/// <summary>人間卒業モードの区間。司令用管理画面で区間ごとに許可し、区間の駅は、画面（tid.html?ctc=区間ID）から申請して動く。</summary>
public sealed record GraduateSection(string Id, string Name, string[] Stations);

/// <summary>
/// 人間卒業モード: 自動進路で取っている進路を、人が1人で、在線位置の画面のボタンから全部取る。
/// 動くのは、司令用管理画面でその駅を含む区間を許可していて、かつ画面から申請が出ているとき。
/// 申請は信号制御盤の解放の鍵（R）と同じ働きで、その駅を自動の進路から切り離す（<see cref="CentralControl.IsPanelControlled"/>）。
/// 進路の取り方は信号制御盤と同じ（同じ <see cref="RelayStation"/> を扱う）。
/// </summary>
public static class GraduateSections
{
    /// <summary>
    /// 区間の一覧。いまは大道寺の試作だけ。あとで 館浜〜大道寺・藤江〜三郷・館浜〜三郷 を足す
    /// （区間は重なってよい。駅は、許可した区間のどれかに入っていれば動く）。
    /// </summary>
    public static readonly IReadOnlyList<GraduateSection> All =
    [
        new("TH65", "大道寺（試作）", ["TH65"]),
    ];

    public static GraduateSection? Get(string id) => All.FirstOrDefault(s => s.Id == id);
}

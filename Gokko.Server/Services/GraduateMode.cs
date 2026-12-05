namespace Gokko.Server.Services;

/// <summary>人間卒業モードの区間。司令用管理画面で区間ごとに許可し、区間の駅は、画面（tid.html?ctc=区間ID）から申請して動く。</summary>
public sealed record GraduateSection(string Id, string Name, string[] Stations);

/// <summary>
/// 人間卒業モード: 自動進路で取っている進路を、人が在線位置の画面のボタンから全部取る。
/// 動くのは、司令用管理画面でその駅を含む区間を許可していて、かつ画面から申請が出ているとき。
/// 司令員がいないときは、申請だけで、区間の自動の進路が全部解けたらサーバーが区間を許可する（StationRelease）。
/// 申請は信号制御盤の解放の鍵（R）と同じ働きで、その駅を自動の進路から切り離す（<see cref="CentralControl.IsPanelControlled"/>）。
/// 進路の取り方は信号制御盤と同じ（同じ <see cref="RelayStation"/> を扱う）。三郷は信号制御盤がなく、この画面だけで扱う（wwwroot/ctc/stations）。
/// 駅扱い（信号制御盤の解放の鍵が R）の駅は、信号制御盤の操作だけが効き、この画面からは扱えない。
/// </summary>
public static class GraduateSections
{
    private static readonly string[] TatehamaDaidoji = ["TH76", "TH75", "TH71", "TH70", "TH67", "TH66S", "TH65"];
    private static readonly string[] FujieMisato = ["TH64", "TH63", "TH62", "TH61", "TH59", "TH58", "TH57"];

    /// <summary>
    /// 区間の一覧。2人のときは 館浜〜大道寺 と 藤江〜三郷、1人のときは 館浜〜三郷
    /// （区間は重なってよい。駅は、許可した区間のどれかに入っていれば動く）。
    /// この並びで、司令用管理画面と、信号扱いの出勤（総合指令所サーバー）の区間の選択肢に出す。
    /// </summary>
    public static readonly IReadOnlyList<GraduateSection> All =
    [
        new("TH76-TH57", "館浜〜三郷", [.. TatehamaDaidoji, .. FujieMisato]),
        new("TH76-TH65", "館浜〜大道寺", TatehamaDaidoji),
        new("TH64-TH57", "藤江〜三郷", FujieMisato),
    ];

    public static GraduateSection? Get(string id) => All.FirstOrDefault(s => s.Id == id);
}

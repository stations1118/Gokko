using System.Text;
using Gokko.Common;
using Gokko.Server;
using Gokko.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gokko.Tests;

/// <summary>
/// 内線の番号帳（CSV）と、番号ごとの電話。同じ駅の信号扱所と改札が別の電話になること、誤りのある CSV では何も変わらないこと、
/// 通話中・呼出中に番号帳を差し替えても壊れないこと。司令の行の選び方、ショートカット、同じ場所の代理応答と内線、駅の携帯電話（台数・番号・持ち出しと返却）。番号は架空。--data で見る。
/// </summary>
public static class PhoneBookCheck
{
    private const string Head = "番号,場所,電話機,電話帳,備考\r\n";
    private const string Base = Head + "100,司令所,司令,○,\r\n201,館浜駅,信号扱所,○,\r\n202,館浜駅,改札,○,\r\n301,大道寺駅,信号扱所,○,\r\n9001,大道寺列車区,乗務員詰所,,\"内勤, 日中\"\r\n";

    public static int Run(string root)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        foreach (var check in new Action<string, Action<bool, string>>[] { Old, Csv, Calls, Swap, Office, Shortcuts, Pickup, Intercom, MobileBook, MobileCalls, MobileHolding })
        {
            try { check(root, Need); }
            catch (Exception e) { bad.Add(e.ToString()); }
        }

        Console.WriteLine($"内線の番号帳: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    /// <summary>CSV がなければ、前の形式の番号のまま動く。</summary>
    private static void Old(string root, Action<bool, string> need)
    {
        using (var w = new World(root))
        {
            need(w.Book.Current.Dispatcher == "100" && w.Book.Current.Panel("TH76")?.Number == "76", "何もないとき、初めの番号（司令 100・館浜 76）にならない");
            w.Panel("p", "TH76");
            need(w.View("p") is { Number: "76", CanUse: true }, "何もないとき、館浜の盤の電話が 76 にならない");
        }

        using var old = new World(root, dir => File.WriteAllText(Path.Combine(dir, "Extensions.json"), """{"Dispatcher":"111","Stations":{"TH76":"222"}}"""));
        need(old.Book.Current.Dispatcher == "111" && old.Book.Current.Panel("TH76")?.Number == "222" && old.Book.Current.Panel("TH65")?.Number == "65", "Extensions.json の番号を引き継がない");
        var csv = old.Book.Export();
        need(old.Import(csv).Count == 0 && old.Book.Current.Panel("TH76")?.Number == "222", "前の形式の番号を書き出した CSV を、そのまま読み込めない");

        using var broken = new World(root, dir =>
        {
            File.WriteAllText(Path.Combine(dir, "Extensions.json"), """{"Dispatcher":"111","Stations":{}}""");
            File.WriteAllText(Path.Combine(dir, "PhoneBook.csv"), Head + "x,司令所,司令,○,");
        });
        need(!broken.Book.FromCsv && broken.Book.LoadErrors.Count > 0 && broken.Book.Current.Dispatcher == "111", "起動したときの CSV に誤りがあると、前の形式の番号にならない");
    }

    private static void Csv(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        need(w.Import(Base).Count == 0 && w.Book.Current.Entries.Count == 5, "BOM なしの UTF-8 を読めない");
        need(w.Import([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(Base)]).Count == 0, "BOM ありの UTF-8 を読めない");
        need(w.Import(CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetBytes(Base)).Count == 0 && w.Book.Current.ByNumber("202")?.Label == "館浜駅 改札", "Shift_JIS を読めない");
        need(w.Book.Current.Entries[^1] is { Listed: false, Note: "内勤, 日中" }, "備考・電話帳の空欄を読めない");
        need(new ExtensionBook(w.Dir, w.Stations).Current.Entries.SequenceEqual(w.Book.Current.Entries), "保存した番号帳を読み直すと、中身が変わる");

        // 誤り: 行番号とわけを出し、前の番号帳のまま
        var before = w.Book.Current;
        var file = File.ReadAllBytes(Path.Combine(w.Dir, ExtensionBook.FileName));
        foreach (var (rows, want) in new[]
        {
            ("100,司令所,司令,○,\n201,館浜駅,改札,○,\n\n201,駒野駅,改札,○,", "5行目: 番号 201 が 3行目と重複"),
            ("100,司令所,司令,○,\n12345678,館浜駅,改札,○,", "3行目: 番号「12345678」"),
            ("100,司令所,司令,○,\n12a,館浜駅,改札,○,", "3行目: 番号「12a」"),
            ("100,司令所,司令,○,\n,館浜駅,改札,○,", "3行目: 番号が空"),
            ("100,司令所,司令,○,\n5,,改札,○,", "3行目: 場所が空"),
            ("100,司令所,司令,○,\n5,館浜駅,,○,", "3行目: 電話機が空"),
            ("100,司令所,司令,○,\n5,館浜駅,改札,×,", "3行目: 電話帳「×」"),
            ("100,司令所,司令,○,\n101,司令所,司令,○,", "3行目: 電話機「司令」"),
            ("100,司令所,司令,○,\n5,館浜駅,信号扱所,○,\n6,館浜,信号扱所,○,", "4行目: 館浜 の「信号扱所」"),
            ("5,館浜駅,改札,○,", "「司令」の行がありません"),
            ("100,司令所,司令,○,\n5,館浜駅,改札,○,\"メモ\n6,駒野駅,改札,○,\n", "3行目: 「\"」が閉じていません"),
        })
            need(w.Import(Head + rows).Any(e => e.Contains(want)), $"誤り「{want}」を知らせない");
        need(w.Import("").Count > 0 && w.Import("番号,場所\n1,a").Any(e => e.Contains("電話機")), "空・列の足りない CSV を断らない");
        need(ReferenceEquals(before, w.Book.Current) && file.SequenceEqual(File.ReadAllBytes(Path.Combine(w.Dir, ExtensionBook.FileName))), "誤りのある CSV で、番号帳が変わった");

        // 知らせ
        need(w.Book.Current.Notices.Any(n => n.Contains("「信号扱所」の行がない駅") && n.Contains("駒野駅")), "信号扱所の行がない駅を知らせない");
        var many = Base + string.Concat(Enumerable.Range(1, 30).Select(i => $"{5000 + i},館浜駅,電話{i},○,\n")) + "77,架空駅,信号扱所,,\n";
        need(w.Import(many).Count == 0 && w.Book.Current.Notices.Any(n => n.Contains("37行目: 架空駅")), $"盤のない信号扱所を知らせない（{string.Join(" / ", w.Book.Current.Notices)}）");
        need(!w.Book.Current.Notices.Any(n => n.Contains("司令の電話は") || n.Contains("32件")), $"要らない知らせが出る（{string.Join(" / ", w.Book.Current.Notices)}）");
    }

    private static void Calls(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        w.Import(Base);
        w.Panel("盤", "TH76");
        w.Phone("改札1", "202");
        w.Phone("改札2", "202");
        w.Phone("詰所", "9001");
        need(w.View("盤") is { Number: "201", Label: "館浜駅" } && w.View("改札1") is { Number: "202", Label: "館浜駅 改札" }, "同じ駅の信号扱所と改札が、別の番号にならない");
        need(w.View("盤").Directory.Select(d => d.Number).SequenceEqual(["100", "202", "301"]), "電話帳が ○ の行だけ（自分は除く）にならない");
        need(w.X.AddPhone("x", w.Book.Current.ByNumber("100")!, "10000001") != null && w.X.AddPhone("x", new PhoneEntry("202", "駒野駅", "改札", false, ""), "10000001") != null, "司令・番号帳にない番号で開けてしまう");

        // 201 → 202: 2台とも鳴り、先に出た方につながる
        need(w.X.Dial("盤", "202").Ok && w.Status("改札1") == "incoming" && w.Status("改札2") == "incoming", "改札の電話機が全部は鳴らない");
        need(w.X.Answer("改札2", w.Id("改札2")).Ok && w.Status("改札1") == "" && w.Status("盤") == "talking", "先に出た人につながらない");
        need(w.X.Route("盤", w.Voice("盤")).SequenceEqual(["改札2"]), "声が、出た人だけに届かない");
        need(w.X.Hold("盤", w.Id("盤"), true).Ok && w.View("改札2").Calls[0].PeerHeld, "保留にならない");
        need(w.X.Hold("盤", w.Id("盤"), false).Ok && w.X.Transfer("盤", w.Id("盤"), "9001").Ok && w.Status("詰所") == "incoming", "電話帳に出さない番号へ転送できない");
        need(w.X.Answer("詰所", w.Id("詰所")).Ok && w.Status("改札2") == "talking", "転送先とつながらない");
        w.X.Hangup("詰所", w.Id("詰所"));

        need(w.X.Dial("改札1", "202").Message == "自分の番号です", "自分の番号を断らない");
        need(w.X.Dial("盤", "301").Message.Contains("出られる人がいません"), "誰も開いていない番号を断らない");

        // 乗務中の運転士が、改札の電話機も開く: 携帯（社員番号）と電話機は別の電話
        w.Players.Add("運転士", ShareMode.Shared, "10000002");
        w.Phone("運転士の電話機", "301", "10000002");
        need(w.View("運転士") is { Number: "10000002", CanUse: true } && w.View("運転士の電話機").Number == "301", "電話機を開くと、本人の携帯が使えない");
        need(w.X.Dial("運転士", "301").Ok && w.X.Answer("運転士の電話機", w.Id("運転士の電話機")).Ok, "携帯から番号帳の電話機へかけられない");
        w.X.Hangup("運転士", w.Id("運転士"));

        // 司令の一斉呼出は、信号扱所だけ
        w.Radio.AddDispatcher("司令", "10000003");
        need(w.X.Page("司令").Ok && w.Status("盤") == "incoming" && w.Status("運転士の電話機") == "incoming" && w.Status("改札1") == "" && w.Status("詰所") == "", "一斉呼出が、信号扱所だけを呼ばない");
        w.X.Hangup("司令", w.Id("司令"));
        need(w.X.Dial("改札1", "100").Ok && w.Status("司令") == "incoming", "番号帳の司令の番号で、司令にかからない");
    }

    /// <summary>通話中・呼出中の差し替え。</summary>
    private static void Swap(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        w.Import(Base);
        w.Panel("盤", "TH76");
        w.Panel("大道寺", "TH65");
        w.Phone("改札", "202");
        w.Phone("詰所", "9001");
        w.X.Dial("盤", "202");
        w.X.Answer("改札", w.Id("改札"));
        w.X.Dial("詰所", "301");

        // 番号が変わっても、通話も呼出も続く
        need(w.Import(Base.Replace("201,", "211,").Replace("202,", "212,").Replace("301,", "311,")).Count == 0, "差し替えられない");
        need(w.Status("盤") == "talking" && w.View("改札") is { Number: "212" } v && v.Calls[0].PeerNumber == "211", "番号を変えると、通話が切れる（または番号が古いまま）");
        need(w.Status("大道寺") == "incoming" && w.X.Answer("大道寺", w.Id("大道寺")).Ok, "番号を変えると、呼出が切れる");

        // 改札がなくなり、212 が別の電話機になった: 話している通話は切るまで続き、そのあとは使えない
        need(w.Import(Base.Replace("201,", "211,").Replace("202,館浜駅,改札", "212,駒野駅,改札")).Count == 0, "差し替えられない");
        need(w.Status("改札") == "talking" && w.X.Route("改札", w.Voice("改札")).SequenceEqual(["盤"]), "電話機がなくなると、話している通話が切れる");
        need(w.X.Hold("改札", w.Id("改札"), true).Ok && w.X.Hold("改札", w.Id("改札"), false).Ok, "電話機がなくなると、保留から戻れない");
        need(w.X.Hangup("改札", w.Id("改札")).Ok && w.View("改札") is { CanUse: false, Number: "" } && !w.X.Dial("改札", "211").Ok, "番号帳からなくなった電話機が、まだ使える");

        // 呼出中に、その番号が別の電話機のものになった: 違う電話機を鳴らさない
        w.Import(Base);
        w.Phone("駒野", "202");
        w.X.Hangup("詰所", w.Id("詰所"));
        need(w.X.Dial("大道寺", "202").Ok && w.Status("駒野") == "incoming", "前提: 改札が鳴っている");
        w.Import(Base.Replace("202,館浜駅,改札", "202,駒野駅,改札"));
        w.Phone("別", "202");
        need(w.Status("別") == "" && w.Status("大道寺") == "", "呼出中の番号が別の電話機に替わると、違う電話機が鳴る");

        // なくなった電話機は、行を戻すと使える。同じ名前の電話機がいくつもあるときは、番号が変わっても別の番号に移らない
        w.Import(Base + "9002,大道寺列車区,乗務員詰所,,\n");
        need(w.View("詰所") is { Number: "9001", CanUse: true } && w.View("改札") is { Number: "202", CanUse: true }, "行を戻しても、電話機が使えない");
        w.Import(Base.Replace("9001,", "9003,") + "9002,大道寺列車区,乗務員詰所,,\n");
        need(!w.View("詰所").CanUse, "同じ名前の別の電話機に移ってしまう");
        w.Import(Base);

        // 一斉呼出の途中
        w.Radio.AddDispatcher("司令", "10000003");
        w.X.Page("司令");
        w.Import(Base.Replace("201,", "211,").Replace("301,大道寺駅,信号扱所,○,\r\n", ""));
        need(w.Status("盤") == "incoming" && w.Status("大道寺") == "" && w.X.Answer("盤", w.Id("盤")).Ok && w.Status("司令") == "talking", "一斉呼出の途中で差し替えると、呼出が壊れる");
        w.X.Hangup("司令", w.Id("司令"));

        // 信号扱所の行がない駅の盤
        w.Import(Base.Replace("201,館浜駅,信号扱所,○,\r\n", ""));
        need(w.View("盤") is { CanUse: false, Reason.Length: > 0 }, "信号扱所の行がない駅の盤で、電話が使えてしまう");
    }

    /// <summary>「司令」の行がない番号帳は、場所が「司令所」の初めの行が司令の電話。</summary>
    private static void Office(string root, Action<bool, string> need)
    {
        const string book = Head + "201,館浜駅,信号扱所,○,\n4001,司令所,管区卓,○,\n4002,司令所,別の卓,○,\n";
        using var w = new World(root);
        need(w.Import(book).Count == 0 && w.Book.Current.Dispatcher == "4001", "「司令」の行がない番号帳で、司令所の初めの行が司令にならない");
        need(w.Book.Current.Notices.Contains("司令の電話は 4001（管区卓）です"), $"どれを司令の電話にしたか知らせない（{string.Join(" / ", w.Book.Current.Notices)}）");
        need(w.Book.Current.ByNumber("4001")!.Label == "司令所 管区卓", "電話機が「司令」でない行の名前が、場所だけになる");
        need(new ExtensionBook(w.Dir, w.Stations).Current.Dispatcher == "4001", "読み直すと、司令の電話が変わる");
        w.Radio.AddDispatcher("司令", "10000003");
        w.Panel("盤", "TH76");
        need(w.View("司令") is { Number: "4001", Label: "管区卓", Place: "司令所", CanIntercom: true }, "司令の端末の名前・番号が、司令の行にならない");
        need(w.X.AddPhone("x", w.Book.Current.ByNumber("4001")!, "10000001") != null, "司令の行をページで開けてしまう");
        w.Phone("別の卓", "4002");
        need(w.X.Dial("盤", "4001").Ok && w.Status("司令") == "incoming" && w.View("別の卓").Nearby is [{ Number: "4001", Label: "管区卓", Peer: "館浜駅" }], "司令の行の番号にかけて、司令が鳴らない");
        w.X.Hangup("盤", w.Id("盤"));
        need(w.View("盤").Shortcuts[^1] is { Number: "4001", Label: "司令", Kind: "dispatcher" }, "ショートカットの最後が「司令」にならない");

        // 開いている番号が、差し替えで司令の行になった
        need(w.Import(book.Replace("4001,司令所,管区卓,○,\n", "")).Count == 0 && w.Book.Current.Dispatcher == "4002", "差し替えられない");
        need(w.View("別の卓") is { CanUse: false, Number: "", Reason: "司令の電話は開けません" }, "司令の行になった電話機が、まだ使える");
        need(!w.Import(Head + "201,館浜駅,信号扱所,○,\n").SequenceEqual([]) && w.Book.Current.Dispatcher == "4002", "司令にできる行がない番号帳を読み込んでしまう");
    }

    private static void Shortcuts(string root, Action<bool, string> need)
    {
        const string book = Head +
            "100,司令所,司令,○,\n110,司令所,別の卓,○,\n201,館浜駅,信号扱所,○,\n202,館浜,西改札,○,\n203,館浜駅,中央改札,○,\n204,館浜駅,内勤,○,\n205,館浜駅,詰所,,\n" +
            "301,駒野駅,信号扱所,○,\n302,駒野駅,改札,○,\n303,駒野駅,内勤,○,\n401,河原崎,山側,○,\n402,河原崎,海側,○,\n501,海岸公園,信号扱所,○,\n601,虹ケ浜,改札,○,\n" +
            "701,津崎駅,改札,○,\n702,津崎駅,信号扱所,○,\n801,架空検車区,事務室,○,\n802,架空検車区,休憩室,○,\n901,沿線電話機,1号,○,\n902,沿線電話機,2号,○,\n";
        using var w = new World(root);
        need(w.Import(book).Count == 0, "差し替えられない");
        string Keys(string number) => string.Join(",", w.Book.Current.Shortcuts(number).Select(s => $"{s.Number}:{s.Label}"));
        void Want(string number, string want) => need(Keys(number) == want, $"{number} のショートカットが違う: {Keys(number)}");

        Want("201", "202:西改札,203:中央改札,204:内勤,702:津崎駅,501:海岸公園,301:駒野駅,100:司令");
        Want("202", "201:信号扱所,203:中央改札,204:内勤,601:虹ケ浜 改札,401:河原崎 山側,402:河原崎 海側,302:駒野駅 改札,100:司令");
        Want("402", "401:山側,601:虹ケ浜 改札,302:駒野駅 改札,202:館浜 西改札,203:館浜駅 中央改札,100:司令"); // 近い3駅を選び、駅順に並べる
        Want("100", "702:津崎駅,501:海岸公園,301:駒野駅,201:館浜駅,110:別の卓");
        Want("110", "702:津崎駅,501:海岸公園,301:駒野駅,201:館浜駅,100:司令");
        Want("801", "802:休憩室,702:津崎駅,501:海岸公園,301:駒野駅,201:館浜駅,100:司令");
        Want("901", "702:津崎駅,501:海岸公園,301:駒野駅,201:館浜駅,100:司令");
        need(w.Book.Current.Shortcuts("100")[0].Kind == "station" && w.Book.Current.Shortcuts("999").Count == 0, "種類・ない番号のショートカットが違う");
        need(w.Import(Head + "4001,司令所,管区司令A卓,○,\n4002,司令所,管区司令A卓 長,○,\n4003,司令所,管区司令B卓,○,\n").Count == 0 && Keys("4001") == "4002:A卓 長,4003:B卓", "司令所の名前の、同じ始まりが省かれない: " + Keys("4001"));
        need(w.Import(book).Count == 0, "番号帳を戻せない");
        need(ReferenceEquals(w.Book.Current.Shortcuts("201"), w.Book.Current.Shortcuts("201")), "ショートカットを毎回作り直す");

        w.Panel("盤", "TH76");
        need(w.View("盤").Shortcuts.Count == 7, "盤の状態にショートカットが入らない");
        w.Players.Add("運転士", ShareMode.Shared, "10000002");
        need(w.View("運転士") is { Shortcuts.Count: 0, Place: "", CanIntercom: false }, "乗務員の携帯に、場所の機能が付く");

        var many = book + string.Concat(Enumerable.Range(1, 30).Select(i => $"{5000 + i},館浜駅,電話{i},○,\n"));
        need(w.Import(many).Count == 0 && w.Book.Current.Shortcuts("201") is { Count: 23 } full && full[^1].Label == "司令" && full[0].Label == "西改札", "23件を超えるとき、最後が司令にならない");

        var position = ExtensionStations.Positions(GameData.Load(Path.Combine(root, "Gokko.Server", "Data")).Line);
        need(position("館浜") == 76 && position("館浜駅") == 76 && position("江ノ原信号場") == 65.5 && position("江ノ原") == 66 && position("架空検車区") == null, "駅の位置が違う");
    }

    private const string Place = Head +
        "100,司令所,司令,○,\n201,館浜駅,信号扱所,○,\n202,館浜駅,改札,○,\n203,館浜,内勤,○,\n301,大道寺駅,信号扱所,○,\n302,大道寺駅,改札,○,\n";

    private static void Pickup(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        w.Import(Place);
        w.Panel("盤", "TH76");
        w.Panel("大道寺", "TH65");
        bool Present(string id, string number) => w.View(id).Directory.First(d => d.Number == number).Present;

        need(!Present("盤", "202") && w.X.Dial("盤", "202").Message.Contains("出られる人がいません"), "かけた本人しかいない場所にかけられる");
        need(Present("大道寺", "202"), "同じ場所の電話機があるのに、出られる人がいないことになる");

        // 改札はだれも開いていないが、同じ場所の盤があるので呼べる
        need(w.X.Dial("大道寺", "202").Ok && w.View("盤").Calls.Count == 0, "同じ場所の電話機の Calls に出る");
        need(w.View("盤").Nearby is [{ Number: "202", Label: "改札", Peer: "大道寺駅", PeerNumber: "301" }], "同じ場所の着信が Nearby に出ない");
        need(w.View("大道寺").Nearby.Count == 0, "かけた本人の Nearby に出る");
        w.Phone("内勤", "203");
        w.Phone("大道寺改札", "302");
        w.Players.Add("運転士", ShareMode.Shared, "10000002");
        var call = w.Id("大道寺");
        need(w.View("内勤").Nearby.Count == 1 && w.View("大道寺改札").Nearby.Count == 0 && w.View("運転士").Nearby.Count == 0, "Nearby の出る場所が違う");
        need(!w.X.Answer("盤", call).Ok && w.Status("大道寺") == "outgoing", "Answer で、ほかの番号の着信を取れる");
        need(!w.X.Pickup("大道寺改札", call).Ok && !w.X.Pickup("運転士", call).Ok && !w.X.Pickup("大道寺", call).Ok, "別の場所・乗務員・かけた本人が取れる");
        need(w.X.Pickup("盤", call).Ok && w.Status("盤") == "talking" && w.Status("大道寺") == "talking" && w.View("大道寺").Calls[0].PeerNumber == "201", "代理応答でつながらない");
        need(w.View("内勤").Nearby.Count == 0 && w.X.Pickup("内勤", call).Message == "この着信には、ほかの人が出ました", "取ったあとも、Nearby に残る・もう一度取れる");
        need(w.X.Route("盤", w.Voice("盤")).SequenceEqual(["大道寺"]), "取った人の声が届かない");

        // 取ると、ほかの通話は保留
        w.X.Dial("大道寺改札", "202");
        need(w.X.Pickup("盤", w.Id("大道寺改札")).Ok && w.View("盤").Calls.Select(c => c.Status).SequenceEqual(["held", "talking"]), "代理応答で、前の通話が保留にならない");
        w.X.Hangup("大道寺改札", w.Id("大道寺改札"));
        w.X.Hangup("大道寺", call);
        need(w.X.Pickup("盤", call).Message == "この着信は切れました", "切れた着信を取れる");

        // 同じ場所の電話機がなくなると、呼び出しをやめる
        need(w.X.Dial("大道寺", "202").Ok, "呼べない");
        w.X.RemoveBrowser("内勤");
        need(w.Status("大道寺") == "outgoing", "同じ場所の電話機が残っているのに、呼び出しが切れる");
        w.X.RemoveBrowser("盤");
        need(w.Status("大道寺") == "", "出られる人がいないのに、呼び出しが続く");

        // 転送: 自分しかいない場所には回せない
        w.Panel("盤", "TH76");
        w.X.Dial("大道寺", "201");
        w.X.Answer("盤", w.Id("盤"));
        need(!w.X.Transfer("盤", w.Id("盤"), "202").Ok && w.Status("大道寺") == "talking", "自分しかいない場所へ転送できる");
        w.Phone("内勤", "203");
        need(w.X.Transfer("盤", w.Id("盤"), "202").Ok && w.View("内勤").Nearby.Count == 1 && w.View("盤").Nearby.Count == 1, "同じ場所の番号へ転送できない");
        w.X.Hangup("大道寺", w.Id("大道寺"));

        // 一斉呼出は、信号扱所を開いている駅だけで、代理応答はできない
        w.X.RemoveBrowser("盤");
        w.Radio.AddDispatcher("司令", "10000003");
        need(w.X.Page("司令").Ok && w.View("内勤") is { Calls.Count: 0, Nearby.Count: 0 }, "信号扱所を開いていない駅が、一斉呼出の対象になる");
        need(!w.X.Pickup("内勤", w.Id("司令")).Ok, "一斉呼出を代理応答できる");
    }

    private static void Intercom(string root, Action<bool, string> need)
    {
        using var w = new World(root);
        w.Import(Place);
        w.Panel("盤", "TH76");
        w.Panel("大道寺", "TH65");
        need(w.X.Intercom("大道寺").Message == "同じ場所に、ほかの電話機がありません", "1台だけで内線を始められる");
        w.Players.Add("運転士", ShareMode.Shared, "10000002");
        need(w.X.Intercom("運転士").Message == "この電話機では内線の呼び出しを使えません", "乗務員が内線を使える");
        w.Phone("内勤", "203");
        w.Phone("改札", "202");
        w.X.Dial("改札", "301"); // 改札は呼び出し中

        IEnumerable<string> To(string id, long call)
        {
            w.Clock.Advance(2);
            return w.X.Route(id, new TrainRadioPacket { SessionId = call, Opus = [1] }).Order(StringComparer.Ordinal);
        }

        need(w.X.Intercom("盤").Ok, "内線を始められない");
        var intercom = w.Id("盤");
        need(w.View("盤") is { Intercom: null, Calls: [{ IsIntercom: true, Status: "talking", Peer: "呼び出し中" }] }, "かけた人の表示が違う");
        need(w.View("内勤").Intercom is { Caller: "信号扱所", Hear: true, Answered: false, Count: 1 } i && i.Speakers.SequenceEqual(["盤"]) && w.View("内勤").Calls.Count == 0, "聞く側の表示が違う");
        need(w.View("改札").Intercom is { Hear: false, Speakers.Count: 0 }, "通話中の電話機に声が行く");
        need(w.View("大道寺").Intercom == null && w.View("内勤").Nearby.All(n => n.CallId != intercom), "ほかの場所・Nearby に内線が出る");
        need(w.X.Route("盤", new TrainRadioPacket { SessionId = intercom, Opus = [1] }).Count == 0, "呼び出し音のあいだの声が流れる");
        need(To("盤", intercom).SequenceEqual(["内勤"]) && !To("内勤", intercom).Any(), "声の宛先が違う（参加前）");
        need(!w.X.Answer("内勤", intercom).Ok && !w.X.Pickup("内勤", intercom).Ok, "内線を応答・代理応答で取れる");

        need(w.X.Intercom("内勤").Ok && w.View("内勤") is { Intercom: null, Calls: [{ IsIntercom: true, Peer: "信号扱所" }] }, "参加できない");
        need(w.View("改札").Intercom is { Answered: true, Hear: false, Count: 2 } && To("盤", intercom).SequenceEqual(["内勤"]) && To("内勤", intercom).SequenceEqual(["盤"]), "参加したあとも、ほかへ声が行く");
        need(w.X.Intercom("改札").Ok && w.View("改札").Calls.Select(c => c.Status).SequenceEqual(["held", "talking"]), "参加しても、前の通話が保留にならない");
        need(To("盤", intercom).SequenceEqual(new[] { "内勤", "改札" }.Order(StringComparer.Ordinal)) && w.View("盤").Calls[0].Peer.Split('、').Length == 2, "3人の内線にならない");
        need(w.X.Hold("盤", intercom, true).Message == "内線は保留にできません" && w.X.Transfer("盤", intercom, "301").Message == "内線は転送できません", "内線を保留・転送できる");

        need(w.X.Hangup("盤", intercom).Ok && w.Status("内勤") == "talking" && w.View("盤").Intercom is { Answered: true, Count: 2 }, "始めた人が抜けると、内線が終わる");
        need(w.X.Intercom("盤").Ok, "抜けたあと参加できない");
        w.Import(Place);
        need(w.View("内勤").Calls is [{ IsIntercom: true }], "番号帳の差し替えで、内線が切れる");
        need(w.X.Dial("盤", "301").Ok && w.View("盤").Calls is [{ IsIntercom: false }], "別の番号にかけても、内線から抜けない");
        w.X.RemoveBrowser("内勤");
        need(w.View("改札").Calls.All(c => !c.IsIntercom) && w.View("盤").Intercom == null, "1人になっても内線が終わらない");

        // 着信に出ると抜ける
        w.X.Hangup("盤", w.Id("盤"));
        w.X.Hangup("改札", w.Id("改札"));
        w.Phone("内勤", "203");
        w.X.Intercom("盤");
        w.X.Intercom("内勤");
        w.X.Dial("大道寺", "201");
        need(w.X.Answer("盤", w.Id("大道寺")).Ok && w.View("盤").Calls is [{ IsIntercom: false }] && w.View("内勤").Calls.Count == 0, "着信に出ても、内線から抜けない");
        w.X.Hangup("盤", w.Id("盤"));

        // だれも参加しなければ 45秒で終わる
        w.X.Intercom("盤");
        w.Clock.Advance(44);
        need(w.View("盤").Calls.Count == 1, "45秒より前に終わる");
        w.Clock.Advance(2);
        need(w.View("盤").Calls.Count == 0 && w.View("内勤").Intercom == null, "45秒たっても終わらない");

        // 始めた人が、だれも参加しないうちに抜けると終わる
        w.X.Intercom("盤");
        need(w.X.Hangup("盤", w.Id("盤")).Ok && w.View("内勤").Intercom == null, "取り消しても残る");

        // 同じ番号を開いた別の人も、呼び出す相手
        w.Phone("改札の2人目", "302");
        w.Phone("改札の1人目", "302");
        w.X.RemoveBrowser("大道寺");
        need(w.X.Intercom("改札の1人目").Ok && w.View("改札の2人目").Intercom is { Caller: "改札", Hear: true }, "同じ番号の電話機を呼べない");
    }

    private const string Mobiles = Head +
        "100,司令所,司令,○,\n201,館浜駅,信号扱所,○,\n202,館浜,改札,○,\n301,大道寺駅,信号扱所,○,\n302,大道寺駅,中央改札,○,\n";

    private static readonly PlatformCount[] Counts = [new("館浜", 3), new("大道寺", 2)];

    /// <summary>駅の携帯電話の台数・番号・番号の重なり。</summary>
    private static void MobileBook(string root, Action<bool, string> need)
    {
        const string book = Mobiles +
            "401,駒野駅,改札,○,\n402,駒野駅,内勤,○,\n403,駒野駅,駅長,○,\n" +
            "501,河原崎,山側,○,\n502,河原崎,海側,○,\n" +
            "90001,津崎駅,長い番号,○,\n601,津崎駅,内勤,○,\n602,津崎駅,事務室,○,\n" +
            "90002,虹ケ浜,改札,○,\n7,架空検車区,事務室,○,\n";
        using var w = new World(root, platforms: [.. Counts, new("奥峯口", 2)]);
        need(w.Import(book).Count == 0, "携帯電話のある番号帳を読み込めない: " + string.Join(" / ", w.Import(book)));
        var current = w.Book.Current;
        string Of(string place) => string.Join(",", current.Mobiles.Where(m => m.Place == place).Select(m => m.Number));
        need(Of("館浜") == "010202,020202,030202,040202", $"ホーム3の駅が4台にならない・改札の番号にならない（{Of("館浜")}）");
        need(Of("大道寺駅") == "010302,020302,030302", $"名前に「改札」が入る行の番号にならない（{Of("大道寺駅")}）");
        need(Of("駒野駅") == "010403", $"駅長の番号・表にない駅の1台にならない（{Of("駒野駅")}）");
        need(Of("河原崎") == "010502", $"海側の番号にならない（{Of("河原崎")}）");
        need(Of("津崎駅") == "010601", $"5桁の番号を除いた初めの行にならない（{Of("津崎駅")}）");
        need(Of("虹ケ浜") == "" && Of("架空検車区") == "", "5桁の番号だけの場所・駅でない場所に携帯電話ができる");
        need(current.ByNumber("010202") is { Label: "館浜駅 携帯1", Phone: "携帯1", Mobile: 1 }, "携帯電話の名前が違う");
        need(current.Entries.Count == 15 && current.Shortcuts("010202").Count == 0 && !Encoding.UTF8.GetString(w.Book.Export()).Contains("携帯"), "携帯電話が番号帳の行・CSV に入る");
        need(current.Shortcuts("201").All(s => !s.Label.Contains("携帯")), "ショートカットに携帯電話が入る");
        need(current.Notices.Contains("番号帳に行がない駅には、携帯電話がありません: 奥峯口駅"), $"行がない駅を知らせない（{string.Join(" / ", current.Notices)}）");

        need(current.Dialed("000201")?.Number == "201" && current.Dialed("000007")?.Number == "7" && current.Dialed("201")?.Number == "201", "「00」付きの番号でかけられない");
        need(current.Dialed("090001") == null && current.Dialed("000999") == null && current.Dialed("00201") == null, "ない番号がつながる");

        foreach (var (rows, want) in new[]
        {
            ("010202,津崎駅,内勤,○,", "7行目: 番号 010202 は 館浜駅 携帯1 の番号と重複しています"),
            ("7,駒野駅,改札,○,\n0007,津崎駅,改札,○,", "8行目: 津崎駅 携帯1 の番号 010007 が 駒野駅 携帯1 の番号と重複しています"),
            ("000201,津崎駅,内勤,○,", "7行目: 番号 000201 は、3行目の番号 201 にかかる番号（00＋4桁）と重複しています"),
        })
        {
            var errors = w.Import(Mobiles + rows);
            need(errors.Contains(want), $"誤り「{want}」を知らせない（{string.Join(" / ", errors)}）");
        }

        need(ReferenceEquals(current, w.Book.Current), "誤りのある番号帳に替わる");

        // 実物のホームの表の台数
        var data = Path.Combine(root, "Gokko.Server", "Data");
        var table = ExtensionStations.PlatformCounts(StationPlatforms.Load(data, new StopTargetTable()));
        using var real = new World(root, platforms: table);
        real.Import(Mobiles);
        need(table.First(p => p.Station == "館浜").Platforms == 3 && real.Book.Current.Mobiles.Count(m => m.Place == "館浜") == 4, "ホームの表の館浜が4台にならない");

        using var old = new World(root, platforms: Counts);
        need(old.Book.Current.Mobiles.Any(m => m.Label == "館浜駅 携帯1"), "前の形式の番号で携帯電話ができない");
    }

    /// <summary>駅の携帯電話の発着信と、同じ場所の機能に入らないこと。</summary>
    private static void MobileCalls(string root, Action<bool, string> need)
    {
        using var w = new World(root, platforms: Counts);
        w.Import(Mobiles);
        w.Panel("大道寺", "TH65");
        need(w.View("大道寺").Directory.All(d => d.Place == null), "持ち出していない携帯電話が電話帳に出る");
        need(w.Take("携帯", "010202") == null, "携帯電話を持ち出せない");
        need(w.Take("固定", "201") != null, "駅係員の画面で固定電話を開ける");
        need(!w.X.IsBrowser("携帯"), "クライアントの携帯電話がブラウザ扱いになる");
        need(w.View("携帯") is { Number: "010202", Label: "館浜駅 携帯1", Kind: "station", CanUse: true, Place: "", CanIntercom: false, Shortcuts.Count: 0 }, "携帯電話の状態が違う");
        need(w.View("携帯").Directory.All(d => d.Number != "010202") && w.View("大道寺").Directory is [.., { Number: "010202", Label: "館浜駅 携帯1", Place: "館浜", Present: true, Kind: "station" }], "電話帳の後ろに携帯電話が出ない（自分は除く）");

        // 同じ場所の機能に入らない
        need(w.X.Dial("大道寺", "201").Message.Contains("出られる人がいません"), "携帯電話だけの場所にかけられる");
        w.Panel("盤", "TH76");
        need(w.X.Dial("大道寺", "202").Ok && w.View("盤").Nearby.Count == 1 && w.View("携帯").Nearby.Count == 0, "携帯電話に同じ場所の着信が出る");
        need(!w.X.Pickup("携帯", w.Id("大道寺")).Ok, "携帯電話で代理応答できる");
        w.X.Hangup("大道寺", w.Id("大道寺"));
        need(w.X.Intercom("携帯").Message == "この電話機では内線の呼び出しを使えません", "携帯電話で内線を使える");
        need(w.X.Intercom("盤").Message == "同じ場所に、ほかの電話機がありません" && w.View("携帯").Intercom == null, "携帯電話が内線の呼び出し先になる");
        w.Radio.AddDispatcher("司令", "10000003");
        need(w.X.Page("司令").Ok && w.Status("携帯") == "", "一斉呼出が携帯電話を呼ぶ");
        w.X.Hangup("司令", w.Id("司令"));

        // 発信・着信・転送
        need(w.X.Dial("大道寺", "010202").Ok && w.Status("携帯") == "incoming" && w.Status("盤") == "" && w.X.Answer("携帯", w.Id("携帯")).Ok, "携帯電話にかけられない");
        need(w.X.Transfer("携帯", w.Id("携帯"), "000201").Ok && w.Status("盤") == "incoming" && w.X.Answer("盤", w.Id("盤")).Ok, "携帯電話から「00」付きの番号へ転送できない");
        need(w.View("盤").Calls[0].PeerNumber == "301", "転送先の相手の番号が違う");
        w.X.Hangup("盤", w.Id("盤"));
        need(w.X.Dial("携帯", "000302").Ok && w.View("大道寺").Nearby is [{ Number: "302" }], "携帯電話から「00」付きの番号を呼べない");
    }

    /// <summary>持ち出し・引き取り・返却・切断と、番号帳の差し替え。</summary>
    private static void MobileHolding(string root, Action<bool, string> need)
    {
        const string one = "10000001", other = "10000004";
        using var w = new World(root, platforms: Counts);
        w.Import(Mobiles);
        w.Panel("大道寺", "TH65");
        bool Listed() => w.View("大道寺").Directory.Any(d => d.Number == "010202");

        w.Take("A", "010202");
        need(w.Take("B", "010202", other) == "館浜駅 携帯1 は使用中です" && !w.X.Views().ContainsKey("B"), "ほかの人が持っている携帯電話を持ち出せる");
        need(w.X.MobileStates(other)["館浜駅 携帯1"] == (true, false) && w.X.MobileStates(one)["館浜駅 携帯1"] == (false, true), "使用中の一覧が違う");
        need(w.X.Dial("大道寺", "010202").Ok && w.X.Answer("A", w.Id("A")).Ok, "通話できない");

        // 同じ人の別の接続が引き取る（通話は続く）。前の接続が切れても影響しない
        need(w.Take("A2", "010202") == null && w.Status("A2") == "talking" && w.Status("大道寺") == "talking", "引き取ると通話が切れる");
        need(w.View("A") is { Kind: "replaced", CanUse: false, Number: "", Calls.Count: 0, Reason: "別の画面で、この携帯電話を開きました" }, "前の接続が使えるまま");
        need(w.X.Route("A2", w.Voice("A2")).SequenceEqual(["大道寺"]) && w.X.Route("大道寺", w.Voice("大道寺")).SequenceEqual(["A2"]), "引き取ったあと声が届かない");
        need(w.X.RemoveClient("A") && !w.X.RemoveClient("A") && w.Status("A2") == "talking" && w.Take("B", "010202", other) != null && Listed(), "前の接続が切れると、持ち主に影響する");

        // 切れたら60秒は本人のために空けておく
        w.X.RemoveClient("A2");
        need(w.Status("大道寺") == "" && !Listed() && w.X.Dial("大道寺", "010202").Message.Contains("出られる人がいません"), "切れた携帯電話が残る");
        w.Clock.Advance(59);
        need(w.Take("B", "010202", other) != null && w.X.MobileStates(other)["館浜駅 携帯1"].InUse, "59秒でほかの人が持ち出せる");
        need(w.Take("A3", "010202") == null && Listed(), "本人が持ち出し直せない");
        w.X.RemoveClient("A3");
        w.Clock.Advance(61);
        need(w.X.MobileStates(other).Count == 0 && w.Take("B", "010202", other) == null, "61秒たってもほかの人が持ち出せない");

        // 返却すると、すぐほかの人が持ち出せる
        w.X.Dial("大道寺", "010202");
        w.X.Answer("B", w.Id("B"));
        w.X.ReturnPhone("B");
        need(w.Status("大道寺") == "" && !Listed() && w.Take("A", "010202") == null, "返却できない");

        // 1つの接続が持てるのは1台
        w.X.Dial("大道寺", "010202");
        w.X.Answer("A", w.Id("A"));
        need(w.Take("A", "010202") == null && w.Status("A") == "talking", "同じ携帯電話を選び直すと通話が切れる");
        need(w.Take("A", "020202") == null && w.Status("A") == "" && w.Status("大道寺") == "" && w.Take("B", "010202", other) == null, "持ち替えで前の携帯電話が返却されない");

        // 番号帳の差し替え
        w.Import(Mobiles.Replace("202,館浜,改札", "212,館浜,改札"));
        need(w.View("B") is { Number: "010212", CanUse: true } && w.View("A").Number == "020212" && w.Take("C", "010212", other) == null, "番号が変わると携帯電話が使えない");
        w.Import(Mobiles.Replace("201,館浜駅,信号扱所,○,\n202,館浜,改札,○,\n", ""));
        need(w.View("A") is { CanUse: false, Reason: "この電話機は番号帳にありません" }, "なくなった携帯電話が使える");

        // ブラウザの携帯電話
        w.Import(Mobiles);
        need(w.Take("web", "030202", inClient: false) == null && w.X.IsBrowser("web"), "電話機のページの携帯電話がブラウザ扱いにならない");
        w.X.RemoveBrowser("web");
        need(w.Take("B2", "030202", other) == "館浜駅 携帯3 は使用中です", "ブラウザが切れた直後にほかの人が持ち出せる");

        // つなぎ直し: 自分の前の接続からは引き継ぐ。その間に同じ人が別の画面で開いていたら、取り返さない
        need(w.Take("old", "040202") == null && w.X.AddPhone("new", w.Book.Current.ByNumber("040202")!, one, true, "old") == null, "前の接続が残っていると、つなぎ直せない");
        w.X.RemoveClient("new");
        need(w.Take("phone", "040202", inClient: false) == null
            && w.X.AddPhone("back", w.Book.Current.ByNumber("040202")!, one, true, "new") == "別の画面で、この携帯電話を開きました"
            && w.View("phone").CanUse, "つなぎ直した古い画面が、携帯電話を取り返す");

        // 場所の書き方が変わっても、画面から届いた行（Mobile なし）で同じ携帯電話が見つかる
        w.Import(Mobiles.Replace("202,館浜,改札", "202,館浜駅,改札"));
        need(w.Book.Current.Find(new PhoneEntry("010999", "館浜", "携帯1", false, ""))?.Label == "館浜駅 携帯1", "場所の書き方が変わると、携帯電話が見つからない");
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(double seconds) => _now += TimeSpan.FromSeconds(seconds);
    }

    private sealed class World : IDisposable
    {
        public readonly string Dir = Directory.CreateTempSubdirectory("gokko-phones-").FullName;
        public readonly List<PhoneStation> Stations;
        public readonly ExtensionBook Book;
        public readonly PlayerRegistry Players;
        public readonly TrainRadio Radio;
        public readonly ExtensionExchange X;
        public readonly ManualClock Clock = new();
        private readonly RelayPanels _panels;

        public World(string root, Action<string>? prepare = null, IReadOnlyList<PlatformCount>? platforms = null)
        {
            prepare?.Invoke(Dir);
            var source = Path.Combine(root, "Gokko.Server", "Data");
            var data = GameData.Load(source);
            var rail = RailData.Load(source, data.Line);
            var clock = new GameClock();
            var central = new CentralControl(clock);
            Players = new PlayerRegistry(data, central);
            var log = new IncidentManager(data, clock, new RandomOptions(), NullLogger<IncidentManager>.Instance);
            _panels = new RelayPanels(new PanelOpposingCheck.Env(Path.Combine(root, "Gokko.Server", "wwwroot")), Players, central, log, NullLogger<RelayPanels>.Instance, rail);
            var relay = new CrewRelay(null!, NullLogger<CrewRelay>.Instance);
            Radio = new TrainRadio(Players, relay, new CrewRoster(Dir), new RadioPhones(Players, relay), TimeProvider.System);
            Stations = ExtensionStations.List(_panels, rail, data.Line);
            Book = new ExtensionBook(Dir, Stations, position: ExtensionStations.Positions(data.Line), platforms: platforms);
            X = new ExtensionExchange(Players, relay, Radio, _panels, Book, Clock);
        }

        public IReadOnlyList<string> Import(string csv) => Book.Import(Encoding.UTF8.GetBytes(csv));
        public IReadOnlyList<string> Import(byte[] csv) => Book.Import(csv);

        public void Panel(string id, string station)
        {
            if (X.AddStation(id, station, "10000001") is { } e) throw new InvalidOperationException(e);
        }

        public void Phone(string id, string number, string crew = "10000001")
        {
            if (X.AddPhone(id, Book.Current.ByNumber(number)!, crew) is { } e) throw new InvalidOperationException(e);
        }

        /// <summary>駅の携帯電話を持ち出す。断られたら、そのわけ。</summary>
        public string? Take(string id, string number, string crew = "10000001", bool inClient = true) =>
            X.AddPhone(id, Book.Current.ByNumber(number)!, crew, inClient);

        public ExtensionState View(string id) => X.Views()[id];
        public string Status(string id) => View(id).Calls.FirstOrDefault()?.Status ?? "";
        public long Id(string id) => View(id).Calls[0].Id;
        public TrainRadioPacket Voice(string id) => new() { SessionId = Id(id), Opus = [1, 2, 3] };

        public void Dispose()
        {
            _panels.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Dir, true); } catch (IOException) { }
        }
    }
}

using System.Text.Json;
using System.Text.RegularExpressions;
using Gokko.Oudia;
using Gokko.Server.Services;

namespace Gokko.Tests;

/// <summary>
/// 運転課ダイヤ変換（Gokko.Oudia）。所定ダイヤを .oud2 に書き出し、手で編集したのと同じ変更を加えて変換し、
/// できた JSON がサーバーの入力チェック（TempTrains.Check）に通るかを確かめる（サーバーは起動しない）。--data で実行する。
/// </summary>
public static class OudiaCheck
{
    public static int Run(string root, params string[] args)
    {
        var bad = new List<string>();
        void Need(bool ok, string what) { if (!ok) bad.Add(what); }
        var data = Path.Combine(root, "Gokko.Server", "Data");
        string Read(string f) => File.ReadAllText(Path.Combine(data, f));
        var dia = new BaseDia(Read("Timetable.json"), Read("LineData.json"), Read("TrackRoutes.json"));
        if (args.Length >= 1)
        {
            // 手元の確認用: --oudia 書き出し先 --write ／ --oudia 読むファイル
            if (args.Contains("--write")) { Oud2Export.Save(dia, args[0]); return 0; }
            var x = Converter.Run(Oud2Node.Load(args[0]), dia);
            foreach (var i in x.Items) Console.WriteLine($"{i.Category} {i.Number} {i.Detail} {(i.Guess.Length > 0 ? $"［{i.Guess}］" : "")}");
            foreach (var w in x.Errors.Concat(x.Warnings)) Console.WriteLine($"⚠ {w}");
            Console.WriteLine($"違い {x.Items.Count}件");
            if (args.Contains("--json")) File.WriteAllText(Path.ChangeExtension(args[0], ".out.json"), x.File.ToJson());
            return 0;
        }
        var temp = Directory.CreateTempSubdirectory("gokko-oudia").FullName;
        try
        {
            var rail = RailData.Load(data, GameData.Load(data).Line);
            foreach (var (name, check) in Cases)
            {
                try { check(new World(dia, rail, temp, data), (ok, what) => Need(ok, $"{name}: {what}")); }
                catch (Exception e) { bad.Add($"{name}: {e}"); }
            }
        }
        finally { Directory.Delete(temp, true); }
        Console.WriteLine($"OuDiaSecond との変換: {(bad.Count == 0 ? "合格" : $"不合格 {bad.Count}件")}");
        foreach (var b in bad.Take(30)) Console.WriteLine($"  ✗ {b}");
        return bad.Count == 0 ? 0 : 1;
    }

    private delegate void Check(World w, Action<bool, string> need);

    private static readonly (string, Check)[] Cases =
    [
        ("編集なし", NoEdit), ("列番の解析", Numbers), ("所定のつながり", BaseLinks), ("並び順の違うファイル", Rewritten),
        ("時刻・番線の変更", Changes), ("運転停車のある列車の変更", Held), ("運休", Cancels), ("途中までの運休", Cuts), ("差し替え", Swaps),
        ("臨時列車", Adds), ("種別変更", Through), ("入換", Shunts), ("増結・切り離し", Coupling), ("前運用", FromBase), ("終夜運転", Overnight),
        ("備考の指定", Notes), ("古いベース", Stale), ("ベースの指定", Bases), ("反映されない変更の注意", Dropped), ("壊れたファイル", Broken), ("反映できない変更", Unsupported)
    ];

    // ---- 編集 ----

    /// <summary>書き出した .oud2 を、列車ごとの項目で書き換える。</summary>
    private sealed class World(BaseDia dia, RailData rail, string temp, string data)
    {
        public string Temp => temp;
        public string Data => data;
        public BaseDia Dia => dia;
        public RailData Rail => rail;
        public string Text = Oud2Export.Write(dia);

        private static Regex Block(string number) => new(@"Ressya\.\r\n(?:(?!\.\r\n).+\r\n)*?Ressyabangou=" + Regex.Escape(number) + @"\r\n(?:(?!\.\r\n).+\r\n)*\.\r\n");
        public void Delete(params string[] numbers) { foreach (var n in numbers) Text = Block(n).Replace(Text, "", 1); }
        public void Edit(string number, Func<string, string> f) => Text = Block(number).Replace(Text, m => f(m.Value), 1);
        public void Set(string number, string key, string? value) => Edit(number, b =>
        {
            b = Regex.Replace(b, "^" + Regex.Escape(key) + "=.*\r\n", "", RegexOptions.Multiline);
            return value == null ? b : b[..^3] + $"{key}={value}\r\n.\r\n";
        });
        public string Prop(string number, string key) => Regex.Match(Block(number).Match(Text).Value, "^" + key + "=(.*)\r", RegexOptions.Multiline).Groups[1].Value;
        public void Insert(bool down, string block) => Text = Text.Replace(down ? "Kudari.\r\n" : "Nobori.\r\n", (down ? "Kudari.\r\n" : "Nobori.\r\n") + block);
        public int Pos(bool down, string station) { var i = dia.Stations.FindIndex(s => s.Name == station); return down ? i : dia.Stations.Count - 1 - i; }
        public int Track(string station, string track) => dia.Stations.First(s => s.Name == station).Tracks.FindIndex(t => t.Name == track);

        /// <summary>列車を追加する。stops は「駅 番線 着/発」（通過は「駅 番線 =時刻」、時刻なしの通過は「駅 番線 =」）。間の駅は時刻なしの通過。</summary>
        public void Add(string number, string kind, string[] stops, string? before = null, string? after = null, string? note = null, params (string, string)[] ops)
        {
            var list = stops.Select(s => s.Split(' ')).ToList();
            var down = list.Count > 1 ? dia.Stations.FindIndex(s => s.Name == list[0][0]) < dia.Stations.FindIndex(s => s.Name == list[^1][0]) : TrainNo.IsDown(number);
            var cells = new SortedDictionary<int, string>();
            int a = Pos(down, list[0][0]), b = Pos(down, list[^1][0]);
            for (var i = a; i <= b; i++) { var st = dia.Stations[down ? i : dia.Stations.Count - 1 - i]; cells[i] = $"2${(down ? st.DownMain : st.UpMain)}"; }
            foreach (var s in list)
                cells[Pos(down, s[0])] = $"{(s[2].StartsWith('=') ? 2 : 1)};{s[2].TrimStart('=')}${Track(s[0], s[1])}".Replace(";$", "$");
            var block = $"Ressya.\r\nHoukou={(down ? "Kudari" : "Nobori")}\r\nSyubetsu={dia.Kinds.FindIndex(k => k.Label == kind)}\r\nRessyabangou={number}\r\nEkiJikoku={new string(',', a)}{string.Join(",", cells.Values)}\r\n";
            if (before != null) block += $"Operation{a}B={before}\r\n";
            if (after != null) block += $"Operation{b}A={after}\r\n";
            foreach (var (k, v) in ops) block += $"{k}={v}\r\n";
            if (note != null) block += $"Bikou={note}\r\n";
            Insert(down, block + ".\r\n");
        }

        public DiffResult Convert()
        {
            var r = Converter.Run(Oud2Node.Parse(Text), dia, 0, "試験");
            // 手元の確認用: 編集したファイルと変換の結果を残す（OuDiaSecond で開いて保存し直しても、同じ結果になるかを見る）
            if (Environment.GetEnvironmentVariable("GOKKO_OUDIA_KEEP") is { Length: > 0 } keep)
            {
                var file = Path.Combine(keep, $"{Directory.GetFiles(keep, "*.oud2").Length:00}");
                File.WriteAllText(file + ".oud2", Text, new System.Text.UTF8Encoding(true));
                File.WriteAllText(file + ".json", r.File.ToJson());
            }
            return r;
        }

        /// <summary>JSON を運転課の画面と同じ形で受け取り、サーバーのチェックに掛ける。</summary>
        public (List<string> Errors, List<string> Warnings, Dictionary<string, CancelInfo> Plan, List<TempTrains.TrainSpec> Trains) Server(DiffResult r)
        {
            var json = JsonDocument.Parse(r.File.ToJson()).RootElement;
            var trains = json.TryGetProperty("trains", out var a) ? a.Deserialize<List<TempTrains.TrainSpec>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))! : new();
            foreach (var t in trains) Fill(t);
            var tt = new TempTrains(temp, rail);
            var (errors, warnings) = tt.Check(trains, null, r.File.Overnight);
            return (errors, warnings, tt.CancelPlan(trains, ""), trains);
        }

        // 時刻のない通過駅: 画面の fillPassTimes と同じように前後から割り振る（ここでは等分）
        private static void Fill(TempTrains.TrainSpec t)
        {
            for (var i = 1; i < t.Stops.Count - 1; i++)
            {
                if (t.Stops[i].Dep != null || t.Stops[i].Stop != "通") continue;
                var q = Enumerable.Range(i, t.Stops.Count - i).First(k => (t.Stops[k].Arr ?? t.Stops[k].Dep) != null);
                int x = DayTime.Sec(t.Stops[i - 1].Dep)!.Value, y = DayTime.Mod(DayTime.Sec(t.Stops[q].Arr ?? t.Stops[q].Dep)!.Value - x);
                t.Stops[i].Dep = DayTime.Text(x + y / (q - i + 1));
            }
        }

        /// <summary>変換して、直すものがなく、サーバーのチェックに通り、運休になる列車の一覧がサーバーと同じことを確かめる。</summary>
        public DiffResult Ok(Action<bool, string> need, int warnings = 0)
        {
            var r = Convert();
            need(r.Errors.Count == 0, "変換のエラー: " + string.Join(" / ", r.Errors));
            need(r.Warnings.Count == warnings, $"変換の注意が{r.Warnings.Count}件: " + string.Join(" / ", r.Warnings));
            var (errors, _, plan, _) = Server(r);
            need(errors.Count == 0, "サーバーのエラー: " + string.Join(" / ", errors));
            string Key(string n, string kind) => $"{n}:{kind}";
            var mine = r.Items.Where(i => i.Category == Converter.Cancel).Select(i => Key(i.Number, i.Detail.Contains("から先を運休") ? "先" : i.Detail.Contains("まで運休") ? "まで" : "全"))
                .Concat(r.Items.Where(i => i.Category == Converter.Swap).Select(i => Key(i.Number, "差替"))).Order().ToList();
            var server = plan.Select(p => Key(p.Key, p.Value.Kind)).Order().ToList();
            need(mine.SequenceEqual(server), $"運休の一覧がサーバーと違う: {string.Join(",", mine.Except(server))} ／ {string.Join(",", server.Except(mine))}");
            return r;
        }
    }

    private static UntenkaFile.Train? Of(DiffResult r, string number) => r.File.Trains.FirstOrDefault(t => t.Number == number);

    // ---- 書き出し・読み取り ----

    private static void NoEdit(World w, Action<bool, string> need)
    {
        var r = w.Ok(need);
        need(r.Items.Count == 0 && r.File.Trains.Count == 0, $"編集していないのに違いが {r.Items.Count}件: {string.Join(" / ", r.Items.Take(5))}");
        // 書き出した全部の駅を、所定ダイヤと突き合わせる
        var sheet = Oud2Sheet.Read(Oud2Node.Parse(w.Text), w.Dia);
        need(sheet.Rows.Count == w.Dia.Trains.Count, $"列車が {sheet.Rows.Count}本（所定は {w.Dia.Trains.Count}本）");
        need(w.Dia.Trains.Count == w.Rail.BaseDia.Count, "サーバーと列車の本数が違う");
        var rows = sheet.Rows.ToDictionary(x => x.Number);
        foreach (var t in w.Rail.BaseDia.Values)
        {
            var row = rows[t.Number];
            foreach (var s in t.Stops.Where(s => s.StationId != null))
            {
                var c = row.Cells[w.Dia.Order[s.StationId!]];
                need(c.Kind == (s.Stop == "通" ? 2 : 1) && c.Arr == DayTime.Sec(s.Arr) && c.Dep == DayTime.Sec(s.Dep) && (s.Track == null ? c.Track.IsMain : c.Track.No == s.Track),
                    $"{t.Number} {s.Name}: {s.Stop} {s.Arr} {s.Dep} {s.Track} → {c}");
            }
        }
    }

    private static void Numbers(World w, Action<bool, string> need)
    {
        foreach (var t in w.Dia.Trains)
            need(w.Rail.BaseDia[t.Number].Type == TrainNo.TypeOf(t.Number) && Gokko.Common.Unyo.IsDown(t.Number) == TrainNo.IsDown(t.Number), $"{t.Number}: 種別か向きがサーバーと違う");
        need(!TrainNo.IsDown("回1130#3") && TrainNo.TypeOf("臨1234AX") == "特急", "「#3」「X」の付いた列番を読めない");
        foreach (var t in w.Dia.Trains) need(w.Rail.BaseDia[t.Number].Unyo == t.Unyo, $"{t.Number}: 運行番号がサーバーと違う");
    }

    private static void BaseLinks(World w, Action<bool, string> need)
    {
        var links = new Links(Oud2Sheet.Read(Oud2Node.Parse(w.Text), w.Dia), _ => false);
        foreach (var r in links.Starts.Where(s => !s.Couple && s.Time != null).Select(s => s.Row))
        {
            var pred = w.Dia.Predecessor(r.Number);
            if (pred != null && w.Dia.ByNumber[pred].Start == null) continue; // 前の列車に時刻がない
            if (pred != null && !r.Number.StartsWith('解') && !w.Dia.Joins(w.Dia.ByNumber[pred])) pred = null; // 区間が重なる列車
            var got = links.Pred(r)?.End.Row.Number;
            need(got == pred, $"{r.Number}: 前の列車が {got}（所定は {pred}）");
        }
        need(links.All.Count(l => l.Start.Couple) == w.Dia.Trains.Count(t => t.TurnKind == "併結"), "所定の増結車のつながりが足りない");
    }

    private static void Rewritten(World w, Action<bool, string> need)
    {
        // 列車の並び・改行・項目の順が変わっても、違いにしない
        var blocks = Regex.Matches(w.Text, @"Ressya\.\r\n(?:(?!\.\r\n).+\r\n)*\.\r\n").Select(m => m.Value).ToList();
        var i = blocks.Count(b => b.Contains("Houkou=Kudari"));
        var turned = blocks.Take(i).Reverse().Concat(blocks.Skip(i).Reverse()).Select(b => b.Replace("\r\nRessyabangou", "\r\nRessyamei=\r\nRessyabangou")).ToList();
        var k = 0;
        w.Text = Regex.Replace(w.Text, @"Ressya\.\r\n(?:(?!\.\r\n).+\r\n)*\.\r\n", _ => turned[k++]).Replace("\r\n", "\n");
        need(w.Convert().Items.Count == 0, "並びを変えただけで違いが出た");
    }

    // ---- 所定の列車 ----

    private static void Changes(World w, Action<bool, string> need)
    {
        // 1007A: 名田の時刻、赤山町の番線、日野森を停車に
        w.Edit("1007A", b => b.Replace("1;104150/104250$1", "1;1042/1043$1").Replace("2;105705$2", "1;105705/105735$2"));
        var r = w.Ok(need);
        need(r.Items.Count == 1 && r.Items[0] is { Category: Converter.Change, Number: "1007A" }, "1007A の変更だけにならない");
        var t = Of(r, "1007A")!;
        need(t.Base && t.Stops.Count == w.Dia.ByNumber["1007A"].Stops.Count, "駅の並びが所定と違う");
        need(t.Stops.First(s => s.St == "TH52") is { Arr: "10:42:00", Dep: "10:43:00", Track: 2, Kind: "停" }, "名田の時刻が違う");
        need(t.Stops.First(s => s.St == "TH61") is { Arr: "10:57:05", Dep: "10:57:35", Kind: "停" }, "日野森が停車にならない");
        var (_, _, _, trains) = w.Server(r);
        need(trains.Count == 1, "列車が1本にならない");
        w.Edit("1007A", b => b.Replace("1;105150/105305$2", "1;105150/105305$0"));
        need(Of(w.Ok(need), "1007A")!.Stops.First(s => s.St == "TH58").Track == 1, "赤山町の番線が変わらない");
    }

    private static void Held(World w, Action<bool, string> need)
    {
        // 運転停車のある所定の列車は、1駅の時刻だけを変えても、ほかの運転停車が運転停車のまま残る
        static bool Is(DiaStop s) => s.Stop == "運停";
        static TempTrains.StopSpec Spec(DiaStop s) => new() { St = s.StationId!, Stop = s.Stop, Arr = s.Arr, Dep = s.Dep, Track = s.Track };
        var rail = RailData.Load(w.Data, GameData.Load(w.Data).Line); // 適用でダイヤが変わるので、この確認だけのもの
        var tt = new TempTrains(Directory.CreateDirectory(Path.Combine(w.Temp, "held")).FullName, rail);
        List<DiaStop> Listed(DiaTrain d) => d.Stops.Where(s => s.StationId != null && tt.ZoneOf(s.StationId) != null && (s.Arr != null || s.Dep != null)).ToList();
        TempTrains.TrainSpec Base(DiaTrain d) => new() { Base = true, Number = d.Number, Unyo = d.Unyo ?? "", Type = d.Type, Stops = Listed(d).Select(Spec).ToList() };
        static string Later(string t) => DayTime.Text(DayTime.Sec(t)!.Value + 5);
        DiaTrain? Applied(TempTrains.TrainSpec t, string what)
        {
            var (id, error, _) = tt.Save(null, "運転停車", [t], "a", "a");
            error ??= tt.Act(id, "submit", "a", false, null) ?? tt.Act(id, "approve", "b", true, null) ?? tt.Apply(id, true);
            need(error == null, $"{t.Number}: {what}: {error}");
            var d = error == null ? rail.DiaOf(t.Number) : null;
            if (id != null) { tt.Apply(id, false); tt.Act(id, "withdraw", "a", false, null); tt.Act(id, "delete", "a", false, null); }
            return d;
        }
        var trains = rail.BaseDia.Values.Where(d => Listed(d).Any(Is)).ToList();
        need(trains.Count > 0 && trains.Any(d => Is(Listed(d)[0])), "運転停車のある列車・始発が運転停車の列車がない");
        foreach (var d in trains)
        {
            // 終点の着を5秒遅らせる
            var t = Base(d);
            var end = t.Stops[^1];
            if (end.Arr != null) end.Arr = Later(end.Arr);
            if (end.Dep != null) end.Dep = Later(end.Dep);
            if (Applied(t, "終点の時刻だけの変更") is not { } now) continue;
            need(now.Stops.SkipLast(1).SequenceEqual(d.Stops.SkipLast(1)), $"{d.Number}: 変えていない駅が変わった");
            foreach (var s in Listed(d).Where(Is)) need(now.Stations[s.StationId!].Item1 == "運転停車", $"{d.Number} {s.Name}: 運転停車でなくなった");
        }
        // 始発の運転停車の発時刻を変えても、運転停車のまま
        var first = trains.First(d => Is(Listed(d)[0]));
        var u = Base(first);
        u.Stops[0].Dep = Later(u.Stops[0].Dep!);
        need(Applied(u, "始発の時刻の変更")?.Stops.First(s => s.StationId == u.Stops[0].St) is { Stop: "運停" } f && f.Arr == Listed(first)[0].Arr && f.Dep == u.Stops[0].Dep, "始発の運転停車の時刻が変わらない");
        // 通過への変更はできる
        var mid = trains.First(d => Listed(d).Skip(1).SkipLast(1).Any(Is));
        var p = Base(mid);
        var ps = p.Stops.Skip(1).First(s => s.Stop == "運停");
        ps.Stop = "通";
        need(Applied(p, "通過への変更") is { } pass && pass.Stops.First(s => s.StationId == ps.St) is { Stop: "通", Arr: null } && pass.Stations[ps.St].Item1 == "通過", "運転停車を通過に変えられない");
        // 所定で運転停車でない駅は、運転停車にならない
        var q = Base(mid);
        var qs = q.Stops.First(s => s.Stop == "停");
        qs.Stop = "運停";
        need(Applied(q, "所定にない運転停車")?.Stops.First(s => s.StationId == qs.St).Stop == "停", "所定で停車の駅が運転停車になる");
        // 臨時列車には運転停車がない（停車になる）
        var extra = Base(mid);
        (extra.Base, extra.Number, extra.Unyo, extra.Type) = (false, "臨" + Regex.Replace(mid.Number, @"\D", ""), "99", "普通");
        need(Applied(extra, "臨時列車の運転停車") is { } x0 && x0.Stops.All(s => s.Stop is "停" or "通") && x0.Stops.First(s => s.StationId == ps.St).Stop == "停", "臨時列車に運転停車が残る");

        // OuDiaSecond からの変換でも残る
        foreach (var d in new[] { first, mid }.Distinct())
        {
            w.Text = Oud2Export.Write(w.Dia);
            var end = w.Dia.ByNumber[d.Number].Stops[^1].St;
            var at = w.Pos(d.Stops.Count > 0 && TrainNo.IsDown(d.Number), w.Dia.Station(end).Name);
            var time = Listed(d)[^1].Arr ?? Listed(d)[^1].Dep!;
            w.Set(d.Number, "EkiJikoku", Cells(w, d.Number, (i, c) => i == at ? c.Replace(DayTime.ToOudia(DayTime.Sec(time)!.Value), DayTime.ToOudia(DayTime.Sec(time)!.Value + 5)) : c));
            var r = w.Ok(need);
            var got = Of(r, d.Number);
            need(got != null && Listed(d).Where(Is).All(s => got.Stops.First(x => x.St == s.StationId).Kind == "運停"), $"{d.Number}: 変換で運転停車が残らない");
            need(r.Items.All(i => i.Guess.Length == 0), $"{d.Number}: 変換の一覧に注意が残る");
        }
        // OuDiaSecond で通過に変えた運転停車は、通過になる
        w.Text = Oud2Export.Write(w.Dia);
        var pos = w.Pos(TrainNo.IsDown(mid.Number), w.Dia.Station(ps.St).Name);
        w.Set(mid.Number, "EkiJikoku", Cells(w, mid.Number, (i, c) => i == pos ? "2" + c[1..] : c));
        need(Of(w.Ok(need), mid.Number)?.Stops.First(s => s.St == ps.St).Kind == "通", "変換で運転停車を通過に変えられない");
    }

    private static void Cancels(World w, Action<bool, string> need)
    {
        w.Delete("1007A");
        var r = w.Ok(need);
        need(r.File.Trains.Count == 1 && r.File.Trains[0] is { Number: "1007A", Cancel: "全" }, "全区間の運休にならない");
        need(r.Items.Any(i => i.Number == "回1106A" && i.Guess.Length > 0), "つながって運休になる列車に印が付かない");
        // つながる列車も消せば、印は付かない
        w.Delete(r.Items.Select(i => i.Number).Where(n => n != "1007A").ToArray());
        r = w.Ok(need);
        need(r.Items.All(i => i.Guess.Length == 0) && r.File.Trains.Count == 1, "消した列車に印が残る");
    }

    private static string Cells(World w, string number, Func<int, string, string> f) =>
        string.Join(",", w.Prop(number, "EkiJikoku").Split(',').Select((c, i) => f(i, c))).TrimEnd(',');

    private static void Cuts(World w, Action<bool, string> need)
    {
        var k = w.Pos(true, "大道寺");
        w.Set("1007A", "EkiJikoku", Cells(w, "1007A", (i, c) => i > k ? "" : c));
        var r = w.Ok(need);
        need(Of(r, "1007A") is { Cancel: "先", CancelAt: "TH65" }, "大道寺から先の運休にならない");
        var x = new World(w.Dia, w.Rail, "", w.Data);
        w.Text = x.Text;
        w.Set("1007A", "EkiJikoku", Cells(w, "1007A", (i, c) => i < k ? "" : c));
        r = w.Ok(need);
        need(Of(r, "1007A") is { Cancel: "まで", CancelAt: "TH65" }, "大道寺までの運休にならない");
    }

    private static void Swaps(World w, Action<bool, string> need)
    {
        // 1007A（→ 回1106A）を運休にし、館浜まで臨時列車を走らせて 回1106A につなぐ
        var b = w.Dia.ByNumber["1007A"].Stops[^1];
        w.Delete("1007A");
        w.Add("臨1093A", "C特1", ["新大路 4番線 1034", "大道寺 4番線 1102/110230", $"館浜 {b.Track}番線 1128/"], "3/1030$/92", "5/$0");
        var r = w.Ok(need);
        need(Of(r, "回1106A") is { Cancel: "差替", SwapFrom: "臨1093A", CancelAt: "TH76" }, "臨時列車の車両での差し替えにならない");
        need(r.Items.Count(i => i.Category == Converter.Cancel) == 1, "回1106A より後の列車も運休になる");

        // 所定の列車どうし: 1007A を運休にし、同じころ館浜に着く別の列車を回す
        w.Text = Oud2Export.Write(w.Dia);
        w.Delete("1007A");
        w.Set("回1106A", "Bikou", "車両:1065C");
        var m = w.Dia.Trains.Where(t => t.Stops[^1].St == "TH76" && t.TurnKind == "折返" && t.Number != "1007A" && DayTime.Sec(t.Stops[^1].Arr) is { } a && a > 11 * 3600 && a < 11.5 * 3600).First().Number;
        w.Set("回1106A", "Bikou", $"車両:{m}");
        r = w.Ok(need);
        need(Of(r, "回1106A") is { Cancel: "差替" } s && s.SwapFrom == m, "所定の列車の車両での差し替えにならない");
    }

    // ---- 追加した列車 ----

    private static void Adds(World w, Action<bool, string> need)
    {
        // 往復。折り返しは次列車接続・前列車接続だけで、相手と運行番号は自動
        w.Add("臨1391", "急行", ["大道寺 4番線 1300", "江ノ原信号場 下り本線 =", "新野崎 3番線 1305/130530", "津崎 3番線 =1312", "館浜 1番線 1325/"], "3/1255$/390", "5/$0", "両数:4 行先:駒野");
        w.Add("臨1490B", "急行", ["館浜 1番線 1340", "大道寺 1番線 1405/"], "5/$", "3/1410$");
        var r = w.Convert(); // 臨1391 は急行なのに B がない
        need(r.Warnings.Count == 1 && r.Warnings[0].Contains("臨1391"), "列番と種別の食い違いを知らせない");
        w.Text = w.Text.Replace("臨1391", "臨1391B");
        r = w.Ok(need);
        var t = Of(r, "臨1391B")!;
        need(t is { Unyo: "390", Type: "急行", Label: "", Cars: 4, Dest: "駒野", TurnHow: "発", TurnNext: "臨1490B", Base: false }, "臨1391B の項目が違う");
        need(t.Stops[0] is { St: "TH65", Kind: "停", Dep: "13:00:00", Arr: null, Track: 4 } && t.Stops[^1] is { St: "TH76", Arr: "13:25:00", Dep: null, Track: 1 }, "臨1391B の始発・終着が違う");
        need(Of(r, "臨1490B") is { Unyo: "390", TurnHow: "なし", Cars: 4 }, "臨1490B の運行番号・両数・後運用が違う");
        need(r.Items.Any(i => i.Number == "臨1490B" && i.Guess.Contains("両数")), "両数の推測が一覧に出ない");
        // 日をまたぐ時刻
        w.Add("2493", "普通", ["館浜 1番線 2350"], null, null);
        w.Text = Oud2Export.Write(w.Dia);
        w.Add("臨2391", "普通", ["津崎 3番線 2355", "館浜 1番線 008/"], "3/2350$/390", null);
        r = w.Ok(need);
        need(Of(r, "臨2391")!.Stops[^1].Arr == "00:08:00", "0時をまたぐ時刻が違う");
    }

    private static void Through(World w, Action<bool, string> need)
    {
        w.Add("臨1391B", "急行", ["大道寺 4番線 1300", "新野崎 3番線 1305/"], "3/1255$/390", "5/$3");
        w.Add("臨1393", "普通", ["新野崎 3番線 1308", "館浜 1番線 1335/"], "5/$", "3/1340$");
        need(Of(w.Ok(need), "臨1391B") is { TurnHow: "種別変更", TurnNext: "臨1393" }, "種別変更にならない");
    }

    private static void Shunts(World w, Action<bool, string> need)
    {
        // 新野崎 1番線 → 引上線（5番線） → 3番線
        int t5 = w.Track("新野崎", "5番線"), t3 = w.Track("新野崎", "3番線");
        w.Add("臨1390", "普通", ["館浜 1番線 1300", "新野崎 1番線 1325/"], "3/1255$/390", $"0/{t5}$1327/1329$0,0/{t3}$1335/1337$0,5/$0");
        w.Add("臨1391", "普通", ["新野崎 3番線 1345", "館浜 1番線 1410/"], "5/$", "3/1415$");
        var r = w.Ok(need);
        need(Of(r, "臨1390") is { TurnHow: "入換", TurnNext: "臨1391", TurnVia: "5番線（引上線）", TurnTime: "13:35:00" }, "引上線での入換にならない");
        // 戻りの入換を、次の列車の始発側に書く
        w.Set("臨1390", $"Operation{w.Pos(false, "新野崎")}A", $"0/{t5}$1327/1329$0,5/$0");
        w.Set("臨1391", $"Operation{w.Pos(true, "新野崎")}B", $"5/$,0/{t5}$1335/1337$0");
        need(Of(w.Ok(need), "臨1390") is { TurnHow: "入換", TurnVia: "5番線（引上線）", TurnTime: "13:35:00" }, "始発側の入換を読めない");

        // 構内入換: 江ノ原 10番線 → 13番線 → 11番線に置く、のあと 13番線 → 上り
        w.Text = Oud2Export.Write(w.Dia);
        int[] y = [w.Track("江ノ原信号場", "13番線"), w.Track("江ノ原信号場", "11番線")];
        w.Add("回1391", "回送", ["大道寺 4番線 1300", "江ノ原信号場 10番線 1305/"], "3/1255$/390", $"0/{y[0]}$1310/1312$0,0/{y[1]}$1320/1322$0,3/1330$");
        r = w.Ok(need);
        need(r.File.Trains.Count == 3 && Of(r, "回1391")!.TurnHow == "入換", $"構内入換の列車が2本できない: {string.Join(" / ", r.Items)}");
        var a = r.File.Trains.First(t => t.Number == Of(r, "回1391")!.TurnNext);
        need(a is { TurnHow: "入換", Stops: [{ Track: 13, Arr: "13:10:00" }] } && Of(r, a.TurnNext) is { TurnHow: "なし", Stops: [{ Track: 11 }] }, "構内入換の順が違う");
        w.Set("回1391", $"Operation{w.Pos(true, "江ノ原信号場")}A", $"0/{y[0]}$1310/1312$0,5/$0");
        w.Add("回1390", "回送", ["江ノ原信号場 13番線 1330", "大道寺 1番線 1335/"], "5/$", "3/1340$");
        r = w.Ok(need);
        need(r.File.Trains.Count == 2 && Of(r, "回1391") is { TurnHow: "入換", TurnNext: "回1390", TurnVia: "" }, "番線を移る入換でつながらない");
    }

    private static void Coupling(World w, Action<bool, string> need)
    {
        // 大道寺 4番線で増結、津崎で切り離し
        int d = w.Pos(true, "大道寺"), t = w.Pos(true, "津崎");
        string[] run = ["赤山町 3番線 1300", "大道寺 4番線 1330/1335", "津崎 3番線 1350/1352", "館浜 1番線 1405/"];
        w.Add("臨1391", "普通", run, "3/1255$/390", "3/1410$", null, ($"Operation{d}B", "1/1$1332"), ($"Operation{d}B.0B", "3/1320$/92"), ($"Operation{t}B", "2/0$1/1351"), ($"Operation{t}B.0A", "5/$0"));
        w.Add("回1393", "回送", ["津崎 3番線 1400", "駒野 1番線 1410/"], "5/$94", "3/1415$");
        var r = w.Ok(need);
        need(Of(r, "連臨1391") is { TurnHow: "連結", TurnNext: "臨1391", Unyo: "92", Stops: [{ St: "TH65", Track: 4, Arr: "13:20:00" }] }, "出区する増結車ができない");
        need(Of(r, "解臨1391") is { TurnHow: "発", TurnNext: "回1393", Unyo: "94", Stops: [{ St: "TH71", Track: 3, Dep: "13:51:00" }] }, "切り離した車両ができない");
        // 走ってきた列車を増結車にする
        w.Set("臨1391", $"Operation{d}B.0B", "5/$");
        w.Add("回1293", "回送", ["赤山町 3番線 1230", "大道寺 4番線 1300/"], "3/1225$/92", "5/$0");
        r = w.Ok(need);
        need(Of(r, "連臨1391") is { Stops.Count: > 5, TurnNext: "臨1391" } && r.Items.Any(i => i.Number == "連臨1391" && i.Guess.Contains("回1293")), "走ってきた増結車の列番が変わらない");
        // 所定の列車に増結（大道寺 3・4番線に停車する下り）
        w.Text = Oud2Export.Write(w.Dia);
        var p = w.Dia.Trains.First(x => x.Down && x.TurnKind == "折返" && x.Stops.FindIndex(s => s.St == "TH65" && s.Stop == "停" && s.Track == 4) is > 0 and var i && i < x.Stops.Count - 1 && DayTime.Sec(x.Stops[i].Arr) > 12 * 3600);
        w.Set(p.Number, $"Operation{d}B", "1/1$");
        w.Set(p.Number, $"Operation{d}B.0B", "3/$/92");
        need(Of(w.Ok(need), "連" + p.Number) is { TurnHow: "連結" }, "所定の列車への増結ができない");
    }

    private static void FromBase(World w, Action<bool, string> need)
    {
        // 所定の列車を大道寺で打ち切り、そこから臨時列車で続ける
        var k = w.Pos(true, "大道寺");
        w.Set("1007A", "EkiJikoku", Cells(w, "1007A", (i, c) => i > k ? "" : c));
        var s = w.Dia.ByNumber["1007A"].Stops.First(x => x.St == "TH65");
        w.Add("臨1191", "普通", [$"大道寺 {s.Track}番線 1125", "館浜 1番線 1155/"], "5/$90", "3/1200$");
        var r = w.Ok(need);
        need(Of(r, "臨1191") is { From: "1007A", Unyo: "90" }, "打ち切った列車が前運用にならない");
        // 滞泊になる列車から（終夜運転）
        w.Text = Oud2Export.Write(w.Dia);
        var stay = w.Dia.Trains.First(t => t.TurnKind == "滞泊" && t.Stops[^1].St == "TH76");
        w.Set(stay.Number, $"Operation{w.Pos(true, "館浜")}A", "5/$0");
        var at = DayTime.Sec(stay.Stops[^1].Arr)!.Value;
        string T(int m) => DayTime.ToOudia(at + m * 60);
        w.Add($"臨{DayTime.Mod(at + 1200) / 3600}90", "普通", [$"館浜 {stay.Stops[^1].Track}番線 {T(20)}", $"津崎 1番線 {T(35)}/"], "5/$90", $"3/{T(40)}$");
        r = w.Ok(need);
        need(r.File.Trains.Single().From == stay.Number, "滞泊の列車が前運用にならない");
    }

    private static void Overnight(World w, Action<bool, string> need)
    {
        // 臨時列車から、所定の始発の列車へ
        var n = w.Dia.Trains.First(t => w.Dia.Predecessor(t.Number) == null && t.Stops[0].St == "TH76" && t.Start is > 5 * 3600 and < 7 * 3600);
        var at = DayTime.Sec(n.Stops[0].Dep)!.Value;
        string T(int m) => DayTime.ToOudia(at - m * 60);
        w.Set(n.Number, $"Operation{w.Pos(false, "館浜")}B", "5/$");
        w.Add("臨491", "普通", [$"津崎 3番線 {T(40)}", $"館浜 {n.Stops[0].Track}番線 {T(20)}/"], $"3/{T(45)}$/90", "5/$0");
        var r = w.Ok(need);
        need(r.File.Overnight && Of(r, "臨491") is { TurnHow: "発" } t && t.TurnNext == n.Number, "所定の始発へつながらない");
        need(r.Items.Single().Guess.Contains("終夜運転"), "終夜運転にしたことが一覧に出ない");
    }

    private static void Notes(World w, Action<bool, string> need)
    {
        w.Add("臨1390", "普通", ["館浜 1番線 1300", "新野崎 1番線 1325/"], null, null, "運行：24ｓ　両数:6 後運用:入換/臨1391/5番線/13:35");
        w.Add("臨1391", "普通", ["新野崎 3番線 1345", "館浜 1番線 1410/"], null, null, "運行:24S 後運用:なし");
        w.Set("1007A", "Bikou", "運休:大道寺から");
        w.Set("1008A", "Bikou", "運休:全");
        var r = w.Ok(need);
        need(Of(r, "臨1390") is { Unyo: "24S", Cars: 6, TurnHow: "入換", TurnNext: "臨1391", TurnVia: "5番線（引上線）", TurnTime: "13:35:00" }, "備考の後運用を読めない");
        need(Of(r, "1007A") is { Cancel: "先", CancelAt: "TH65" } && Of(r, "1008A") is { Cancel: "全" }, "備考の運休を読めない");
    }

    // ---- 直すもの・知らせるもの ----

    private static void Stale(World w, Action<bool, string> need)
    {
        w.Text = w.Text.Replace(w.Dia.Hash, "0123456789ab");
        var r = w.Convert();
        need(r.Warnings.Any(x => x.Contains("0123456789ab")) && r.File.Base == w.Dia.Hash, "古いベースを知らせない");
        w.Text = Regex.Replace(w.Text, "Comment=.*\r\n", "Comment=\r\n");
        need(w.Convert().Warnings.Count == 1, "バージョンのないファイルを知らせない");
        need(Gokko.Common.TimetableHash.Of("{ \"a\": 1 }\r\n") == Gokko.Common.TimetableHash.Of("\uFEFF{\n\"a\":1}"), "改行と空白でハッシュが変わる");
    }

    private static void Bases(World w, Action<bool, string> need)
    {
        // 改正した所定ダイヤ: 1007A の館浜の番線を変え、581 をなくす
        var file = Path.Combine(w.Data, "Timetable.json");
        var doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file), null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
        var trains = doc["trains"]!.AsArray();
        trains.Remove(trains.First(t => (string?)t!["number"] == "581"));
        var stop = trains.First(t => (string?)t!["number"] == "1007A")!["stops"]!.AsArray()[^1]!;
        stop["track"] = 3;
        var json = Path.Combine(w.Temp, "Timetable.json");
        File.WriteAllText(json, doc.ToJsonString());
        foreach (var f in new[] { "LineData.json", "TrackRoutes.json" }) File.Copy(Path.Combine(w.Data, f), Path.Combine(w.Temp, f), true);
        var next = BaseDia.Load(json);
        need(next.Hash != w.Dia.Hash && next.Trains.Count == w.Dia.Trains.Count - 1, "改正した Timetable.json を読めない");
        // 書き出した .oud2 をベースに選ぶと、元の所定ダイヤと同じものになる
        var oud = Path.Combine(w.Temp, "base.oud2");
        Oud2Export.Save(next, oud);
        var again = BaseDia.Load(oud);
        need(again.Hash == next.Hash && Oud2Export.Write(again) == Oud2Export.Write(next), "書き出した .oud2 からベースを戻せない");
        var same = Converter.Run(Oud2Node.Load(oud), again);
        need(same.Items.Count == 0 && same.Warnings.Count == 0 && same.File.Base == next.Hash, "改正後のベースどうしで違いが出る");
        // バージョンの違うベースとは、違いと注意が出る
        var old = Converter.Run(Oud2Node.Load(oud), w.Dia);
        need(old.Items.Any(i => i.Number == "1007A") && old.Items.Any(i => i.Number == "581") && old.Warnings.Any(x => x.Contains(next.Hash) && x.Contains(w.Dia.Hash)), "バージョンの違うベースを知らせない");

        void Refuse(string text, string what)
        {
            try { BaseDia.FromOud2(Oud2Node.Parse(text)); need(false, $"{what}をベースに使えた"); }
            catch (FormatException) { }
        }
        var data = w.Text;
        w.Delete("1007A");
        Refuse(w.Text, "編集したファイル");
        Refuse(data.Replace(BaseDia.DataMark, "x"), "データのないファイル");
        Refuse(Regex.Replace(data, BaseDia.DataMark + ".{2000}", BaseDia.DataMark), "データの欠けたファイル");
        Refuse(Regex.Replace(data, BaseDia.DataMark + ".*", BaseDia.DataMark + "AAA"), "データの壊れたファイル");
        foreach (var text in new[] { "", "[]", "{}", "{\"trains\":[]}", "{\"trains\":[1]}", "{\"trains\":[{\"number\":\"1\",\"stops\":[{\"st\":\"X\"}]}]}" })
        {
            File.WriteAllText(json, text);
            try { BaseDia.Load(json); need(false, $"Timetable.json でない「{text}」をベースに使えた"); }
            catch (FormatException) { }
        }
    }

    // 反映できない変更には、必ず注意を出す
    private static void Dropped(World w, Action<bool, string> need)
    {
        var d = w.Pos(true, "大道寺");
        w.Set("777", $"Operation{d}B", null);
        need(w.Convert().Warnings.Any(x => x.StartsWith("777:") && x.Contains("増結")), "所定の増結を消したことを知らせない");
        // 追加した列車へつないだ所定の列車でも、始発の駅作業の変更は知らせる
        w.Text = Oud2Export.Write(w.Dia);
        var k = w.Pos(true, "大道寺");
        w.Set("1007A", "EkiJikoku", Cells(w, "1007A", (i, c) => i > k ? "" : c));
        var s = w.Dia.ByNumber["1007A"].Stops.First(x => x.St == "TH65");
        w.Add("臨1191", "普通", [$"大道寺 {s.Track}番線 1125", "館浜 1番線 1155/"], "5/$90", "3/1200$");
        w.Set("1007A", $"Operation{w.Pos(true, w.Dia.Station(w.Dia.ByNumber["1007A"].Stops[0].St).Name)}B", "3/$/77");
        need(w.Convert().Warnings.Any(x => x.StartsWith("1007A:") && x.Contains("駅作業")), "始発の駅作業の変更を知らせない");
        // 途中からの運転と、できない車両の付け替えが重なっても、運休は残る
        w.Text = Oud2Export.Write(w.Dia);
        w.Set("1206A", "EkiJikoku", Cells(w, "1206A", (i, c) => i < w.Pos(false, "大道寺") ? "" : c));
        w.Set("1206A", "Bikou", "車両:1065C");
        var r = w.Convert();
        need(r.File.Trains.Any(t => t is { Number: "1206A", Cancel: "まで", CancelAt: "TH65" }) && r.Warnings.Count > 0, $"付け替えられないと、途中までの運休も反映されなくなる: {r.File.ToJson()} {string.Join(" / ", r.Warnings)}");
        // 読めない時刻は、変換を止めずに知らせる
        w.Text = Oud2Export.Write(w.Dia);
        w.Add("臨1391", "普通", ["大道寺 4番線 1300", "館浜 1番線 1325/"], "3/1255$/390", "3/1330$", "後運用:入換/臨1490/99:00");
        need(w.Convert().Warnings.Any(x => x.StartsWith("臨1391:") && x.Contains("9900")), "備考の読めない時刻を知らせない");
    }

    private static void Broken(World w, Action<bool, string> need)
    {
        void Refuse(string text, string what)
        {
            try { need(Converter.Run(Oud2Node.Parse(text), w.Dia).Errors.Count > 0, $"{what}を受け付けた"); }
            catch (FormatException) { }
        }
        Refuse("", "空のファイル");
        Refuse("これはダイヤではない", "文章");
        Refuse("FileType=OuDia.1.02\r\nRosen.\r\n.\r\n", "OuDia のファイル");
        Refuse(w.Text[..(w.Text.Length / 2)], "途中で切れたファイル");
        Refuse(string.Concat(Enumerable.Repeat("A.\n", 100000)), "深い入れ子");
        Refuse(w.Text.Replace("Ekimei=大道寺", "Ekimei=別の駅"), "駅の違うファイル");
        Refuse(w.Text.Replace("1;104150/104250$1", "1;9999/104250$1"), "読めない時刻");
        Refuse(w.Text.Replace("1;104150/104250$1", "1;104150/104250$99"), "存在しない番線");
        Refuse(w.Text.Replace("Ressyabangou=1008A", "Ressyabangou=1007A"), "同じ列番");
    }

    private static void Unsupported(World w, Action<bool, string> need)
    {
        // 所定の列車の種別・区間の延長は、無視せずに知らせる
        w.Set("1007A", "Syubetsu", "8");
        var t = w.Dia.Trains.First(x => x.Down && x.Stops[^1].St == "TH70");
        var c = w.Prop(t.Number, "EkiJikoku");
        w.Set(t.Number, "EkiJikoku", c + ",1;2350$2");
        w.Set("1008A", "Bikou", "前運用:1007A 謎:1");
        var r = w.Convert();
        need(r.Warnings.Count == 4 && r.File.Trains.Count == 0, $"知らせる件数が違う: {string.Join(" / ", r.Warnings)}");
        // 途中を抜いた列車
        w.Text = Oud2Export.Write(w.Dia);
        w.Set("1007A", "EkiJikoku", Cells(w, "1007A", (i, x) => i == w.Pos(true, "大道寺") ? "" : x));
        need(w.Convert().Warnings.Any(x => x.Contains("経由なし")), "途中の駅を消したことを知らせない");
    }
}

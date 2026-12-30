using System.Text;

namespace Gokko.Oudia;

/// <summary>
/// 所定ダイヤを OuDiaSecond の .oud2 に書き出す。
/// ・スタフに載っていない途中駅は、時刻なしの通過。運転停車は OuDiaSecond にないので停車にして、備考に駅名を残す
/// ・駅作業: 前の列車があれば前列車接続、なければ出区（運行番号）。折り返しは次列車接続、入換は入る線から発車の番線まで。
///   増結車は連結する列車に増結、切り離しは元の列車に解結を付ける
/// </summary>
public static class Oud2Export
{
    public const string HashMark = "所定ダイヤのバージョン:";
    public const string DiaName = "所定ダイヤ";
    public const string StopNote = "運転停車";

    public static string Write(BaseDia dia)
    {
        var w = new Writer();
        w.Prop("FileType", "OuDiaSecond.1.16");
        w.Open("Rosen");
        w.Prop("Rosenmei", "館浜電鉄 所定ダイヤ");
        foreach (var s in dia.Stations) Station(w, s);
        foreach (var (type, label) in dia.Kinds) Kind(w, type, label);
        w.Open("Dia");
        w.Prop("DiaName", DiaName);
        w.Prop("MainBackColorIndex", "0");
        w.Prop("SubBackColorIndex", "1");
        w.Prop("BackPatternIndex", "0");
        foreach (var down in new[] { true, false })
        {
            w.Open(down ? "Kudari" : "Nobori");
            foreach (var t in dia.Trains.Where(t => t.Down == down).OrderBy(t => t.Start ?? int.MaxValue)) Train(w, dia, t);
            w.Close();
        }
        w.Close();
        w.Prop("KitenJikoku", "300");
        w.Prop("DiagramDgrYZahyouKyoriDefault", "60");
        w.Prop("EnableOperation", "2");
        w.Prop("KijunDiaIndex", "0");
        w.Prop("Comment", $"{HashMark}{dia.Hash}（運転課ダイヤ変換が使います。消さないでください）\\n{BaseDia.DataMark}{dia.Pack()}");
        w.Close();
        DispProp(w);
        w.Prop("FileTypeAppComment", "GokkoOudia");
        return w.ToString();
    }

    public static void Save(BaseDia dia, string path) => File.WriteAllText(path, Write(dia), new UTF8Encoding(true));

    private static void Station(Writer w, BaseStation s)
    {
        var numbered = s.Tracks.Any(t => t.No != null);
        w.Open("Eki");
        w.Prop("Ekimei", s.Name);
        w.Prop("Ekijikokukeisiki", numbered ? "Jikokukeisiki_Hatsuchaku" : "Jikokukeisiki_Hatsu");
        w.Prop("Ekikibo", numbered ? "Ekikibo_Syuyou" : "Ekikibo_Ippan");
        w.Prop("DownMain", s.DownMain.ToString());
        w.Prop("UpMain", s.UpMain.ToString());
        if (numbered)
        {
            w.Prop("JikokuhyouTrackDisplayKudari", "1");
            w.Prop("JikokuhyouTrackDisplayNobori", "1");
            w.Prop("DiagramTrackDisplay", "1");
        }
        w.Open("EkiTrack2Cont");
        foreach (var t in s.Tracks)
        {
            w.Open("EkiTrack2");
            w.Prop("TrackName", t.Name);
            w.Prop("TrackRyakusyou", t.No?.ToString() ?? (t.IsMain ? "本" : t.Name.Replace("入換", "")[..1]));
            w.Close();
        }
        w.Close();
        w.Close();
    }

    private static void Kind(Writer w, string type, string label)
    {
        // 色は BBGGRR
        var color = type switch { "特急" => "002020D0", "快急" => "00B030A0", "急行" => "000070E8", "区急" => "00807800", "準急" => "00308030", "普通" => "00303030", "回送" => "00909090", _ => "00B07040" };
        w.Open("Ressyasyubetsu");
        w.Prop("Syubetsumei", label);
        w.Prop("Ryakusyou", label);
        w.Prop("JikokuhyouMojiColor", color);
        w.Prop("JikokuhyouFontIndex", "0");
        w.Prop("JikokuhyouBackColor", "00FFFFFF");
        w.Prop("DiagramSenColor", color);
        w.Prop("DiagramSenStyle", type == "回送" ? "SenStyle_Hasen" : "SenStyle_Jissen");
        if (type == "特急") w.Prop("DiagramSenIsBold", "1");
        w.Prop("StopMarkDrawType", "EStopMarkDrawType_DrawOnStop");
        w.Close();
    }

    private static void Train(Writer w, BaseDia dia, BaseTrain t)
    {
        var n = dia.Stations.Count;
        int Pos(string st) => t.Down ? dia.Order[st] : n - 1 - dia.Order[st];
        BaseStation At(int pos) => dia.Stations[t.Down ? pos : n - 1 - pos];
        var stops = t.Stops.ToDictionary(s => Pos(s.St));
        int a = Pos(t.Stops[0].St), b = Pos(t.Stops[^1].St);
        w.Open("Ressya");
        w.Prop("Houkou", t.Down ? "Kudari" : "Nobori");
        w.Prop("Syubetsu", dia.Kinds.IndexOf((t.Type, t.Label)).ToString());
        w.Prop("Ressyabangou", t.Number);
        var cells = new List<string>(Enumerable.Repeat("", a));
        for (var i = a; i <= b; i++)
        {
            var st = At(i);
            var main = t.Down ? st.DownMain : st.UpMain;
            if (!stops.TryGetValue(i, out var s)) { cells.Add($"2${main}"); continue; }
            var time = (DayTime.Sec(s.Arr), DayTime.Sec(s.Dep)) switch
            {
                (null, null) => "",
                (null, { } d) => ";" + DayTime.ToOudia(d),
                ({ } x, null) => $";{DayTime.ToOudia(x)}/",
                ({ } x, { } d) => $";{DayTime.ToOudia(x)}/{DayTime.ToOudia(d)}"
            };
            cells.Add($"{(s.Stop == "通" ? 2 : 1)}{time}${TrackIndex(st, s.Track, t.Down)}");
        }
        w.Prop("EkiJikoku", string.Join(",", cells));
        foreach (var (key, value) in Operations(dia, t, a, b, Pos)) w.Prop(key, value);
        var note = $"運行{t.Unyo} {t.Dest}行";
        var held = t.Stops.Where(s => s.Stop == "運停").Select(s => dia.Station(s.St).Name).ToList();
        if (held.Count > 0) note += $" {StopNote} {string.Join("・", held)}";
        w.Prop("Bikou", note);
        w.Close();
    }

    private static int TrackIndex(BaseStation s, int? track, bool down)
    {
        var i = track != null ? s.Tracks.FindIndex(t => t.No == track) : s.Tracks.FindIndex(t => t.Name == (down ? "下り本線" : "上り本線"));
        return i >= 0 ? i : down ? s.DownMain : s.UpMain;
    }

    private static IEnumerable<(string, string)> Operations(BaseDia dia, BaseTrain t, int a, int b, Func<string, int> pos)
    {
        static string Clock(int? v) => v is { } x ? DayTime.ToOudia(x) : "";
        var first = t.Stops[0];
        var last = t.Stops[^1];
        var start = DayTime.Sec(first.Dep ?? first.Arr);
        var end = DayTime.Sec(last.Arr ?? last.Dep);
        var before = new List<string> { dia.Predecessor(t.Number) is { } p && (p.Length < t.Number.Length && t.Number == "解" + p || dia.Joins(dia.ByNumber[p])) ? "5/$" : $"3/{Clock(start - 60)}$/{t.Unyo}" };
        var after = new List<string>();
        var next = dia.Joins(t) ? dia.ByNumber[t.Successor] : null;
        if (next != null || t.TurnKind == "併結")
        {
            if (next != null && (t.TurnHow == "入換" || next.Stops[0].Track != last.Track))
            {
                var st = dia.Station(last.St);
                var via = t.TurnHow != "入換" ? null : t.TurnVia.Length > 0 ? t.TurnVia : next.Stops[0].Track == last.Track ? null
                    : st.Outs.FirstOrDefault(o => o.Down == t.Down && o.From == last.Track).Label;
                if (via != null && st.Tracks.FindIndex(x => x.Key == BaseStation.KeyOf(via)) is var v and >= 0)
                    after.Add($"0/{v}${Clock(end + 60)}/{Clock(end + 120)}$0");
                // 発車の番線へ入る入換は、発車までに終わるように書く
                var leave = next.Start is { } l ? DayTime.Mod(l) : (int?)null;
                var move = DayTime.Sec(t.TurnTime) ?? leave;
                if (move + 60 > leave) move = leave - 60;
                if (via != null || next.Stops[0].Track != last.Track)
                    after.Add($"0/{TrackIndex(st, next.Stops[0].Track, next.Down)}${Clock(move)}/{Clock(move + 60)}$0");
            }
            after.Add("5/$0");
        }
        else after.Add($"3/{Clock(end + 60)}$");

        // 増結・解結（この列車に、所定の増結車・切り離した車両があるとき）
        var nested = new List<(string, string)>();
        void Attach(string st, string op, string nest, bool release)
        {
            var i = pos(st);
            var side = i == b ? "A" : "B";
            if (i == b) after.Insert(0, op);
            else if (i == a) before.Add(op);
            else nested.Add(($"Operation{i}B", op));
            var at = i == b || i != a ? 0 : before.Count - 1;
            nested.Add(($"Operation{i}{side}.{at}{(release ? "A" : "B")}", nest));
        }
        foreach (var c in dia.Trains.Where(x => x.TurnKind == "併結" && x.TurnNumber == t.Number))
            Attach(c.Stops[^1].St, $"1/1${Clock(DayTime.Sec(t.Stops.First(s => s.St == c.Stops[^1].St).Arr))}", "5/$", false);
        if (dia.ByNumber.TryGetValue("解" + t.Number, out var part))
            Attach(part.Stops[0].St, $"2/0$1/{Clock(DayTime.Sec(part.Stops[0].Dep ?? part.Stops[0].Arr))}", "5/$0", true);

        yield return ($"Operation{a}B", string.Join(",", before));
        foreach (var x in nested) yield return x;
        yield return ($"Operation{b}A", string.Join(",", after));
    }

    private static void DispProp(Writer w)
    {
        w.Open("DispProp");
        const string font = "PointTextHeight=9;Facename=Meiryo UI";
        foreach (var style in new[] { "", ";Bold=1", ";Itaric=1", ";Bold=1;Itaric=1", "", "", "", "" }) w.Prop("JikokuhyouFont", font + style);
        w.Prop("JikokuhyouVFont", "PointTextHeight=9;Facename=@Meiryo UI");
        foreach (var k in new[] { "DiaEkimeiFont", "DiaJikokuFont", "DiaRessyaFont", "OperationTableFont", "AllOperationTableJikokuFont", "CommentFont" }) w.Prop(k, font);
        w.Prop("DiaMojiColor", "00000000");
        foreach (var c in new[] { "00FFFFFF", "00F0F0F0", "00FFFFFF", "00FFFFFF", "00FFFFFF" }) w.Prop("DiaBackColor", c);
        w.Prop("DiaRessyaColor", "00000000");
        w.Prop("DiaJikuColor", "00C0C0C0");
        foreach (var c in new[] { "00FFFFFF", "00F0F0F0", "00FFFFFF", "00FFFFFF" }) w.Prop("JikokuhyouBackColor", c);
        w.Prop("EkimeiLength", "7");
        w.Prop("JikokuhyouRessyaWidth", "8");
        w.Prop("AnySecondIncDec1", "5");
        w.Prop("AnySecondIncDec2", "15");
        w.Prop("OperationNumberRows", "1");
        w.Close();
    }

    private sealed class Writer
    {
        private readonly StringBuilder _s = new();
        public void Open(string name) => _s.Append(name).Append(".\r\n");
        public void Close() => _s.Append(".\r\n");
        public void Prop(string key, string value) => _s.Append(key).Append('=').Append(value.ReplaceLineEndings(" ")).Append("\r\n");
        public override string ToString() => _s.ToString();
    }
}

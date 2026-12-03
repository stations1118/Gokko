using System.Runtime.CompilerServices;

namespace Gokko.Server.Services;

// 待ちの理由の「種類＋相手の列番」。
// 待ちの理由は、画面・記録に出す文（StationRun の ArriveWait・DepartWait など）で持っている。その文を作るときに、
// 種類と相手の列番をここに添えておき、読み戻す側（詰まりのほどき・接続の一覧など）は文を探さずにこれを読む。
// 添える先は文そのもの（同じ文の入れ物）。待ちの理由の文は ?? でつないでそのまま StationRun に入るので、文が残っている間は種類も残る
// （進路の判断が ReferenceEquals で conflict の文かを見ているのと同じ考え方）。文を包んで新しい文を作るときは Wrapped で添え直す
public sealed partial class RouteEngine
{
    /// <summary>待ちの種類（相手の列番を読み戻すものだけ）。</summary>
    private enum WaitKind
    {
        /// <summary>進路の範囲・前方に列車がいる（「在線（X）」「前方在線（X）」）。</summary>
        Occupied,
        /// <summary>単線区間の対向列車（「単線区間に対向列車（X）」「対向列車（X）を先に通す」「○○△番線に対向列車（X）」など）。</summary>
        Opposing,
        /// <summary>接続待ち（「接続待ち（X の○○着を待つ…）」）。</summary>
        Connection,
    }

    /// <summary>
    /// 待ちの種類と相手の列番。StationId・Track は、相手の駅の番線をふさいでいる対向列車（NextTrackBlocker）のときだけ。
    /// Wrapped は、ほかの待ちの文を包んだ文（「場内待ち（在線（X））」など）。
    /// </summary>
    private sealed record WaitTag(WaitKind Kind, string Train, string? StationId = null, int? Track = null, bool Wrapped = false);

    private readonly ConditionalWeakTable<string, WaitTag> _waitTags = new();

    /// <summary>待ちの理由の文 text に、種類と相手の列番を添えて返す（文は変えない）。</summary>
    private string Tagged(string text, WaitKind kind, string train, string? stationId = null, int? track = null)
    {
        _waitTags.AddOrUpdate(text, new WaitTag(kind, train, stationId, track));
        return text;
    }

    /// <summary>ほかの待ちの文 inner を包んで作った文 text に、inner の種類と相手を（包んだ印を付けて）添え直して返す。</summary>
    private string Wrapped(string text, string? inner)
    {
        if (TagOf(inner) is { } t) _waitTags.AddOrUpdate(text, t with { Wrapped = true });
        return text;
    }

    /// <summary>待ちの理由の文に添えた種類と相手の列番。添えていなければ null。</summary>
    private WaitTag? TagOf(string? text) => text != null && _waitTags.TryGetValue(text, out var t) ? t : null;
}

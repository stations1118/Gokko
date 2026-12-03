using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 画面からの呼び出しの、乗務員のログインの確かめ（ヘッダー X-Crew-Token のログインの合い札）。
/// 合い札の読み出しと、ログインしていないときに返す 401 を、ここにまとめる。
/// </summary>
public static class CrewAuth
{
    public const string TokenHeader = "X-Crew-Token";

    /// <summary>ヘッダーのログインの合い札（なければ空）。</summary>
    public static string CrewToken(this HttpRequest request) => request.Headers[TokenHeader].ToString();

    /// <summary>ヘッダーの合い札でログインしている人の社員番号。使えない合い札・仮の合い札なら null。</summary>
    public static string? CrewIdOf(this CrewRoster crew, HttpRequest request) => crew.UserOfToken(request.CrewToken());

    /// <summary>ログインしていない（401「ログインしてください」）。</summary>
    public static IResult LoginRequired() => Results.Json(new { message = "ログインしてください" }, statusCode: 401);

    /// <summary>ログインしていない・切れた（401。画面はログインの画面を出す）。合い札があれば「切れました」と返す。</summary>
    public static IResult LoginExpired(string token) =>
        Results.Json(new { message = token.Length > 0 ? "ログインが切れました。もう一度ログインしてください" : "ログインしてください", login = true }, statusCode: 401);
}

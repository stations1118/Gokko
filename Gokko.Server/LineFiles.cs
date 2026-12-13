using System.Text.RegularExpressions;
using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 線路のデータ（Data/Line の CSV）。git に入れず、反映のときに別に置く。
/// ログインした乗務員にだけ、ファイルをそのまま返す（サーバーは中身を読まない）。
/// </summary>
public static partial class LineFiles
{
    public const string DirName = "Line";

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,64}\.csv$")]
    private static partial Regex FileName();

    public static void MapLineFiles(this WebApplication app, string dataDir)
    {
        var dir = Path.GetFullPath(Path.Combine(dataDir, DirName));
        app.MapGet("/api/line/{name}", (HttpContext http, string name, CrewRoster crew) =>
        {
            if (crew.CrewIdOf(http.Request) is null) return CrewAuth.LoginRequired();
            if (!FileName().IsMatch(name)) return Results.NotFound();
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) return Results.NotFound();
            http.Response.Headers.CacheControl = "no-store";
            return Results.File(path, "text/csv; charset=utf-8");
        });
    }
}

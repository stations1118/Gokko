using Gokko.Server.Services;

namespace Gokko.Server;

/// <summary>
/// 内線の番号帳。/api/admin/extension は管理画面 admin.html の「内線番号」（ヘッダー X-Admin-Key に AdminKey を付けて呼ぶ）、
/// /api/extension/phones は電話機のページ phone.html と駅係員のクライアントの［携帯電話］の選択肢（ログインした人だけ）。
/// </summary>
public static class ExtensionEndpoints
{
    private const int MaxCsvBytes = 256 * 1024;

    public static void MapExtensionEndpoints(this WebApplication app, ServerOptions options)
    {
        var g = app.MapGroup("/api/admin/extension").AddEndpointFilter((ctx, next) => AdminEndpoints.RequireAdminKey(options, ctx, next));

        g.MapGet("", (ExtensionBook book) => Results.Ok(View(book)));

        g.MapGet("/csv", (ExtensionBook book) => Results.File(book.Export(), "text/csv; charset=utf-8", ExtensionBook.FileName));

        // 本文は CSV のファイルそのもの
        g.MapPost("/csv", async (HttpRequest request, ExtensionBook book, ExtensionPublisher publisher, IncidentManager incidents) =>
        {
            using var body = new MemoryStream();
            var buffer = new byte[16 * 1024];
            for (int n; (n = await request.Body.ReadAsync(buffer)) > 0;)
            {
                body.Write(buffer, 0, n);
                if (body.Length > MaxCsvBytes) return Results.BadRequest(new { message = "ファイルが大きすぎます（256KB まで）" });
            }

            var errors = book.Import(body.ToArray());
            if (errors.Count > 0) return Results.BadRequest(new { message = string.Join("\n", errors) });
            incidents.Note($"内線の番号帳を読み込みました（{book.Current.Entries.Count}件）");
            await publisher.PublishAsync();
            return Results.Ok(View(book));
        });

        app.MapGet("/api/extension/phones", (HttpRequest request, CrewRoster crew, ExtensionBook book, ExtensionExchange exchange) =>
        {
            if (crew.CrewIdOf(request) is not { } crewId) return CrewAuth.LoginExpired(request.CrewToken());
            var current = book.Current;
            var states = exchange.MobileStates(crewId);
            // 固定電話の後ろに、駅の携帯電話
            return Results.Ok(current.Entries.Where(e => !current.IsDispatcher(e))
                .Select(e => (object)new { number = e.Number, place = e.Place, phone = e.Phone })
                .Concat(current.Mobiles.Select(m =>
                {
                    var (inUse, mine) = states.GetValueOrDefault(m.Label);
                    return (object)new { number = m.Number, place = m.Place, phone = m.Phone, mobile = true, inUse, mine };
                })));
        });
    }

    private static object View(ExtensionBook book) => new
    {
        count = book.Current.Entries.Count,
        notices = book.Current.Notices,
        errors = book.LoadErrors
    };
}

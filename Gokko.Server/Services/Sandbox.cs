using System.Collections.Concurrent;
using System.Text.Json;
using Gokko.Common;
using Gokko.Server.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Services;

/// <summary>
/// サンドボックスサーバー（新機能を本番に載せる前に試すサーバー）として動かすときの設定。設定の "Gokko:Sandbox"。
/// 本番では何も書かない（Enabled = false）。サンドボックスは機能ごとに別のフォルダ・別のデータで動く（deploy/sandbox/README.md）。
/// </summary>
public sealed class SandboxOptions
{
    /// <summary>サンドボックスとして動いているか。true なら、すべての画面に帯を出す。</summary>
    public bool Enabled { get; set; }

    /// <summary>試している機能の名前（帯に出す）。</summary>
    public string Title { get; set; } = "";

    /// <summary>載せている版（コミットの短い番号など）。</summary>
    public string Build { get; set; } = "";

    /// <summary>
    /// 使ってもらうクライアント（サンドボックス用の exe の「名前/版」。例: route-ui/261216_01）。
    /// 書いてあれば、ほかのクライアントの参加を断って、入れ替えを案内する。空なら見ない。
    /// </summary>
    public string Client { get; set; } = "";
}

/// <summary>
/// 本番とサンドボックスの切り替え（admin.html）の設定。設定の "Gokko:Switch"。
/// Dir が空なら切り替えは使えない（手元で動かすときなど）。
/// </summary>
public sealed class SwitchOptions
{
    /// <summary>切り替え役（deploy/sandbox/gokko-switch）とのやりとりに使うフォルダ。例: /run/gokko-switch</summary>
    public string Dir { get; set; } = "";

    /// <summary>切り替えたあとに開く管理画面の場所（admin.html にだけ出す）。アドレスなので git には書かず、サーバーの環境変数で渡す。</summary>
    public string MainUrl { get; set; } = "";
    public string SandboxUrl { get; set; } = "";
}

/// <summary>
/// クライアントでつながっている人。PlayerRegistry.Count は在線として数える運転士だけなので、
/// 車掌・添乗・司令員・駅係員も入れて数える（切り替えで切れる人を、漏れなく見せるため）。
/// ブラウザの画面だけを開いている人は入らない。
/// </summary>
public sealed class ConnectedClients
{
    private readonly ConcurrentDictionary<string, CrewRole> _roles = new();

    public int Count => _roles.Count;
    public void Add(string connectionId, CrewRole role) => _roles[connectionId] = role;
    public void Remove(string connectionId) => _roles.TryRemove(connectionId, out _);

    /// <summary>「運転士 2人・司令員 1人」の形。誰もいなければ空。</summary>
    public string Text() => string.Join("・", _roles.Values.GroupBy(r => r).OrderBy(g => g.Key).Select(g => $"{Name(g.Key)} {g.Count()}人"));

    private static string Name(CrewRole role) => role switch
    {
        CrewRole.Conductor => "車掌",
        CrewRole.Rider => "添乗",
        CrewRole.Dispatcher => "司令員",
        CrewRole.StationStaff => "駅係員",
        _ => "運転士"
    };
}

/// <summary>クライアントの参加・退出を数える。サンドボックスでは、決めたクライアント以外の参加を断る。</summary>
public sealed class ConnectedClientsFilter(ConnectedClients connected, ServerOptions options) : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (context.Hub is not GameHub || context.HubMethodName != Protocol.Join || context.HubMethodArguments.FirstOrDefault() is not JoinRequest request)
            return await next(context);

        var need = options.Sandbox.Enabled ? options.Sandbox.Client : "";
        if (need.Length > 0 && request.ClientBuild != need)
            return new JoinResult { Message = $"このサンドボックスでは、専用のクライアント（{need}）を使ってください。GitHub のプレリリースから取れます" };

        var result = await next(context);
        if (result is JoinResult { Ok: true }) connected.Add(context.Context.ConnectionId, request.Role);
        return result;
    }

    public Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        if (context.Hub is GameHub) connected.Remove(context.Context.ConnectionId);
        return next(context, exception);
    }
}

/// <summary>
/// 本番とサンドボックスの切り替えの依頼を置く・今の様子を読む。
/// サーバーはサービスを止めたり起こしたりする権限を持たない。決まったフォルダに依頼を1つ置くだけで、
/// 実際の切り替えは VM 側の切り替え役（deploy/sandbox/gokko-switch）が、依頼の中身と人数を確かめ直してから行う。
/// </summary>
public sealed class SandboxSwitch(ServerOptions options)
{
    public sealed record Box(string Name, string Title, string Build);

    /// <param name="Active">動いているもの。"main" は本番、ほかはサンドボックスの名前。</param>
    /// <param name="EndsAt">自動で本番に戻す時刻（サンドボックスのときだけ）。</param>
    /// <param name="Message">最後の切り替えの結果。</param>
    public sealed record State(string Active, bool Busy, DateTimeOffset? EndsAt, string? Message, List<Box> Sandboxes);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool Available => options.Switch.Dir.Length > 0 && Directory.Exists(Path.Combine(options.Switch.Dir, "request"));

    public State? Read()
    {
        if (options.Switch.Dir.Length == 0) return null;
        try
        {
            return JsonSerializer.Deserialize<State>(File.ReadAllText(Path.Combine(options.Switch.Dir, "state.json")), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>依頼を置く。connected は、押した人が確かめた人数（切り替え役は、これより増えていたら断る）。</summary>
    public void Request(string action, string name, int connected)
    {
        var dir = Path.Combine(options.Switch.Dir, "request");
        // 中身は「操作 名前 人数」の1行。書いている途中のものを読まれないように、別の場所に書いてから移す（切り替え役は .tmp を読まない）
        var id = Guid.NewGuid().ToString("N");
        var tmp = Path.Combine(dir, id + ".tmp");
        File.WriteAllText(tmp, $"{action} {(name.Length > 0 ? name : "-")} {connected}\n");
        File.Move(tmp, Path.Combine(dir, id + ".req"));
    }
}

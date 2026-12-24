namespace Gokko.Client;

/// <summary>
/// 車掌・添乗のゲームへ送るノッチを抑える速度。ATS が見張っている区間は ATS の速度（ふだんは制限速度 +5）より少し下、
/// 見張っていない区間（ATS の速度が 3000 など）は無し。ATS の速度が読めなければ、制限速度。
/// </summary>
internal static class CrewSpeedCap
{
    public const double LimitMargin = 1.5;      // 加速の側に足すのは、守る速度よりこれだけ下まで（km/h）
    public const double AtsBelow = 3;           // ATS が見張っている区間は、ATS の速度よりこれだけ下を守る速度にする（km/h）
    private const double AtsFreeSpeed = 1000;   // ATS の速度がこれ以上なら、ATS は今の制限速度を見張っていない（超えても止められない）
    private const double CatchUpMargin = 1;     // 運転士に追いつくときも、ATS の速度よりこれだけ下まで（km/h）
    private const double CatchUpOver = 5;       // 同じく、運転士より速くしてよい分（km/h）
    private const double DriverOverAts = 0.5;   // 同じく、運転士の速度がこちらの ATS の速度をこれより超えていれば広げない（km/h）

    /// <summary>
    /// Max: 加速してよいのはここまで。CoastAbove: これを超えたら N まで。BrakeAbove: これを超えたらブレーキを入れる。
    /// <paramref name="catchUp"/>（距離優先で、ATS の表示が出ていないとき）は、運転士が守る速度より速ければ、ATS の速度の手前まで広げる。
    /// 運転士がこちらの ATS の速度を超えていれば、速い区間へ先に抜けたとみなして広げない。
    /// フリーモードの頭打ち照査が効いていると、110km/h の区間で ATS の速度が 110 になり、守る速度が 105.5km/h まで下がって離されるため。
    /// </summary>
    public static (double Max, double CoastAbove, double BrakeAbove) For(float atsSpeed, float speedLimit, float driverSpeed, bool catchUp)
    {
        var atsFree = atsSpeed >= AtsFreeSpeed;
        var limit = atsFree ? 999 : atsSpeed > 0 ? atsSpeed - AtsBelow : speedLimit > 0 ? speedLimit : 999;
        var max = limit - LimitMargin;
        if (catchUp && !atsFree && atsSpeed > 0 && driverSpeed <= atsSpeed + DriverOverAts)
        {
            var raised = Math.Min(driverSpeed + CatchUpOver, atsSpeed - CatchUpMargin);
            if (raised > max) return (raised, Math.Max(limit - 1, raised + 0.5), Math.Max(limit + 1, raised + 0.7)); // 広げてもしきい値は下げない
        }

        return (max, limit - 1, limit + 1);
    }
}

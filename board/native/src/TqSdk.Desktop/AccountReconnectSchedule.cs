namespace TqSdk.Desktop;

/// <summary>账户日盘/夜盘重连时间表：08:30 与 20:30，各每日触发一次。</summary>
internal static class AccountReconnectSchedule
{
    public static string? SlotAt(DateTimeOffset now) =>
        now.Hour switch
        {
            8 when now.Minute == 30 => "08:30",
            20 when now.Minute == 30 => "20:30",
            _ => null,
        };

    public static string Key(DateTimeOffset now, string slot) => $"{now:yyyyMMdd}-{slot}";
}

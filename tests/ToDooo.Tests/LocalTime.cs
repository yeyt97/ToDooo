namespace ToDooo.Tests;

/// <summary>
/// 测试里的 ICS 都用 <c>TZID=Asia/Shanghai</c>，解析后会落到「运行这台机器的本地时间」。
/// 断言如果直接写 <c>new DateTime(2026, 11, 9, 9, 0, 0)</c>，就只在东八区的机器上成立，
/// CI（UTC）必挂。统一用这里换算：上海墙钟时间 → 本地时间，任何时区都成立。
/// </summary>
internal static class LocalTime
{
    private static readonly TimeZoneInfo Shanghai = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    public static DateTime FromShanghai(int year, int month, int day, int hour = 0, int minute = 0) =>
        TimeZoneInfo.ConvertTime(
            new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified),
            Shanghai,
            TimeZoneInfo.Local);
}

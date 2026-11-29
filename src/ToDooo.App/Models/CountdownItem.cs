namespace ToDooo.Models;

/// <summary>一个倒数日：标题 + 目标日期，可选备注。</summary>
public sealed class CountdownItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    public string Title { get; set; } = string.Empty;

    /// <summary>目标日期（只取日期部分）。</summary>
    public DateTime TargetDate { get; set; } = DateTime.Today;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>距离目标还有多少天（今天为 0，过去为负）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int DaysFromToday => (TargetDate.Date - DateTime.Today).Days;
}

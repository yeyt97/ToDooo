using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ToDooo.Helpers;
using ToDooo.Services;
using Windows.UI;

namespace ToDooo.Views;

internal static class SubtaskDuePrompt
{
    public static async Task<(bool Confirmed, DateTime? DueAt)> ShowAsync(
        XamlRoot? xamlRoot,
        ElementTheme theme,
        DateTime? current,
        string title = "设置子任务时间",
        Appearance.TintMode tintMode = Appearance.TintMode.Auto)
    {
        if (xamlRoot is null)
        {
            return (false, null);
        }

        var now = DateTime.Now;
        var datePicker = new DatePicker
        {
            Date = new DateTimeOffset(current?.Date ?? now.Date),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var timePicker = new TimePicker
        {
            ClockIdentifier = "24HourClock",
            MinuteIncrement = 5,
            SelectedTime = RoundToFiveMinutes(current?.TimeOfDay ?? now.TimeOfDay),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(datePicker);
        panel.Children.Add(timePicker);

        var dialog = CreateDialog(xamlRoot, theme, title, panel, Clearable.SecondaryButton, tintMode);
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary)
        {
            return (true, null);
        }

        if (result != ContentDialogResult.Primary)
        {
            return (false, null);
        }

        var date = datePicker.Date.Date;
        return (true, date + (timePicker.SelectedTime ?? TimeSpan.Zero));
    }

    /// <summary>
    /// 只问时间：日期已经由拖放决定，选好时间点「确定」就落库。
    /// </summary>
    public static async Task<(bool Confirmed, TimeSpan? Time)> ShowTimeAsync(
        XamlRoot? xamlRoot,
        ElementTheme theme,
        TimeSpan? current,
        string title = "设置时间",
        Appearance.TintMode tintMode = Appearance.TintMode.Auto)
    {
        if (xamlRoot is null)
        {
            return (false, null);
        }

        var timePicker = new TimePicker
        {
            ClockIdentifier = "24HourClock",
            MinuteIncrement = 5,
            SelectedTime = RoundToFiveMinutes(current ?? DateTime.Now.TimeOfDay),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        var dialog = CreateDialog(xamlRoot, theme, title, timePicker, Clearable.NoButton, tintMode);
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary
            ? (true, timePicker.SelectedTime ?? TimeSpan.Zero)
            : (false, null);
    }

    private enum Clearable
    {
        NoButton,
        SecondaryButton,
    }

    private static ContentDialog CreateDialog(
        XamlRoot xamlRoot,
        ElementTheme theme,
        string title,
        object content,
        Clearable clearable,
        Appearance.TintMode tintMode)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = "确定",
            SecondaryButtonText = clearable == Clearable.SecondaryButton ? "清除" : string.Empty,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        return DialogTheme.Apply(dialog, theme, tintMode);
    }

    private static TimeSpan RoundToFiveMinutes(TimeSpan value)
    {
        var minutes = (int)Math.Round(value.TotalMinutes / 5.0) * 5;
        return TimeSpan.FromMinutes(minutes % (24 * 60));
    }
}

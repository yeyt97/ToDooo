using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ToDooo.Helpers;
using ToDooo.Models;
using ToDooo.Services;
using Windows.UI;

namespace ToDooo.Views;

/// <summary>
/// 日历里的「看详情 / 编辑 / 删除」这套弹窗。
/// 从 CalendarWindow.xaml.cs 里拆出来的：那一个文件原本快 5200 行，
/// 光这套东西就占了一千多行，改一处得在几千行里翻。
/// </summary>
public sealed partial class CalendarWindow
{    private Grid BuildDetailRow(CalendarEntry entry)
    {
        var scale = GetUiScale();
        var row = new Grid
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, Math.Round(6 * scale), 8, Math.Round(6 * scale)),
            Background = (Brush)Application.Current.Resources["LayerFillSecondaryBrush"],
            CanDrag = true,
        };
        row.Tapped += async (_, _) => await ShowItemPreviewAsync(entry);
        row.PointerEntered += (_, _) =>
            row.Background = (Brush)Application.Current.Resources["HoverBrush"];
        row.PointerExited += (_, _) =>
            row.Background = (Brush)Application.Current.Resources["LayerFillSecondaryBrush"];
        row.DragStarting += (sender, args) =>
        {
            _draggedEntry = entry;
            _draggedEvent = null;
            args.Data.Properties[DragKey] = true;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        };
        row.DropCompleted += (_, _) => _draggedEntry = null;
        AttachEntryContextFlyout(row, entry);

        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 与主界面待办行一致：可直接点选的圆圈 + 标签色竖线。
        var check = new CheckBox
        {
            IsChecked = entry.IsDone,
            Style = (Style)Application.Current.Resources["TodoCompletionCheckBoxStyle"],
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, "标记完成");
        check.Tapped += (_, args) => args.Handled = true;
        check.Click += (_, _) =>
        {
            if (_viewModel is null)
            {
                return;
            }

            var done = check.IsChecked == true;
            if (entry.Subtask is { } subtask)
            {
                _viewModel.SetSubtaskDone(entry.Parent, subtask, done);
            }
            else
            {
                _viewModel.SetDone(entry.Parent, done);
            }

            Refresh();
        };
        content.Children.Add(check);

        var bar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(1.5),
            VerticalAlignment = VerticalAlignment.Stretch,
            Background = new SolidColorBrush(TagColor(entry.TagIndex)),
        };
        Grid.SetColumn(bar, 1);
        content.Children.Add(bar);

        var title = new TextBlock
        {
            Text = entry.Title,
            FontSize = Math.Round(12 * scale * CalendarFontFactor(), 1),
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.Clip,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources[
                entry.IsDone ? "TextMutedBrush" : "TextPrimaryBrush"],
            TextDecorations = entry.IsDone
                ? Windows.UI.Text.TextDecorations.Strikethrough
                : Windows.UI.Text.TextDecorations.None,
        };
        EnableEntryTitleEditing(title, entry);
        SetTitleToolTip(title, entry.FullTitle);
        Grid.SetColumn(title, 2);
        content.Children.Add(title);

        var time = new TextBlock
        {
            Text = entry.DueAt?.ToString("HH:mm") ?? string.Empty,
            FontSize = Math.Round(11 * scale * CalendarFontFactor(), 1),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources[
                entry.IsOverdue ? "OverdueBrush" : "TextMutedBrush"],
        };
        Grid.SetColumn(time, 3);
        content.Children.Add(time);

        row.Children.Add(content);
        return row;
    }

    private void AddSubtaskRows(
        StackPanel panel,
        TodoItem parent,
        DateTime? selectedDate,
        bool undatedOnly,
        bool showUndated = true)
    {
        foreach (var subtask in parent.Subtasks)
        {
            if (undatedOnly && (subtask.DueAt is not null || subtask.IsDone))
            {
                continue;
            }

            panel.Children.Add(BuildSubtaskRow(parent, subtask, selectedDate, showUndated));
        }
    }

    private Grid BuildSubtaskRow(
        TodoItem parent,
        SubtaskItem subtask,
        DateTime? selectedDate,
        bool showUndated = true)
    {
        var scale = GetUiScale();
        var entry = new CalendarEntry(parent, subtask);
        var row = new Grid
        {
            // 缩进表示层级：从主任务文字左缘起排。
            Padding = new Thickness(Math.Round(34 * scale), 2, 6, 2),
            Background = (Brush)Application.Current.Resources["TransparentBrush"],
            CanDrag = true,
        };
        row.Tapped += async (_, _) => await ShowItemPreviewAsync(entry);
        row.PointerEntered += (_, _) =>
            row.Background = (Brush)Application.Current.Resources["HoverBrush"];
        row.PointerExited += (_, _) =>
            row.Background = (Brush)Application.Current.Resources["TransparentBrush"];
        row.DragStarting += (sender, args) =>
        {
            _draggedEntry = entry;
            _draggedEvent = null;
            args.Data.Properties[DragKey] = true;
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        };
        row.DropCompleted += (_, _) => _draggedEntry = null;
        AttachEntryContextFlyout(row, entry);

        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 子任务同样用可点的圆圈 + 细一点的标签色竖线，只靠缩进区分层级。
        var check = new CheckBox
        {
            IsChecked = subtask.IsDone,
            Style = (Style)Application.Current.Resources["TodoCompletionCheckBoxStyle"],
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, "标记完成");
        check.Tapped += (_, args) => args.Handled = true;
        check.Click += (_, _) =>
        {
            if (_viewModel is null)
            {
                return;
            }

            _viewModel.SetSubtaskDone(parent, subtask, check.IsChecked == true);
            Refresh();
        };
        content.Children.Add(check);

        var bar = new Border
        {
            Width = 2,
            CornerRadius = new CornerRadius(1),
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0.7,
            Background = new SolidColorBrush(TagColor(parent.TagIndex)),
        };
        Grid.SetColumn(bar, 1);
        content.Children.Add(bar);

        var title = new TextBlock
        {
            Text = subtask.Title,
            FontSize = Math.Round(11 * scale * CalendarFontFactor(), 1),
            MaxLines = 1,
            TextTrimming = TextTrimming.Clip,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)Application.Current.Resources[
                subtask.IsDone ? "TextMutedBrush" : "TextSecondaryBrush"],
            TextDecorations = subtask.IsDone
                ? Windows.UI.Text.TextDecorations.Strikethrough
                : Windows.UI.Text.TextDecorations.None,
        };
        EnableEntryTitleEditing(title, entry);
        SetTitleToolTip(title, entry.FullTitle);
        Grid.SetColumn(title, 2);
        content.Children.Add(title);

        var due = subtask.DueAt;
        var otherDay = due is { } dueValue && selectedDate is { } day && dueValue.Date != day.Date;
        var timeText = due is null
            ? showUndated ? "未定" : string.Empty
            : otherDay
                ? $"→ {due.Value:M/d HH:mm}"
                : selectedDate is null
                    ? due.Value.ToString("M/d HH:mm")
                    : due.Value.ToString("HH:mm");
        if (timeText.Length > 0)
        {
            var time = new TextBlock
            {
                Text = timeText,
                FontSize = Math.Round(10 * scale, 1),
                VerticalAlignment = VerticalAlignment.Center,
                FontStyle = otherDay
                    ? Windows.UI.Text.FontStyle.Italic
                    : Windows.UI.Text.FontStyle.Normal,
                Foreground = (Brush)Application.Current.Resources[
                    entry.IsOverdue ? "OverdueBrush" : "TextMutedBrush"],
            };
            Grid.SetColumn(time, 3);
            content.Children.Add(time);
        }

        row.Children.Add(content);
        return row;
    }

    private async Task ShowItemPreviewAsync(CalendarEntry entry)
    {
        if (_previewOpen)
        {
            return;
        }

        var settings = _settings;
        _previewOpen = true;
        try
        {
            var viewModel = _viewModel;
            if (settings is null || viewModel is null)
            {
                return;
            }

            var scale = GetUiScale();
            var primary = (Brush)Application.Current.Resources["TextPrimaryBrush"];
            var secondary = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            var muted = (Brush)Application.Current.Resources["TextMutedBrush"];
            var overdue = (Brush)Application.Current.Resources["OverdueBrush"];
            var cardFill = (Brush)Application.Current.Resources["ItemCardBrush"];
            var cardStroke = (Brush)Application.Current.Resources["ItemCardStrokeBrush"];
            var tagColor = TagColor(entry.TagIndex);

            Border Card(UIElement child) => new()
            {
                Padding = new Thickness(14, 12, 14, 12),
                Background = cardFill,
                BorderBrush = cardStroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = child,
            };

            TextBlock OptionRow(Panel host, string glyph, string label, string value)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = Math.Round(6 * scale) };
                line.Children.Add(new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = muted,
                });
                var text = new TextBlock
                {
                    Text = value,
                    FontSize = Math.Round(12.5 * scale, 1),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = primary,
                    IsTextSelectionEnabled = true,
                };
                line.Children.Add(text);

                var row = new StackPanel { Spacing = Math.Round(3 * scale) };
                row.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = Math.Round(10.5 * scale * CalendarFontFactor(), 1),
                    Foreground = muted,
                });
                row.Children.Add(line);
                host.Children.Add(row);
                return text;
            }

            var panel = new StackPanel { Spacing = 10, MinWidth = Math.Round(330 * scale) };

            // 主卡片：标签颜色竖条 + 完成勾 + 标题 + 时间/状态，与日程详情同一版式。
            var headerGrid = new Grid { ColumnSpacing = Math.Round(10 * scale) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            headerGrid.Children.Add(new Border
            {
                Width = 4,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = new SolidColorBrush(tagColor),
            });

            var completionBox = new CheckBox
            {
                IsChecked = entry.IsDone,
                Style = (Style)Application.Current.Resources["TodoCompletionCheckBoxStyle"],
                Margin = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(completionBox, "标记完成");
            Grid.SetColumn(completionBox, 1);
            headerGrid.Children.Add(completionBox);

            var headerText = new StackPanel { Spacing = Math.Round(6 * scale) };
            headerText.Children.Add(new TextBlock
            {
                Text = entry.Title,
                FontSize = Math.Round(16 * scale, 1),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Foreground = entry.IsDone ? muted : primary,
                TextDecorations = entry.IsDone
                    ? Windows.UI.Text.TextDecorations.Strikethrough
                    : Windows.UI.Text.TextDecorations.None,
                IsTextSelectionEnabled = true,
            });
            var title = (TextBlock)headerText.Children[0];

            if (entry.Subtask is not null)
            {
                OptionRow(headerText, "\uE73A", "主任务", entry.Parent.Title).Foreground = secondary;
            }

            var due = entry.DueAt;
            var timeValueText = OptionRow(
                headerText,
                "\uE823",
                "时间",
                due is { } dueValue ? dueValue.ToString("yyyy/M/d HH:mm") : "无截止时间");
            timeValueText.Foreground = due is not null && entry.IsOverdue ? overdue : secondary;

            var statusValueText = OptionRow(
                headerText,
                "\uE930",
                "状态",
                entry.IsDone ? "已完成" : entry.IsOverdue ? "已逾期" : "未完成");
            statusValueText.Foreground = entry.IsOverdue ? overdue : secondary;

            Grid.SetColumn(headerText, 2);
            headerGrid.Children.Add(headerText);
            panel.Children.Add(Card(headerGrid));

            // 选项卡片：标签 / 重复 / 重要。
            var options = new StackPanel { Spacing = Math.Round(12 * scale) };
            if (entry.TagIndex >= 0)
            {
                OptionRow(options, "\uE8EC", "标签", settings.GetTagName(entry.TagIndex));
            }

            if (entry.Subtask is null)
            {
                var parent = entry.Parent;
                if (parent.Recurrence != TodoRecurrence.None)
                {
                    OptionRow(options, "\uE895", "重复", parent.RecurrenceText);
                }

                if (parent.IsImportant)
                {
                    OptionRow(options, "\uE734", "标记", "重要");
                }
            }

            if (options.Children.Count > 0)
            {
                panel.Children.Add(Card(options));
            }

            // 备注卡片：子任务详情里先列自己的备注，再列主任务的备注。
            var subtaskNote = entry.Subtask?.Note ?? string.Empty;
            var parentNote = entry.Parent.Note;
            if (!string.IsNullOrWhiteSpace(subtaskNote) || !string.IsNullOrWhiteSpace(parentNote))
            {
                var notes = new StackPanel { Spacing = Math.Round(12 * scale) };
                if (!string.IsNullOrWhiteSpace(subtaskNote))
                {
                    OptionRow(notes, "", "备注", subtaskNote);
                }

                if (!string.IsNullOrWhiteSpace(parentNote))
                {
                    OptionRow(notes, "", entry.Subtask is not null ? "主任务备注" : "备注", parentNote);
                }

                panel.Children.Add(Card(notes));
            }

            // 子任务卡片（仅主任务）。
            TextBlock? subtaskProgressText = null;
            var subtaskRows = new List<(SubtaskItem Subtask, CheckBox Check, TextBlock Title, TextBlock Time)>();
            if (entry.Subtask is null && entry.Parent.Subtasks.Count > 0)
            {
                var subHeader = new Grid { ColumnSpacing = Math.Round(8 * scale) };
                subHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                subHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                subHeader.Children.Add(new TextBlock
                {
                    Text = "子任务",
                    FontSize = Math.Round(10.5 * scale * CalendarFontFactor(), 1),
                    Foreground = muted,
                });
                subtaskProgressText = new TextBlock
                {
                    Text = entry.Parent.SubtaskProgressText,
                    FontSize = Math.Round(10.5 * scale * CalendarFontFactor(), 1),
                    Foreground = muted,
                };
                Grid.SetColumn(subtaskProgressText, 1);
                subHeader.Children.Add(subtaskProgressText);

                var subList = new StackPanel { Spacing = Math.Round(8 * scale) };
                subList.Children.Add(subHeader);
                foreach (var subtask in entry.Parent.Subtasks)
                {
                    var (row, check, subTitle, subTime) = BuildSubtaskPreviewRow(entry.Parent, subtask, () =>
                    {
                        SyncPreviewVisuals();
                        Refresh();
                    });
                    subtaskRows.Add((subtask, check, subTitle, subTime));
                    subList.Children.Add(row);
                }

                panel.Children.Add(Card(subList));
            }

            void SyncPreviewVisuals()
            {
                var isDone = entry.Subtask is { } s ? s.IsDone : entry.Parent.IsDone;
                completionBox.IsChecked = isDone;
                title.Foreground = isDone ? muted : primary;
                title.TextDecorations = isDone
                    ? Windows.UI.Text.TextDecorations.Strikethrough
                    : Windows.UI.Text.TextDecorations.None;

                var isOverdue = entry.Subtask is { } s2 ? s2.IsOverdue : entry.Parent.IsOverdue;
                timeValueText.Foreground = entry.DueAt is not null && isOverdue ? overdue : secondary;
                statusValueText.Text = isDone ? "已完成" : isOverdue ? "已逾期" : "未完成";
                statusValueText.Foreground = isOverdue ? overdue : secondary;

                if (subtaskProgressText is not null)
                {
                    subtaskProgressText.Text = entry.Parent.SubtaskProgressText;
                }

                foreach (var (subtask, subCheck, subTitle, subTime) in subtaskRows)
                {
                    subCheck.IsChecked = subtask.IsDone;
                    subTitle.Foreground = subtask.IsDone ? muted : primary;
                    subTitle.TextDecorations = subtask.IsDone
                        ? Windows.UI.Text.TextDecorations.Strikethrough
                        : Windows.UI.Text.TextDecorations.None;
                    subTime.Foreground = subtask.IsOverdue ? overdue : muted;
                }
            }

            completionBox.Click += (_, _) =>
            {
                var done = completionBox.IsChecked == true;
                if (entry.Subtask is { } subtask)
                {
                    viewModel.SetSubtaskDone(entry.Parent, subtask, done);
                }
                else
                {
                    viewModel.SetDone(entry.Parent, done);
                }

                SyncPreviewVisuals();
                Refresh();
            };

            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = entry.Subtask is null ? "任务详情" : "子任务详情",
                Content = new ScrollViewer
                {
                    Content = panel,
                    MinWidth = Math.Round(350 * scale),
                    MaxHeight = 430,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Padding = new Thickness(0, 0, 8, 0),
                },
                PrimaryButtonText = "编辑",
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Primary,
            };
            dialog.RequestedTheme = Root.RequestedTheme == ElementTheme.Default
                ? Appearance.ToElementTheme((ThemeMode)settings.Current.ThemeMode)
                : Root.RequestedTheme;
            var dark = dialog.RequestedTheme == ElementTheme.Dark;
            ThemePalette.ApplyTextControlPalette(dialog.Resources);
            dialog.Resources["ContentDialogBackground"] = ThemePalette.CreateDialogAcrylicBrush(dark, CurrentTintMode());
            dialog.Resources["ContentDialogBorderBrush"] = Application.Current.Resources["CardStrokeBrush"];
            dialog.Resources["ContentDialogCornerRadius"] = new CornerRadius(12);
            dialog.Resources["ContentDialogSmokeFill"] = new SolidColorBrush(Color.FromArgb(0x33, 0x00, 0x00, 0x00));

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                // 等对话框完全收掉再开编辑窗口，避免和这次点击的收尾抢输入队列。
                DispatcherQueue.TryEnqueue(() => _editRequested?.Invoke(entry.Parent));
            }
        }
        finally
        {
            _previewOpen = false;
        }
    }

    /// <summary>把 RRULE 翻译成一句人话，认不出的组合就退回原串。</summary>
    private static string DescribeRRule(string rrule)
    {
        var rule = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in rrule.Split(';'))
        {
            var eq = part.IndexOf('=');
            if (eq > 0)
            {
                rule[part[..eq].Trim().ToUpperInvariant()] = part[(eq + 1)..].Trim();
            }
        }

        if (!rule.TryGetValue("FREQ", out var freq))
        {
            return rrule;
        }

        var interval = rule.TryGetValue("INTERVAL", out var intervalText) && int.TryParse(intervalText, out var parsed)
            ? Math.Max(1, parsed)
            : 1;

        var head = freq.ToUpperInvariant() switch
        {
            "DAILY" => interval == 1 ? "每天" : $"每 {interval} 天",
            "WEEKLY" => interval == 1 ? "每周" : $"每 {interval} 周",
            "MONTHLY" => interval == 1 ? "每月" : $"每 {interval} 个月",
            "YEARLY" => interval == 1 ? "每年" : $"每 {interval} 年",
            _ => null,
        };
        if (head is null)
        {
            return rrule;
        }

        var parts = new List<string> { head };

        if (rule.TryGetValue("BYDAY", out var byDay) && !string.IsNullOrWhiteSpace(byDay))
        {
            var names = byDay.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(token => token.Trim().ToUpperInvariant() switch
                {
                    "MO" => "周一",
                    "TU" => "周二",
                    "WE" => "周三",
                    "TH" => "周四",
                    "FR" => "周五",
                    "SA" => "周六",
                    "SU" => "周日",
                    _ => null,
                })
                .Where(name => name is not null)
                .ToList();
            if (names.Count > 0)
            {
                parts.Add("（" + string.Join("、", names) + "）");
            }
        }

        if (rule.TryGetValue("BYMONTHDAY", out var byMonthDay) && !string.IsNullOrWhiteSpace(byMonthDay))
        {
            parts.Add("（" + byMonthDay.Replace(",", "、") + " 日）");
        }

        if (rule.TryGetValue("COUNT", out var count))
        {
            parts.Add($"，共 {count} 次");
        }
        else if (rule.TryGetValue("UNTIL", out var until))
        {
            if (IcsCalendar.ParseStamp(until) is { } untilDate)
            {
                parts.Add($"，至 {untilDate:yyyy/M/d}");
            }
        }

        return string.Concat(parts);
    }


    private async Task ShowEventPreviewAsync(CalendarEvent evt)
    {
        if (_previewOpen)
        {
            return;
        }

        var settings = _settings;
        _previewOpen = true;
        try
        {
            if (settings is null)
            {
                return;
            }

            var scale = GetUiScale();
            var primary = (Brush)Application.Current.Resources["TextPrimaryBrush"];
            var secondary = (Brush)Application.Current.Resources["TextSecondaryBrush"];
            var muted = (Brush)Application.Current.Resources["TextMutedBrush"];
            var accent = (Brush)Application.Current.Resources["AccentBrush"];
            var cardFill = (Brush)Application.Current.Resources["ItemCardBrush"];
            var cardStroke = (Brush)Application.Current.Resources["ItemCardStrokeBrush"];
            var color = ParseCalendarColor(evt.Color);

            Border Card(UIElement child, Thickness? padding = null) => new()
            {
                Padding = padding ?? new Thickness(14, 12, 14, 12),
                Background = cardFill,
                BorderBrush = cardStroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Child = child,
            };

            // 一行「图标 + 标签 + 值」，返回值是值文本，便于后续改色/加点击。
            TextBlock OptionRow(Panel host, string glyph, string label, string value)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = Math.Round(6 * scale) };
                line.Children.Add(new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = muted,
                });
                var text = new TextBlock
                {
                    Text = value,
                    FontSize = Math.Round(12.5 * scale, 1),
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = primary,
                    IsTextSelectionEnabled = true,
                };
                line.Children.Add(text);

                var row = new StackPanel { Spacing = Math.Round(3 * scale) };
                row.Children.Add(new TextBlock
                {
                    Text = label,
                    FontSize = Math.Round(10.5 * scale * CalendarFontFactor(), 1),
                    Foreground = muted,
                });
                row.Children.Add(line);
                host.Children.Add(row);
                return text;
            }

            var panel = new StackPanel { Spacing = 10, MinWidth = Math.Round(330 * scale) };

            // 主卡片：颜色条 + 标题 + 时间 + 所属日历。
            var headerGrid = new Grid { ColumnSpacing = Math.Round(10 * scale) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.Children.Add(new Border
            {
                Width = 4,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = new SolidColorBrush(color),
            });

            var headerText = new StackPanel { Spacing = Math.Round(6 * scale) };
            headerText.Children.Add(new TextBlock
            {
                Text = evt.Summary,
                FontSize = Math.Round(16 * scale, 1),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Foreground = primary,
                IsTextSelectionEnabled = true,
            });

            var timeText = evt.IsAllDay
                ? $"{evt.StartAt:yyyy/M/d}（全天）"
                : evt.EndAt is { } end && end.Date == evt.StartAt.Date
                    ? $"{evt.StartAt:yyyy/M/d HH:mm}–{end:HH:mm}"
                    : evt.EndAt is { } endMulti
                        ? $"{evt.StartAt:yyyy/M/d HH:mm} – {endMulti:yyyy/M/d HH:mm}"
                        : $"{evt.StartAt:yyyy/M/d HH:mm}";
            OptionRow(headerText, "\uE823", "时间", timeText).Foreground = secondary;

            var sourceName = _calendarSync?.Repository.GetSources()
                .FirstOrDefault(s => s.Href == evt.CalendarHref)?.DisplayName;
            if (!string.IsNullOrWhiteSpace(sourceName))
            {
                OptionRow(headerText, "\uE787", "日历", sourceName).Foreground = secondary;
            }

            Grid.SetColumn(headerText, 1);
            headerGrid.Children.Add(headerText);
            panel.Children.Add(Card(headerGrid));

            // 选项卡片。
            var options = new StackPanel { Spacing = Math.Round(12 * scale) };
            if (!string.IsNullOrWhiteSpace(evt.RRule))
            {
                OptionRow(options, "\uE895", "重复", DescribeRRule(evt.RRule));
            }

            if (!string.IsNullOrWhiteSpace(evt.Location))
            {
                OptionRow(options, "\uE707", "地点", evt.Location);
            }

            if (evt.Priority > 0)
            {
                OptionRow(options, "\uE7C1", "优先级", evt.Priority switch { <= 4 => "高", 5 => "中", _ => "低" });
            }

            if (!string.IsNullOrEmpty(evt.Status) &&
                !string.Equals(evt.Status, "CONFIRMED", StringComparison.OrdinalIgnoreCase))
            {
                OptionRow(options, "\uE8B7", "状态",
                    string.Equals(evt.Status, "TENTATIVE", StringComparison.OrdinalIgnoreCase) ? "待定" : "已取消");
            }

            if (options.Children.Count > 0)
            {
                panel.Children.Add(Card(options));
            }

            // 详细信息卡片：备注 / 链接。
            var details = new StackPanel { Spacing = Math.Round(12 * scale) };
            if (!string.IsNullOrWhiteSpace(evt.Notes))
            {
                OptionRow(details, "\uE70B", "备注", evt.Notes);
            }

            if (!string.IsNullOrWhiteSpace(evt.Url))
            {
                var linkText = OptionRow(details, "\uE71B", "链接", evt.Url);
                linkText.Foreground = accent;
                var capturedUrl = evt.Url;
                linkText.Tapped += async (_, _) =>
                {
                    try
                    {
                        if (Uri.TryCreate(capturedUrl, UriKind.Absolute, out var uri))
                        {
                            await Windows.System.Launcher.LaunchUriAsync(uri);
                        }
                    }
                    catch
                    {
                        // 打不开链接就忽略
                    }
                };
            }

            if (details.Children.Count > 0)
            {
                panel.Children.Add(Card(details));
            }

            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "日程详情",
                Content = new ScrollViewer
                {
                    Content = panel,
                    MinWidth = Math.Round(350 * scale),
                    MaxHeight = 430,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Padding = new Thickness(0, 0, 8, 0),
                },
                PrimaryButtonText = "编辑",
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Primary,
            };
            dialog.RequestedTheme = Root.RequestedTheme == ElementTheme.Default
                ? Appearance.ToElementTheme((ThemeMode)settings.Current.ThemeMode)
                : Root.RequestedTheme;
            var dark = dialog.RequestedTheme == ElementTheme.Dark;
            ThemePalette.ApplyTextControlPalette(dialog.Resources);
            dialog.Resources["ContentDialogBackground"] = ThemePalette.CreateDialogAcrylicBrush(dark, CurrentTintMode());
            dialog.Resources["ContentDialogBorderBrush"] = Application.Current.Resources["CardStrokeBrush"];
            dialog.Resources["ContentDialogCornerRadius"] = new CornerRadius(12);
            dialog.Resources["ContentDialogSmokeFill"] = new SolidColorBrush(Color.FromArgb(0x33, 0x00, 0x00, 0x00));

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                // 等详情关掉再开编辑窗，避免两个弹层抢焦点。
                DispatcherQueue.TryEnqueue(() => _ = EditEventAsync(evt));
            }
        }
        finally
        {
            _previewOpen = false;
        }
    }

    /// <summary>编辑日程；循环日程先问范围，再决定改这一次还是整个系列。</summary>
    private async Task EditEventAsync(CalendarEvent evt)
    {
        if (_calendarSync is null || _settings is null)
        {
            return;
        }

        var isRecurring = !string.IsNullOrEmpty(evt.RRule) || evt.RecurrenceId is not null;
        var editSeries = false;

        if (isRecurring)
        {
            var scope = await ChooseRecurringScopeAsync(
                "编辑重复日程",
                $"「{evt.Summary}」是重复日程，想改哪一部分？",
                primaryText: "仅这一次",
                secondaryText: "整个系列");
            if (scope is null)
            {
                return;
            }

            editSeries = scope == RecurringScope.Series;
        }

        // 整个系列改为编辑母事件；仅这一次写 RECURRENCE-ID 覆盖实例。
        var target = evt;
        if (editSeries)
        {
            target = _calendarSync.GetSeriesMaster(evt) ?? evt;
        }

        var dialog = new CalendarEventDialog(
            _settings, _calendarSync, target.StartAt.Date, target.CalendarHref, target,
            editSeries ? string.Empty : isRecurring ? "（仅这一次）" : string.Empty,
            allowRepeatEdit: !isRecurring || editSeries,
            lockCalendar: isRecurring && !editSeries);
        dialog.ShowOver(HostAppWindow, topmost: IsHostTopmost?.Invoke() == true);
        if (!await dialog.Result || dialog.Draft is not { } draft)
        {
            return;
        }

        // 换了日历：CalDAV 不能直接移动，走「新集合新建 + 删旧资源」。
        var calendarChanged = dialog.TargetCalendarHref is { } href &&
            !string.Equals(href, target.CalendarHref, StringComparison.OrdinalIgnoreCase);

        try
        {
            if (calendarChanged)
            {
                await _calendarSync.MoveEventToCalendarAsync(target, dialog.TargetCalendarHref!, draft);
            }
            else if (editSeries)
            {
                await _calendarSync.UpdateSeriesAsync(target, draft);
            }
            else if (isRecurring)
            {
                await _calendarSync.UpdateOccurrenceAsync(evt, draft);
            }
            else
            {
                await _calendarSync.UpdateEventAsync(evt, draft);
            }

            LoadCachedEvents();
            Refresh();
        }
        catch (CalDavPendingException pending)
        {
            LoadCachedEvents();
            Refresh();
            UpdateSyncPendingIndicator(pending.Message);
        }
        catch (CalDavException exception)
        {
            await ShowMessageAsync("保存失败", exception.Message);
        }
    }

    private enum RecurringScope
    {
        Occurrence,
        Series,
    }

    /// <summary>循环日程的作用范围选择：主按钮这一次，次按钮整个系列。</summary>
    private async Task<RecurringScope?> ChooseRecurringScopeAsync(
        string title, string message, string primaryText, string secondaryText)
    {
        var dialog = CreateEntryDialog(title, message, primaryText);
        dialog.SecondaryButtonText = secondaryText;
        dialog.DefaultButton = ContentDialogButton.Primary;

        var result = await dialog.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => RecurringScope.Occurrence,
            ContentDialogResult.Secondary => RecurringScope.Series,
            _ => null,
        };
    }

    private async Task DeleteEventAsync(CalendarEvent evt, bool confirm = true)
    {
        if (_calendarSync is null)
        {
            return;
        }

        var isRecurring = !string.IsNullOrEmpty(evt.RRule) || evt.RecurrenceId is not null;
        var deleteSeries = false;

        var confirmSingle = confirm && !isRecurring && _settings?.Current.ConfirmBeforeDelete == true;
        if (confirm && isRecurring)
        {
            var scope = await ChooseRecurringScopeAsync(
                "删除重复日程",
                $"「{evt.Summary}」是重复日程，删除 {evt.StartAt:M 月 d 日} 这一次还是整个系列？",
                primaryText: "仅这一次",
                secondaryText: "整个系列");
            if (scope is null)
            {
                return;
            }

            deleteSeries = scope == RecurringScope.Series;
        }
        else if (confirmSingle)
        {
            var dialog = CreateEntryDialog("删除日程", $"确定删除「{evt.Summary}」吗？", "删除");
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }

        // 本地删除在第一个 await 之前就做完了，所以先刷界面、先弹撤销条；连 iCloud 的
        // 那一下（几秒）扔到后台，不再让删除手感等网络。
        var push = isRecurring && !deleteSeries
            ? _calendarSync.DeleteOccurrenceAsync(evt)
            : _calendarSync.DeleteEventAsync(evt);

        LoadCachedEvents();
        Refresh();

        // 浮窗撤销模式下，单次日程给一次撤销机会。
        if (!isRecurring && !confirmSingle)
        {
            var snapshot = evt;
            ShowCalendarUndo($"已删除「{snapshot.Summary}」", async () =>
            {
                // 撤销得等后台那次删除落地，否则刚重建就被 DELETE 掉。
                await WaitQuietlyAsync(push);
                try
                {
                    await _calendarSync.CreateEventAsync(
                        snapshot.CalendarHref,
                        snapshot.Summary,
                        snapshot.StartAt,
                        snapshot.EndAt ?? snapshot.StartAt.AddMinutes(30),
                        snapshot.IsAllDay,
                        snapshot.Location,
                        snapshot.Notes);
                    LoadCachedEvents();
                    Refresh();
                }
                catch (Exception exception)
                {
                    App.LogException(exception);
                    await ShowMessageAsync("撤销失败", "删除已经同步到服务器，没能恢复这条日程。");
                }
            });
        }

        _ = TrackPushAsync(push);
    }

    /// <summary>等一个后台任务结束，不关心它的结果。</summary>
    private static async Task WaitQuietlyAsync(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
            // 失败已经由 TrackPushAsync 提示过，撤销流程只管往下走。
        }
    }

    /// <summary>后台补删的收尾：失败就点亮同步待办提示，不打断用户。</summary>
    private async Task TrackPushAsync(Task push)
    {
        try
        {
            await push;
        }
        catch (CalDavPendingException pending)
        {
            UpdateSyncPendingIndicator(pending.Message);
        }
        catch (CalDavException exception)
        {
            UpdateSyncPendingIndicator(exception.Message);
        }
        catch (Exception exception)
        {
            App.LogException(exception);
            UpdateSyncPendingIndicator("云端删除未完成，稍后会自动重试。");
        }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        if (_settings is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "知道了",
        };
        dialog.RequestedTheme = Root.RequestedTheme == ElementTheme.Default
            ? Appearance.ToElementTheme((ThemeMode)_settings.Current.ThemeMode)
            : Root.RequestedTheme;
        var dark = dialog.RequestedTheme == ElementTheme.Dark;
        ThemePalette.ApplyTextControlPalette(dialog.Resources);
        dialog.Resources["ContentDialogBackground"] = ThemePalette.CreateDialogAcrylicBrush(dark, CurrentTintMode());
        dialog.Resources["ContentDialogBorderBrush"] = Application.Current.Resources["CardStrokeBrush"];
        dialog.Resources["ContentDialogCornerRadius"] = new CornerRadius(8);
        dialog.Resources["ContentDialogSmokeFill"] = new SolidColorBrush(Color.FromArgb(0x33, 0x00, 0x00, 0x00));
        await dialog.ShowAsync();
    }

    private static TextBlock AddPreviewRow(StackPanel panel, string label, string value, Brush? valueBrush = null)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = (Brush)Application.Current.Resources["TextMutedBrush"],
        });
        var valueText = new TextBlock
        {
            Text = value,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = valueBrush ?? (Brush)Application.Current.Resources["TextPrimaryBrush"],
        };
        Grid.SetColumn(valueText, 1);
        row.Children.Add(valueText);
        panel.Children.Add(row);
        return valueText;
    }

    private (Grid Row, CheckBox Check, TextBlock Title, TextBlock Time) BuildSubtaskPreviewRow(
        TodoItem parent,
        SubtaskItem subtask,
        Action onChanged)
    {
        var primary = (Brush)Application.Current.Resources["TextPrimaryBrush"];
        var muted = (Brush)Application.Current.Resources["TextMutedBrush"];
        var overdue = (Brush)Application.Current.Resources["OverdueBrush"];

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox
        {
            IsChecked = subtask.IsDone,
            Style = (Style)Application.Current.Resources["TodoCompletionCheckBoxStyle"],
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, "子任务完成");
        check.Click += (_, _) =>
        {
            _viewModel?.SetSubtaskDone(parent, subtask, check.IsChecked == true);
            onChanged();
        };
        row.Children.Add(check);

        var title = new TextBlock
        {
            Text = subtask.Title,
            FontSize = 11,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.Clip,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = subtask.IsDone ? muted : primary,
            TextDecorations = subtask.IsDone
                ? Windows.UI.Text.TextDecorations.Strikethrough
                : Windows.UI.Text.TextDecorations.None,
        };
        SetTitleToolTip(
            title,
            string.IsNullOrWhiteSpace(subtask.Note) ? subtask.Title : $"{subtask.Title}\n{subtask.Note}");
        Grid.SetColumn(title, 1);
        row.Children.Add(title);

        var time = new TextBlock
        {
            Text = subtask.DueAt is { } due ? due.ToString("M/d HH:mm") : "无截止",
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = subtask.IsOverdue ? overdue : muted,
        };
        Grid.SetColumn(time, 2);
        row.Children.Add(time);

        return (row, check, title, time);
    }

}


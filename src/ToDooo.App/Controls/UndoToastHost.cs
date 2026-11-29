using System;
using System.Collections.Generic;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ToDooo.Controls;

/// <summary>
/// 窗内「已做某事 + 撤销」提示条。主窗和日历窗各有一处，样式和行为完全一致：
/// 圆环倒计时 + 文案 + 撤销按钮，最多同时挂 3 条，到点自动消失。
/// 这段逻辑原来在两个窗口里各写了一份（约 150 行重复），改一次要改两处。
/// </summary>
public sealed class UndoToastHost
{
    private const int MaxEntries = 3;
    private const int TickMilliseconds = 50;

    private readonly Panel _panel;
    private readonly DispatcherQueue _dispatcher;
    private readonly List<Entry> _entries = new();
    private DispatcherQueueTimer? _timer;

    public UndoToastHost(Panel panel, DispatcherQueue dispatcher)
    {
        _panel = panel;
        _dispatcher = dispatcher;
    }

    /// <summary>最近一条仍然有效的撤销动作；提示过期后自动清空。</summary>
    public Action? LastUndo { get; private set; }

    /// <summary>加一条提示。<paramref name="onUndo"/> 为 null 时只显示文案，不出现撤销按钮。</summary>
    public void Show(string message, Action? onUndo, int seconds = 4)
    {
        var total = Math.Max(1, seconds);

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        ProgressRing? ring = null;
        TextBlock? countdown = null;

        if (onUndo is not null)
        {
            ring = new ProgressRing
            {
                Width = 22,
                Height = 22,
                Foreground = (Brush)Application.Current.Resources["AccentBrush"],
                IsIndeterminate = false,
                Minimum = 0,
                Maximum = 100,
                Value = 100,
            };
            countdown = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources["TextSecondaryBrush"],
                Text = total.ToString(),
            };

            var host = new Grid { Width = 22, Height = 22, VerticalAlignment = VerticalAlignment.Center };
            host.Children.Add(ring);
            host.Children.Add(countdown);
            Grid.SetColumn(host, 0);
            grid.Children.Add(host);
        }

        var text = new TextBlock
        {
            Text = message,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextPrimaryBrush"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(text, onUndo is not null ? 1 : 0);
        grid.Children.Add(text);

        var card = new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["LayerStrokeBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = grid,
        };

        var entry = new Entry
        {
            Card = card,
            Ring = ring,
            Countdown = countdown,
            DeadlineUtc = DateTime.UtcNow.AddSeconds(total),
            TotalSeconds = total,
            OnUndo = onUndo,
        };

        if (onUndo is not null)
        {
            var button = new Button
            {
                Content = "撤销",
                Style = (Style)Application.Current.Resources["LinkButtonStyle"],
            };
            button.Click += (_, _) =>
            {
                Remove(entry);
                onUndo();
            };
            Grid.SetColumn(button, 2);
            grid.Children.Add(button);
        }

        while (_entries.Count >= MaxEntries)
        {
            Remove(_entries[0]);
        }

        _entries.Add(entry);
        _panel.Children.Add(card);

        if (onUndo is not null)
        {
            LastUndo = onUndo;
        }

        StartTimer();
    }

    /// <summary>立刻收起所有提示（动作也随之失效）。</summary>
    public void Hide()
    {
        _timer?.Stop();
        _entries.Clear();
        _panel.Children.Clear();
        LastUndo = null;
    }

    private void Remove(Entry entry)
    {
        _entries.Remove(entry);
        _panel.Children.Remove(entry.Card);

        // 提示过期，对应的动作也过期：别让 Ctrl+Z 去撤销一件早已翻篇的事。
        if (ReferenceEquals(LastUndo, entry.OnUndo))
        {
            LastUndo = null;
        }

        if (_entries.Count == 0)
        {
            _timer?.Stop();
        }
    }

    private void StartTimer()
    {
        if (_timer is null)
        {
            _timer = _dispatcher.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(TickMilliseconds);
            _timer.IsRepeating = true;
            _timer.Tick += OnTick;
        }

        if (!_timer.IsRunning)
        {
            _timer.Start();
        }
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        var now = DateTime.UtcNow;
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            var remaining = (entry.DeadlineUtc - now).TotalSeconds;
            if (remaining <= 0)
            {
                Remove(entry);
                continue;
            }

            if (entry.Ring is not null)
            {
                entry.Ring.Value = Math.Clamp(remaining / entry.TotalSeconds * 100, 0, 100);
            }

            if (entry.Countdown is not null)
            {
                entry.Countdown.Text = Math.Ceiling(remaining).ToString("0");
            }
        }
    }

    private sealed class Entry
    {
        public required Border Card { get; init; }

        public ProgressRing? Ring { get; init; }

        public TextBlock? Countdown { get; init; }

        public required DateTime DeadlineUtc { get; init; }

        public required double TotalSeconds { get; init; }

        public Action? OnUndo { get; init; }
    }
}

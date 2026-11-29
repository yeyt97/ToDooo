using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ToDooo.Helpers;

/// <summary>
/// 支持「一次性整批替换」的集合：内部换掉列表内容，只发一次 Reset 通知。
/// 逐条 Add/Clear 会让列表控件为每一条都走一遍插入与布局，
/// 待办上百条时切筛选、敲搜索字都能感觉到卡顿。
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    private bool _suppress;

    /// <summary>整批替换内容，只通知一次。</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        // 先物化：调用方可能传进来的是正在被我们改动的同一批数据。
        var snapshot = items as IReadOnlyList<T> ?? items.ToList();

        _suppress = true;
        try
        {
            Items.Clear();
            foreach (var item in snapshot)
            {
                Items.Add(item);
            }
        }
        finally
        {
            _suppress = false;
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }

        base.OnCollectionChanged(e);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }

        base.OnPropertyChanged(e);
    }
}

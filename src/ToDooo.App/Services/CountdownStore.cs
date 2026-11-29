using System.IO;
using System.Text.Json;
using ToDooo.Models;

namespace ToDooo.Services;

/// <summary>倒数日本地存储：全部存在 countdowns.json，结构简单、便于备份。</summary>
public sealed class CountdownStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly List<CountdownItem> _items = new();

    public event Action? Changed;

    public CountdownStore()
    {
        _path = Path.Combine(AppPaths.Root, "countdowns.json");
        Load();
    }

    public IReadOnlyList<CountdownItem> Items => _items;

    /// <summary>写盘失败时通知上层；倒数日是独立文件，丢了很难复原，不能静默。</summary>
    public static event Action? SaveFailed;

    public CountdownItem? Find(string id) => _items.FirstOrDefault(i => i.Id == id);

    public CountdownItem Create(string title, DateTime targetDate)
    {
        var item = new CountdownItem
        {
            Title = title.Trim(),
            TargetDate = targetDate.Date,
        };

        // 列表顺序由用户拖动决定，这里只把新条目插到「日期顺序合适」的位置，
        // 不打乱已有条目的相对顺序。
        var insertAt = _items.Count;
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i].TargetDate.Date > item.TargetDate.Date)
            {
                insertAt = i;
                break;
            }
        }

        _items.Insert(insertAt, item);
        Save();
        return item;
    }

    public void Update(string id, string title, DateTime targetDate)
    {
        var item = Find(id);
        if (item is null)
        {
            return;
        }

        item.Title = title.Trim();
        item.TargetDate = targetDate.Date;
        Save();
    }

    /// <summary>拖动排序：把 from 处的条目移动到 to 处。</summary>
    public void Move(int from, int to)
    {
        if (from < 0 || to < 0 || from >= _items.Count || to >= _items.Count || from == to)
        {
            return;
        }

        var item = _items[from];
        _items.RemoveAt(from);
        _items.Insert(to, item);
        Save();
    }

    public void Delete(string id)
    {
        if (_items.RemoveAll(i => i.Id == id) > 0)
        {
            Save();
        }
    }

    /// <summary>撤销删除：把条目按原来的位置放回去（id 不变，动画和引用都还能对上）。</summary>
    public void Restore(CountdownItem item, int index)
    {
        if (_items.Any(i => i.Id == item.Id))
        {
            return;
        }

        _items.Insert(Math.Clamp(index, 0, _items.Count), item);
        Save();
    }

    private void Load()
    {
        // 正式文件坏了还有 .bak 可以退，避免「一坏就全空」。
        var json = AtomicFile.ReadAllTextWithBackup(_path);
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<CountdownItem>>(json, JsonOptions);
            if (list is not null)
            {
                // 文件里的顺序就是用户排好的顺序，原样保留，不再自动排序。
                _items.AddRange(list);
            }
        }
        catch
        {
            // 文件损坏就当空列表，不影响启动
        }
    }

    private void Save()
    {
        AppPaths.Ensure();
        if (!AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_items, JsonOptions)))
        {
            // 写失败也要刷新界面：内存里的改动是真实的，只是还没落盘。
            SaveFailed?.Invoke();
        }

        Changed?.Invoke();
    }
}

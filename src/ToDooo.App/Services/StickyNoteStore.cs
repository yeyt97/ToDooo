using System.IO;
using System.Text.Json;
using ToDooo.Models;

namespace ToDooo.Services;

/// <summary>
/// 便签本地存储：正文存独立 .md 文件，窗口位置/颜色/置顶等元数据存 meta.json，
/// 与 Sticky++ 保持同样的干净文件结构。
/// </summary>
public sealed class StickyNoteStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _notesDir;
    private readonly string _metaPath;
    private readonly List<StickyNote> _notes = new();

    public event Action? NotesChanged;

    /// <summary>正文或元数据没写进去时通知上层：便签正文丢了几乎无法找回，不能装作保存成功。</summary>
    public static event Action? SaveFailed;

    public StickyNoteStore()
    {
        _notesDir = Path.Combine(AppPaths.Root, "notes");
        _metaPath = Path.Combine(_notesDir, "meta.json");
        Load();
    }

    public IReadOnlyList<StickyNote> Notes => _notes;

    public StickyNote? Find(string id) => _notes.FirstOrDefault(n => n.Id == id);

    public StickyNote Create(string color = "yellow")
    {
        Directory.CreateDirectory(_notesDir);
        var note = new StickyNote
        {
            Color = StickyColorTheme.Resolve(color).Key,
            Visible = true,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };
        note.FileName = $"note-{note.Id}.md";

        _notes.Insert(0, note);
        WriteNoteFile(note);
        SaveMeta();
        NotesChanged?.Invoke();
        return note;
    }

    /// <summary>保存正文 + 元数据；返回 false 表示正文没落盘。</summary>
    public bool SaveContent(StickyNote note)
    {
        note.UpdatedAt = DateTimeOffset.Now;
        var saved = WriteNoteFile(note);
        SaveMeta();
        NotesChanged?.Invoke();
        return saved;
    }

    public void SaveMeta(bool notify = true)
    {
        Directory.CreateDirectory(_notesDir);
        if (!AtomicFile.WriteAllText(_metaPath, JsonSerializer.Serialize(_notes, JsonOptions)))
        {
            SaveFailed?.Invoke();
        }

        if (notify)
        {
            NotesChanged?.Invoke();
        }
    }

    public void Delete(string id)
    {
        var note = Find(id);
        if (note is null)
        {
            return;
        }

        _notes.Remove(note);
        try
        {
            var path = Path.Combine(_notesDir, note.FileName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 文件已不存在或被占用时忽略
        }

        SaveMeta();
        NotesChanged?.Invoke();
    }

    private void Load()
    {
        _notes.Clear();

        // meta.json 坏了还有 .bak：退回一份总比「所有便签凭空消失」好。
        var json = AtomicFile.ReadAllTextWithBackup(_metaPath);
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<List<StickyNote>>(json);
            if (loaded is null)
            {
                return;
            }

            foreach (var note in loaded)
            {
                if (string.IsNullOrWhiteSpace(note.FileName))
                {
                    note.FileName = $"note-{note.Id}.md";
                }

                note.Content = AtomicFile.ReadAllTextWithBackup(
                    Path.Combine(_notesDir, note.FileName)) ?? string.Empty;
                _notes.Add(note);
            }

            _notes.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        }
        catch
        {
            // 元数据损坏时退回空列表
        }
    }

    /// <summary>正文写盘；返回 false 表示没写成功（上层会把状态栏改成「保存失败」）。</summary>
    public bool WriteNoteFile(StickyNote note)
    {
        try
        {
            Directory.CreateDirectory(_notesDir);
            var path = Path.Combine(_notesDir, note.FileName);
            if (AtomicFile.WriteAllText(path, note.Content ?? string.Empty))
            {
                return true;
            }
        }
        catch
        {
            // 落到下面的失败回调
        }

        SaveFailed?.Invoke();
        return false;
    }
}

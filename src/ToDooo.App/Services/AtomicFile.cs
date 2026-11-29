using System.IO;
using System.Text;

namespace ToDooo.Services;

/// <summary>
/// 小文件的原子写入：先写同目录的 .tmp，落盘后替换正式文件，成功时留一份 .bak。
/// 断电或进程被杀时，正式文件要么是旧的完整内容，要么是新的完整内容，不会出现半截 JSON。
/// </summary>
public static class AtomicFile
{
    /// <summary>写文本并替换目标；返回 false 表示失败（调用方负责提示用户）。</summary>
    public static bool WriteAllText(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp";
        try
        {
            using (var stream = new FileStream(
                temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                // File.Replace 自带「原子替换 + 备份」，比 Move(overwrite) 少一个中间态。
                File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, path);
            }

            return true;
        }
        catch
        {
            TryDelete(temp);
            return false;
        }
    }

    /// <summary>读文件；正式文件读失败或不存在时退回到 .bak。</summary>
    public static string? ReadAllTextWithBackup(string path)
    {
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }
            }
            catch
            {
                // 换下一个候选
            }
        }

        return null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 清不掉临时文件不影响正确性
        }
    }
}

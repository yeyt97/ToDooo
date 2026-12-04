using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ToDooo.Services;

internal static class FullDataBackup
{
    private const int KeepCount = 30;

    public static string GetDestination(string dataRoot, string? configuredPath)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        if (!string.IsNullOrWhiteSpace(configuredPath) && !Path.IsPathFullyQualified(configuredPath.Trim()))
        {
            throw new IOException("请选择完整的备份目录路径。");
        }

        var destination = Path.GetFullPath(string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine(Path.GetDirectoryName(source) ?? source, Path.GetFileName(source) + "-完整备份")
            : configuredPath.Trim());
        var relative = Path.GetRelativePath(source, destination);
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new IOException("备份目录不能位于原数据目录内，请选择其他文件夹。");
        }

        // 防止目录联接把备份写回原数据目录。
        for (DirectoryInfo? dir = new(destination); dir is not null; dir = dir.Parent)
        {
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("备份路径不能经过符号链接或目录联接。");
            }
        }
        return destination;
    }

    public static DateTime? LastBackupUtc(string dataRoot, string? configuredPath)
    {
        var destination = GetDestination(dataRoot, configuredPath);
        return Directory.Exists(destination)
            ? EnumerateArchives(dataRoot, destination).Select(file => (DateTime?)File.GetLastWriteTimeUtc(file)).Max()
            : null;
    }

    public static string Create(string dataRoot, string? configuredPath)
    {
        var destination = GetDestination(dataRoot, configuredPath);
        Directory.CreateDirectory(destination);
        var id = Guid.NewGuid().ToString("N");
        var target = Path.Combine(destination, $"{ArchivePrefix(dataRoot)}{DateTime.Now:yyyyMMdd-HHmmss}-{id}.zip");
        var pending = target + ".partial";
        var stage = Path.Combine(Path.GetTempPath(), "todooo-backup-" + id);
        Directory.CreateDirectory(stage);
        try
        {
            var database = Path.Combine(stage, "todo.db");
            SnapshotDatabase(Path.Combine(dataRoot, "todo.db"), database);
            using (var zip = ZipFile.Open(pending, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(database, "todo.db");
                foreach (var name in new[] { "settings.json", "settings.json.bak", "countdowns.json", "countdowns.json.bak" })
                {
                    AddFile(zip, Path.Combine(dataRoot, name), name);
                }

                var notes = Path.Combine(dataRoot, "notes");
                if (Directory.Exists(notes))
                {
                    if ((File.GetAttributes(notes) & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new IOException("便签目录是符号链接或目录联接，无法完成备份。");
                    }
                    foreach (var note in Directory.EnumerateFiles(notes))
                    {
                        var name = Path.GetFileName(note);
                        if (name is "meta.json" or "meta.json.bak" ||
                            (name.StartsWith("note-", StringComparison.OrdinalIgnoreCase) &&
                             (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".md.bak", StringComparison.OrdinalIgnoreCase))))
                        {
                            AddFile(zip, note, "notes/" + name);
                        }
                    }
                }
            }

            File.Move(pending, target);
        }
        finally
        {
            TryCleanup(() => File.Delete(pending));
            TryCleanup(() => Directory.Delete(stage, recursive: true));
        }

        TryCleanup(() =>
        {
            foreach (var old in EnumerateArchives(dataRoot, destination)
                .Where(file => !string.Equals(file, target, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc).Skip(KeepCount - 1))
            {
                TryCleanup(() => File.Delete(old));
            }
        });
        return target;
    }

    private static string ArchivePrefix(string dataRoot)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..16];
        return $"ToDooo-{hash}-";
    }

    private static IEnumerable<string> EnumerateArchives(string dataRoot, string destination)
    {
        var prefix = ArchivePrefix(dataRoot);
        return Directory.EnumerateFiles(destination, prefix + "*.zip").Where(file =>
        {
            var suffix = Path.GetFileNameWithoutExtension(file).AsSpan(prefix.Length);
            return suffix.Length == 48 && suffix[15] == '-' &&
                DateTime.TryParseExact(suffix[..15], "yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out _) && Guid.TryParseExact(suffix[16..], "N", out _) &&
                (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0;
        });
    }

    private static void SnapshotDatabase(string sourcePath, string destinationPath)
    {
        static SqliteConnection Connect(string path, SqliteOpenMode mode) => new(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 5,
        }.ToString());

        using var source = Connect(sourcePath, SqliteOpenMode.ReadOnly);
        using var destination = Connect(destinationPath, SqliteOpenMode.ReadWriteCreate);
        source.Open();
        destination.Open();
        source.BackupDatabase(destination);
        using var command = destination.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE";
        command.ExecuteScalar();
        command.CommandText = "PRAGMA quick_check";
        if (!string.Equals(command.ExecuteScalar() as string, "ok", StringComparison.Ordinal))
        {
            throw new IOException("数据库副本未通过完整性检查，未生成备份。");
        }
    }

    private static void AddFile(ZipArchive zip, string path, string name)
    {
        if (!File.Exists(path))
        {
            return;
        }
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"无法备份链接文件：{name}");
        }
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        input.CopyTo(output);
    }

    private static void TryCleanup(Action cleanup)
    {
        try { cleanup(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

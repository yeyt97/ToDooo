using System.IO;
using Microsoft.Data.Sqlite;

namespace ToDooo.Services;

/// <summary>
/// 数据库打不开时的自救：先把坏库改名留证，再建一个干净的库继续跑，
/// 让用户至少能看见界面、能打开数据文件夹把文件拿走，而不是双击图标毫无反应。
/// </summary>
public static class DatabaseRecovery
{
    /// <summary>最近一次自救的结果，供界面提示用。</summary>
    public static string? Report { get; private set; }

    /// <summary>true 表示当前跑在临时库上，数据不会进主库。</summary>
    public static bool UsingTemporaryDatabase { get; private set; }

    public static TodoRepository RecoverOrFallback(Exception cause)
    {
        App.LogException(cause);

        var databasePath = AppPaths.DatabasePath;
        ArchiveBrokenFile(databasePath);

        // 一、坏库已经挪走，原位重建一个空库，正常路径照旧。
        try
        {
            var rebuilt = new TodoRepository(databasePath, AppPaths.BackupDir);
            rebuilt.Initialize();
            Report = "原数据库无法打开，已归档并重建了一个空数据库。";
            return rebuilt;
        }
        catch (Exception exception)
        {
            App.LogException(exception);
        }

        // 二、原位也建不起来（目录权限之类），退到临时库，保证能启动。
        try
        {
            var fallbackDir = Path.Combine(Path.GetTempPath(), "ToDooo-recovery");
            Directory.CreateDirectory(fallbackDir);
            var fallbackPath = Path.Combine(fallbackDir, "todo.db");
            DeleteWalFiles(fallbackPath);

            var fallback = new TodoRepository(fallbackPath, null);
            fallback.Initialize();
            UsingTemporaryDatabase = true;
            Report = "数据库无法打开，已临时启用空数据库；当前改动不会写入原数据。";
            return fallback;
        }
        catch (Exception exception)
        {
            // 连临时库都建不起来基本等于环境坏了，只能让启动失败。
            App.LogException(exception);
            throw;
        }
    }

    /// <summary>把坏库改名留证，避免下次启动又撞同一个文件。</summary>
    private static void ArchiveBrokenFile(string databasePath)
    {
        try
        {
            if (!File.Exists(databasePath))
            {
                return;
            }

            var archive = $"{databasePath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Move(databasePath, archive, overwrite: true);
            DeleteWalFiles(databasePath);
            App.LogException(new InvalidOperationException($"数据库已归档到 {archive}"));
        }
        catch (Exception exception)
        {
            App.LogException(exception);
        }
    }

    private static void DeleteWalFiles(string databasePath)
    {
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            try
            {
                var path = databasePath + suffix;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 删不掉就交给 SQLite 自己处理
            }
        }
    }

    /// <summary>库文件是否存在且能打开（用于启动前的快速体检）。</summary>
    public static bool CanOpen(string databasePath)
    {
        try
        {
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check";
            return Convert.ToString(command.ExecuteScalar())?.Equals("ok", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch
        {
            return false;
        }
    }
}

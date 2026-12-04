using System.IO.Compression;
using Microsoft.Data.Sqlite;
using ToDooo.Services;
using Xunit;

namespace ToDooo.Tests;

public sealed class FullDataBackupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("todooo-backup-test-").FullName;
    private string Source => Path.Combine(_root, "source");
    private string Destination => Path.Combine(_root, "output");

    [Fact]
    public void CapturesCommittedWalAndNoteFilesWithoutCopyingSidecars()
    {
        var notes = Directory.CreateDirectory(Path.Combine(Source, "notes")).FullName;
        File.WriteAllText(Path.Combine(notes, "note-example.md"), "便签正文");
        File.WriteAllText(Path.Combine(notes, "meta.json"), "[]");
        File.WriteAllText(Path.Combine(Source, "settings.json"), "{}");
        File.WriteAllText(Path.Combine(Source, "countdowns.json"), "[]");
        using var live = Open(Path.Combine(Source, "todo.db"));
        using var cmd = live.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE todos(title TEXT); INSERT INTO todos VALUES ('from WAL');";
        cmd.ExecuteNonQuery();
        Assert.True(File.Exists(Path.Combine(Source, "todo.db-wal")));

        var archive = FullDataBackup.Create(Source, Destination);
        Assert.NotNull(FullDataBackup.LastBackupUtc(Source, Destination));
        using var zip = ZipFile.OpenRead(archive);
        Assert.Equal(new[] { "countdowns.json", "notes/meta.json", "notes/note-example.md", "settings.json", "todo.db" },
            zip.Entries.Select(e => e.FullName).OrderBy(name => name, StringComparer.Ordinal));
        using var reader = new StreamReader(zip.GetEntry("notes/note-example.md")!.Open());
        Assert.Equal("便签正文", reader.ReadToEnd());
        var restored = Path.Combine(_root, "restored.db");
        zip.GetEntry("todo.db")!.ExtractToFile(restored);
        using var restoredDb = Open(restored);
        using var query = restoredDb.CreateCommand();
        query.CommandText = "SELECT title FROM todos";
        Assert.Equal("from WAL", query.ExecuteScalar());
    }

    [Fact]
    public void RejectsDestinationInsideSourceAndPreservesExistingArchivesOnFailure()
    {
        Assert.Throws<IOException>(() => FullDataBackup.GetDestination(Source, Path.Combine(Source, "backups")));
        Assert.Throws<IOException>(() => FullDataBackup.GetDestination(Source, Source));
        Assert.Equal(_root, Path.GetDirectoryName(FullDataBackup.GetDestination(Source, null)));
        Directory.CreateDirectory(Destination);
        var existing = Path.Combine(Destination, "unrelated.zip");
        File.WriteAllText(existing, "untouched");
        Assert.Throws<SqliteException>(() => FullDataBackup.Create(Source, Destination));
        Assert.Equal(new[] { existing }, Directory.GetFiles(Destination));
    }

    [Fact]
    public void KeepsThirtyArchivesWithoutDeletingOtherFiles()
    {
        Directory.CreateDirectory(Source);
        using (var live = Open(Path.Combine(Source, "todo.db")))
        using (var cmd = live.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE todos(id INTEGER);";
            cmd.ExecuteNonQuery();
        }
        var first = FullDataBackup.Create(Source, Destination);
        var prefix = Path.GetFileName(first)[..24];
        var unrelated = Path.Combine(Destination, prefix + "manual.zip");
        File.WriteAllText(unrelated, "do not delete");
        for (var i = 0; i < 29; i++)
        {
            var old = Path.Combine(Destination, $"{prefix}20200101-000000-{Guid.NewGuid():N}.zip");
            File.Copy(first, old);
            File.SetLastWriteTimeUtc(old, new DateTime(2020, 1, 1, 0, 0, i, DateTimeKind.Utc));
        }
        var latest = FullDataBackup.Create(Source, Destination);
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(latest));
        Assert.Equal("do not delete", File.ReadAllText(unrelated));
        Assert.Equal(31, Directory.GetFiles(Destination).Length);
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

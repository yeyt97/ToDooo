using System.IO;
using System.Text;
using ToDooo.Services;
using Xunit;

namespace ToDooo.Tests;

public sealed class AtomicFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "todooo-atomic-" + Guid.NewGuid().ToString("N"));

    public AtomicFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // 临时目录清不掉不影响测试结论
        }
    }

    [Fact]
    public void WriteAllText_CreatesFileWithoutLeavingTempBehind()
    {
        var path = Path.Combine(_dir, "countdowns.json");

        Assert.True(AtomicFile.WriteAllText(path, "{\"a\":1}"));

        Assert.Equal("{\"a\":1}", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void WriteAllText_OverwriteKeepsPreviousContentInBackup()
    {
        var path = Path.Combine(_dir, "notes.json");

        Assert.True(AtomicFile.WriteAllText(path, "first"));
        Assert.True(AtomicFile.WriteAllText(path, "second"));

        Assert.Equal("second", File.ReadAllText(path));
        Assert.Equal("first", File.ReadAllText(path + ".bak"));
    }

    [Fact]
    public void ReadAllTextWithBackup_FallsBackWhenMainFileMissing()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path + ".bak", "backup-content", Encoding.UTF8);

        Assert.Equal("backup-content", AtomicFile.ReadAllTextWithBackup(path));
    }

    [Fact]
    public void ReadAllTextWithBackup_PrefersMainFile()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "main");
        File.WriteAllText(path + ".bak", "old");

        Assert.Equal("main", AtomicFile.ReadAllTextWithBackup(path));
    }

    [Fact]
    public void ReadAllTextWithBackup_ReturnsNullWhenNothingExists()
    {
        Assert.Null(AtomicFile.ReadAllTextWithBackup(Path.Combine(_dir, "nope.json")));
    }
}

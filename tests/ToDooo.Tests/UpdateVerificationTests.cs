using System.IO;
using ToDooo.Services;
using Xunit;

namespace ToDooo.Tests;

public sealed class UpdateVerificationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "todooo-update-" + Guid.NewGuid().ToString("N"));

    public UpdateVerificationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // 清理失败不影响结论
        }
    }

    private const string HashA = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string HashB = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    [Fact]
    public void ParseSums_FindsRequestedFileAmongOthers()
    {
        var text = $"{HashA}  ToDooo-1.10.8-setup.exe\n{HashB}  ToDooo-1.10.8-win-x64.zip\n";

        Assert.Equal(HashA, UpdateService.ParseSums(text, "ToDooo-1.10.8-setup.exe"));
        Assert.Equal(HashB, UpdateService.ParseSums(text, "ToDooo-1.10.8-win-x64.zip"));
    }

    [Fact]
    public void ParseSums_HandlesBinaryMarkerAndStarPrefix()
    {
        // sha256sum 的二进制模式会写成「hash *name」，有些工具还会在行首加星号。
        var text = $"{HashA} *ToDooo-1.10.8-win-x64.zip\n";

        Assert.Equal(HashA, UpdateService.ParseSums(text, "ToDooo-1.10.8-win-x64.zip"));
    }

    [Fact]
    public void ParseSums_IgnoresUnknownFileAndBadHash()
    {
        var text = "tooshort  ToDooo-1.10.8-setup.exe\n" +
                   $"{HashA}  something-else.exe\n";

        Assert.Null(UpdateService.ParseSums(text, "ToDooo-1.10.8-setup.exe"));
        Assert.Null(UpdateService.ParseSums(text, "missing.exe"));
        Assert.Null(UpdateService.ParseSums(null, "missing.exe"));
        Assert.Null(UpdateService.ParseSums(string.Empty, "missing.exe"));
    }

    [Fact]
    public void FileNames_MatchReleaseAssetNames()
    {
        Assert.EndsWith("/ToDooo-2.1.0-setup.exe", UpdateService.SetupDownloadUrl("2.1.0")!.ToString());
        Assert.Equal("ToDooo-2.1.0-setup.exe", UpdateService.SetupFileName("2.1.0"));
        Assert.Equal("ToDooo-2.1.0-win-x64.zip", UpdateService.PortableFileName("2.1.0"));
        Assert.EndsWith("/SHA256SUMS.txt", UpdateService.Sha256SumsUrl("2.1.0")!.ToString());
    }

    [Fact]
    public void HasExpectedSignature_AcceptsZipAndExeHeadersOnly()
    {
        var zip = Path.Combine(_dir, "a.zip");
        File.WriteAllBytes(zip, [(byte)'P', (byte)'K', 3, 4]);
        Assert.True(UpdateService.HasExpectedSignature(zip, "a.zip"));

        var exe = Path.Combine(_dir, "a.exe");
        File.WriteAllBytes(exe, [(byte)'M', (byte)'Z', 0x90, 0x00]);
        Assert.True(UpdateService.HasExpectedSignature(exe, "a.exe"));

        // GitHub 出错时下载回来的多半是一段 HTML，不能当安装包执行。
        var html = Path.Combine(_dir, "b.exe");
        File.WriteAllText(html, "<html>rate limited</html>");
        Assert.False(UpdateService.HasExpectedSignature(html, "b.exe"));

        Assert.False(UpdateService.HasExpectedSignature(Path.Combine(_dir, "missing.exe"), "missing.exe"));
    }

    [Fact]
    public async Task ComputeSha256Async_MatchesKnownVector()
    {
        var path = Path.Combine(_dir, "abc.bin");
        await File.WriteAllTextAsync(path, "abc");

        // "abc" 的 SHA-256 是固定值，用来确认算的是文件内容而不是别的。
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            await UpdateService.ComputeSha256Async(path));
    }

    [Fact]
    public async Task VerifyDownloadAsync_RejectsMissingFileWithoutTouchingNetwork()
    {
        // 文件不存在要在请求校验清单之前就返回：断网时也不能卡在这里。
        var (ok, message) = await UpdateService.VerifyDownloadAsync(
            Path.Combine(_dir, "gone.zip"), "1.10.8", "ToDooo-1.10.8-win-x64.zip");

        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(message));
    }
}

using System;
using ToDooo.Services;
using Xunit;

namespace ToDooo.Tests;

/// <summary>
/// 「同步失败了，界面该怎么反应」的判定。分类错了会直接坑到用户：
/// 密码失效被当成网络抖动，就会安静地每 5 分钟重试一次，永远不告诉他去改密码。
/// </summary>
public class CalendarSyncFailureTests
{
    [Fact]
    public void AuthException_IsCredentialsAndNeedsUserAction()
    {
        var issue = CalendarSyncService.ClassifyFailure(
            new CalDavAuthException("Apple ID 或应用专用密码不正确。"));

        Assert.Equal(CalendarSyncIssue.Credentials, issue);
        Assert.True(new CalendarSyncFailure(issue, "x", DateTime.Now).NeedsUserAction);
    }

    [Fact]
    public void BareCalDavException_IsNetwork()
    {
        // CalDavClient 用 StatusCode 0 表示「连不上 / 超时」，这种会自己好，不必打扰用户。
        var issue = CalendarSyncService.ClassifyFailure(
            new CalDavException("连接 iCloud 超时，请检查网络。", 0));

        Assert.Equal(CalendarSyncIssue.Network, issue);
        Assert.False(new CalendarSyncFailure(issue, "x", DateTime.Now).NeedsUserAction);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    public void ServerError_IsServerAndStaysQuiet(int statusCode)
    {
        var issue = CalendarSyncService.ClassifyFailure(
            new CalDavException($"读取日历列表失败（HTTP {statusCode}）。", statusCode));

        Assert.Equal(CalendarSyncIssue.Server, issue);
        Assert.False(new CalendarSyncFailure(issue, "x", DateTime.Now).NeedsUserAction);
    }

    [Fact]
    public void UnknownException_IsTreatedAsServer()
    {
        Assert.Equal(CalendarSyncIssue.Server,
            CalendarSyncService.ClassifyFailure(new InvalidOperationException("boom")));
    }

    [Fact]
    public void AuthException_StillCarriesTheStatusCode()
    {
        // 上层还有地方按 StatusCode 判断（例如个别集合 403 只是只读，不是凭据问题），
        // 换成专门的类型之后这条约定不能丢。
        var exception = new CalDavAuthException("x");

        Assert.Equal(401, exception.StatusCode);
        Assert.IsAssignableFrom<CalDavException>(exception);
    }
}

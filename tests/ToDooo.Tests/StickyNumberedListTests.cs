using ToDooo.Helpers;
using Xunit;

namespace ToDooo.Tests;

public sealed class StickyNumberedListTests
{
    [Theory]
    [InlineData("1. 第一项", "\r2. ")]
    [InlineData("2.第二项", "\r3.")]
    [InlineData("上文\r\n\t009.  内容", "\r\t010.  ")]
    [InlineData("99. 内容", "\r100. ")]
    public void ContinuesAtEndOfNumberedLine(string text, string expected)
    {
        Assert.Equal((text.Length, 0, expected), StickyNumberedList.Enter(text, text.Length));
    }

    [Fact]
    public void ContinuesBeforeExistingNewline()
    {
        Assert.Equal((4, 0, "\r2. "), StickyNumberedList.Enter("1. A\r下一行", 4));
    }

    [Theory]
    [InlineData("1.")]
    [InlineData("  3. ")]
    public void EmptyNumberedLineEndsList(string line)
    {
        var text = "上一行\r" + line;
        Assert.Equal((4, line.Length, string.Empty), StickyNumberedList.Enter(text, text.Length));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("不是列表 2. A", 9)]
    [InlineData("2. AB", 4)]
    [InlineData("2147483647. A", 13)]
    public void LeavesOrdinaryEnterAlone(string text, int caret)
    {
        Assert.Null(StickyNumberedList.Enter(text, caret));
    }
}

using HarnessHub.Application.Validation;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class LiteralNewlineBodyTests
{
    [Theory]
    [InlineData("a\\n\\nb", "a\n\nb")]
    [InlineData("first\\nnext", "first\nnext")]
    [InlineData("line\nalready\\nescaped", "line\nalready\\nescaped")]
    [InlineData("use `\\n` here", "use `\\n` here")]
    [InlineData("use ``a`\\nb`` here\\nnext", "use ``a`\\nb`` here\nnext")]
    [InlineData("```js\\ntext\\n```\\nnext", "```js\\ntext\\n```\nnext")]
    [InlineData("~~~text\\nexample~~~\\nnext", "~~~text\\nexample~~~\nnext")]
    [InlineData("unclosed `literal\\n", "unclosed `literal\\n")]
    [InlineData("C:\\new", "C:\\new")]
    [InlineData("C:\\new\\next", "C:\\new\\next")]
    [InlineData(".\\folder\\new", ".\\folder\\new")]
    [InlineData("/tmp\\new", "/tmp\\new")]
    [InlineData("regex \\d+\\n", "regex \\d+\\n")]
    [InlineData("escaped \\\\n", "escaped \\\\n")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void Repairs_only_unambiguous_non_code_prose(string? input, string? expected) => Assert.Equal(expected, LiteralNewlineBody.Normalize(input));
}

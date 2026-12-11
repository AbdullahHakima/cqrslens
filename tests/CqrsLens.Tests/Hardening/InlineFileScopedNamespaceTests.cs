using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// R6: a file-scoped namespace on the same line as a using directive (<c>using MediatR; namespace App; ...</c>) was
/// missed by text mode, so its types landed in the global namespace while Roslyn put them in <c>App</c>
/// (edge fixture: 8 requests in text mode, 7 in Roslyn mode).
/// </summary>
public sealed class InlineFileScopedNamespaceTests
{
    [Theory]
    [InlineData("using MediatR; namespace App; public record Ping : IRequest;")]
    [InlineData("[assembly: System.CLSCompliant(false)] namespace App; public record Ping : MediatR.IRequest;")]
    [InlineData("using MediatR;\nnamespace App;\npublic record Ping : IRequest;")]
    public void FileScopedNamespaceAfterUsingOnTheSameLine_IsApplied(string code)
    {
        var scan = CSharpScanner.ScanText(code);

        Assert.Equal("App.Ping", Assert.Single(scan.Classes).FullName);
    }

    [Theory]
    [InlineData("// using X; namespace Wrong;\npublic record Ping;")]
    [InlineData("var s = \"a; namespace Wrong;\"; public record Ping;")]
    public void NamespaceTextInCommentsOrStrings_IsIgnored(string code)
    {
        Assert.Equal("Ping", Assert.Single(CSharpScanner.ScanText(code).Classes).FullName);
    }
}

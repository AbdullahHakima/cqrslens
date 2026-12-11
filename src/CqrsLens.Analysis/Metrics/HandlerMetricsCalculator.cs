using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>Measures one type declaration from syntax alone. The counting rules are in docs/design/handler-metrics.md.</summary>
internal static class HandlerMetricsCalculator {
    public static HandlerMetrics Measure(TypeDeclarationSyntax type, IReadOnlySet<string> sourceTypeNames) => Complete(MeasureSyntax(type), sourceTypeNames);

    /// <summary>
    /// Everything <see cref="Measure"/> reads from the declaration alone. Fan-out also needs the scan's type names, so it keeps the
    /// distinct names the type references (minus its own and nested type names) and <see cref="Complete"/> counts the source types
    /// among them. Splitting it this way lets a rescan reuse the syntax half for an unchanged file (docs/design/incremental-rescans.md).
    /// </summary>
    internal sealed record SyntaxMeasure(int CodeLines, int ConstructorDependencies, int Complexity, string? Member, IReadOnlyList<string> ReferencedNames);

    internal static SyntaxMeasure MeasureSyntax(TypeDeclarationSyntax type) {
        var (complexity, member) = MostComplexMember(type);
        return new SyntaxMeasure(CodeLines(type), ConstructorDependencies(type), complexity, member, ReferencedNames(type));
    }

    internal static HandlerMetrics Complete(SyntaxMeasure measure, IReadOnlySet<string> sourceTypeNames) {
        var fanOut = 0;
        foreach (var name in measure.ReferencedNames) if (sourceTypeNames.Contains(name)) fanOut++;
        return new HandlerMetrics(measure.CodeLines, measure.ConstructorDependencies, fanOut, measure.Complexity, measure.Member);
    }

    /// <summary>Lines with at least one token. Trivia (comments, blank lines, directives) never adds a line; a token that spans lines adds each.</summary>
    internal static int CodeLines(SyntaxNode node) {
        // Line lookups go straight to the line table: Location.GetLineSpan allocates per token and dominated the cost on large repos.
        var text = node.SyntaxTree.GetText().Lines;
        var lines = new HashSet<int>();
        foreach (var token in node.DescendantTokens()) {
            if (token.IsKind(SyntaxKind.EndOfFileToken) || token.Span.IsEmpty) continue;
            var first = text.GetLineFromPosition(token.SpanStart).LineNumber;
            var end = text.GetLineFromPosition(token.Span.End).LineNumber;
            for (var line = first; line <= end; line++) lines.Add(line);
        }
        return lines.Count;
    }

    private static int ConstructorDependencies(TypeDeclarationSyntax type) {
        var max = type.ParameterList?.Parameters.Count ?? 0;
        foreach (var ctor in type.Members.OfType<ConstructorDeclarationSyntax>())
            if (!ctor.Modifiers.Any(SyntaxKind.StaticKeyword)) max = Math.Max(max, ctor.ParameterList.Parameters.Count);
        return max;
    }

    /// <summary>Fan-out candidates: distinct simple names used in the type, except the type's own and nested type names.</summary>
    private static string[] ReferencedNames(TypeDeclarationSyntax type) {
        var own = new HashSet<string>(StringComparer.Ordinal) { type.Identifier.Text };
        foreach (var nested in type.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()) own.Add(nested.Identifier.Text);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in type.DescendantNodes().OfType<SimpleNameSyntax>()) {
            var text = name.Identifier.Text;
            if (!own.Contains(text)) used.Add(text);
        }
        return [.. used];
    }

    private static (int Complexity, string? Member) MostComplexMember(TypeDeclarationSyntax type) {
        var best = 0;
        var bestIsConstructor = false;
        string? bestName = null;
        foreach (var member in type.Members) {
            if (member is BaseTypeDeclarationSyntax) continue;
            var name = MemberName(member);
            if (name is null) continue;
            var complexity = CyclomaticComplexity(member);
            var isConstructor = member is ConstructorDeclarationSyntax;
            // On a tie, name a method rather than the constructor: "complexity 1 (Handle)" is what a reader looks for.
            if (complexity > best || (complexity == best && bestIsConstructor && !isConstructor))
                (best, bestName, bestIsConstructor) = (complexity, name, isConstructor);
        }
        return (best, bestName);
    }

    private static string? MemberName(MemberDeclarationSyntax member) => member switch {
        MethodDeclarationSyntax m => m.Identifier.Text,
        ConstructorDeclarationSyntax c => c.Identifier.Text,
        DestructorDeclarationSyntax d => "~" + d.Identifier.Text,
        PropertyDeclarationSyntax p when p.AccessorList is not null || p.ExpressionBody is not null => p.Identifier.Text,
        IndexerDeclarationSyntax => "this[]",
        OperatorDeclarationSyntax o => "operator " + o.OperatorToken.Text,
        ConversionOperatorDeclarationSyntax c => "operator " + c.Type,
        EventDeclarationSyntax e => e.Identifier.Text,
        _ => null,
    };

    /// <summary>1 + one per decision point inside the member, lambdas and local functions included.</summary>
    internal static int CyclomaticComplexity(SyntaxNode member) {
        var complexity = 1;
        foreach (var node in member.DescendantNodes()) {
            complexity += node switch {
                IfStatementSyntax or ForStatementSyntax or ForEachStatementSyntax or ForEachVariableStatementSyntax
                    or WhileStatementSyntax or DoStatementSyntax or CatchClauseSyntax or ConditionalExpressionSyntax => 1,
                CaseSwitchLabelSyntax or CasePatternSwitchLabelSyntax => 1,
                SwitchExpressionArmSyntax arm when arm.Pattern is not DiscardPatternSyntax || arm.WhenClause is not null => 1,
                BinaryExpressionSyntax b when b.IsKind(SyntaxKind.LogicalAndExpression) || b.IsKind(SyntaxKind.LogicalOrExpression)
                    || b.IsKind(SyntaxKind.CoalesceExpression) => 1,
                AssignmentExpressionSyntax a when a.IsKind(SyntaxKind.CoalesceAssignmentExpression) => 1,
                BinaryPatternSyntax => 1,
                _ => 0,
            };
        }
        return complexity;
    }
}

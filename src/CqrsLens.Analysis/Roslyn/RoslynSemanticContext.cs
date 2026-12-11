using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace CqrsLens;

/// <summary>
/// Hands the Roslyn scanner's compilation to the later semantic passes of the same analysis. <see cref="Take"/> removes it, so a
/// cached <see cref="AnalysisResult"/> never keeps a compilation alive.
/// </summary>
internal static class RoslynSemanticContext {
    private static readonly ConditionalWeakTable<AnalysisResult, Compilation> Compilations = new();

    public static void Set(AnalysisResult result, Compilation compilation) => Compilations.AddOrUpdate(result, compilation);

    /// <summary>The compilation without removing it, for a semantic pass that runs before the last consumer takes it.</summary>
    public static Compilation? Peek(AnalysisResult result) => Compilations.TryGetValue(result, out var compilation) ? compilation : null;

    public static Compilation? Take(AnalysisResult result) {
        if (!Compilations.TryGetValue(result, out var compilation)) return null;
        Compilations.Remove(result);
        return compilation;
    }
}

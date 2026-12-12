namespace CqrsLens;

/// <summary>
/// Size and coupling of one handler, measured from its syntax tree (no compilation), so text and Roslyn modes agree.
/// See docs/design/handler-metrics.md for the exact counting rules.
/// </summary>
/// <param name="Lines">Lines of the declaration that hold at least one token.</param>
/// <param name="ConstructorDependencies">Largest parameter count among the instance constructors, primary constructor included.</param>
/// <param name="FanOut">Distinct source-declared types named in the handler, other than the handler and its nested types.</param>
/// <param name="CyclomaticComplexity">Highest McCabe complexity of any member.</param>
/// <param name="MostComplexMember">The member with that complexity; null when the handler has no members.</param>
/// <param name="FrameworkFanOut">Roslyn mode only: distinct referenced types that bind to a type not declared in scanned source (BCL types and contract shims), C# keyword types excluded. A lower bound, because package types without shims do not bind. Null in text mode.</param>
public sealed record HandlerMetrics(int Lines, int ConstructorDependencies, int FanOut, int CyclomaticComplexity, string? MostComplexMember,
    int? FrameworkFanOut = null);

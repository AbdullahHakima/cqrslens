namespace CqrsLens;

/// <summary>A <c>using</c> directive captured from one source file. Text mode uses these to choose between same-named contracts in different namespaces, which is common in modular solutions.</summary>
public sealed record UsingDirective(string Target, string? Alias = null, bool IsStatic = false, bool IsGlobal = false, string? ContainerNamespace = null) {
    /// <summary>
    /// Namespace imports implied by this directive in C# lookup order: a directive written inside
    /// <c>namespace A.B.C</c> is resolved against <c>A.B.C</c>, then <c>A.B</c>, then <c>A</c>, and finally as written
    /// (so <c>using Common.Events;</c> inside <c>Company.Orders.Api</c> can mean <c>Company.Common.Events</c>).
    /// </summary>
    public IEnumerable<string> NamespaceCandidates() {
        if (IsStatic || Alias is not null || Target.Length == 0 || Target.Contains('<')) yield break;
        if (!string.IsNullOrEmpty(ContainerNamespace) && !Target.StartsWith("global::", StringComparison.Ordinal)) {
            var scope = ContainerNamespace;
            while (true) {
                yield return $"{scope}.{Target}";
                var dot = scope.LastIndexOf('.');
                if (dot < 0) break;
                scope = scope[..dot];
            }
        }
        yield return Target.StartsWith("global::", StringComparison.Ordinal) ? Target[8..] : Target;
    }

    /// <summary>Renders this directive as a file-scoped C# <c>using</c> statement.</summary>
    public string ToUsingDeclaration() {
        if (IsStatic)
            return $"using static {Target};";
        if (!string.IsNullOrEmpty(Alias))
            return $"using {Alias} = {Target};";
        return $"using {Target};";
    }
}

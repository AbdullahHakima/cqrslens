namespace CqrsLens;

public enum WorkspaceSolutionRole {
    /// <summary>Part of a unit (a service, library, orchestration or test boundary).</summary>
    Unit,
    /// <summary>Lists exactly the projects of an earlier solution.</summary>
    Duplicate,
    /// <summary>A strict subset of another solution (e.g. <c>Foo.sln</c> beside <c>Foo.All.sln</c>).</summary>
    Subset,
    /// <summary>An umbrella view over two or more solutions with separate hosts (e.g. <c>All.sln</c>).</summary>
    Aggregate,
}

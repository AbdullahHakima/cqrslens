namespace CqrsLens;

/// <summary>An entity class in one EF Core model.</summary>
public sealed class EntityInfo {
    public required string Name { get; init; } public string Namespace { get; set; } = "";
    public List<string> ContainingTypes { get; } = new(); public string? ProjectName { get; set; }
    public SourceLocation? Location { get; set; }
    public string FullName => TypeFullName.Compose(Namespace, ContainingTypes, Name);
    public List<EntityPropertyInfo> Properties { get; } = new();

    /// <summary>Mapped table from <c>[Table]</c> or Fluent <c>ToTable</c> (<c>schema.name</c> when a schema is given), when written as a string literal.</summary>
    public string? Table { get; set; }

    /// <summary>Literal view name from <c>ToView</c>, qualified by its schema when supplied.</summary>
    public string? View { get; set; }

    /// <summary>Whether <c>ToSqlQuery</c> supplies this entity's read mapping. The model omits the SQL itself.</summary>
    public bool HasSqlQuery { get; set; }

    /// <summary><c>"owned"</c> for an owned entity type (<c>OwnsOne</c>/<c>OwnsMany</c>, <c>[Owned]</c>, <c>Owned&lt;T&gt;()</c>), <c>"complex"</c> for a complex type (<c>ComplexProperty</c>, <c>[ComplexType]</c>); <see langword="null"/> for a regular entity.</summary>
    public string? Ownership { get; set; }

    /// <summary>True for <c>[Keyless]</c> or Fluent <c>HasNoKey()</c>.</summary>
    public bool IsKeyless { get; set; }

    /// <summary>Full name of the nearest base class that is itself an entity in the same context (EF inheritance mapping); <see langword="null"/> otherwise.</summary>
    public string? BaseEntity { get; set; }
}

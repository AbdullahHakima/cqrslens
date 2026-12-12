using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CqrsLens;

/// <summary>
/// The EF Core data model for agents (<c>get_data_model</c>): per DbContext, a Mermaid <c>erDiagram</c>
/// plus how each entity maps, or the same entities and relationships as JSON. An entity filter keeps the
/// matching entities and their direct neighbours (relationships and base entity) so the diagram stays small.
/// </summary>
public static class AgentDataModelGenerator {
    internal const int DefaultContextLimit = 10;
    internal const int MaxContextLimit = 50;
    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The contexts and entities a request selects, after filtering, with how many matching contexts the limit left out.</summary>
    internal sealed record Selection(IReadOnlyList<DbContextInfo> Contexts, int Omitted, string? Problem);

    internal static Selection Select(AnalysisResult result, string? dbContext, string? entity, bool containsEntity, int limit) {
        if (result.DbContexts.Count == 0) return new([], 0, "No EF Core DbContext was found in this solution.");
        var contexts = result.DbContexts.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Namespace, StringComparer.Ordinal).ToList();
        if (!string.IsNullOrWhiteSpace(dbContext)) {
            var wanted = dbContext.Trim();
            contexts = contexts.Where(c => string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(c.FullName, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (contexts.Count == 0)
                return new([], 0, $"No DbContext named `{wanted}`. Known DbContexts: " +
                                  string.Join(", ", result.DbContexts.Select(c => c.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) + ".");
        }
        if (!string.IsNullOrWhiteSpace(entity)) {
            var filter = entity.Trim();
            contexts = contexts.Select(c => FilterEntities(c, filter, containsEntity)).OfType<DbContextInfo>().ToList();
            if (contexts.Count == 0) return new([], 0, $"No entity matches `{filter}`" + (string.IsNullOrWhiteSpace(dbContext) ? "." : $" in `{dbContext.Trim()}`."));
        }
        var cap = limit > 0 ? limit : DefaultContextLimit;
        return new(contexts.Take(cap).ToList(), Math.Max(0, contexts.Count - cap), null);
    }

    public static string GenerateText(AnalysisResult result, string? dbContext = null, string? entity = null, bool containsEntity = false, int limit = 0) {
        var selection = Select(result, dbContext, entity, containsEntity, limit);
        var sb = new StringBuilder();
        sb.AppendLine("# CqrsLens Data Model");
        sb.AppendLine();
        if (selection.Problem is not null) {
            sb.AppendLine(selection.Problem);
            return sb.ToString().TrimEnd() + "\n";
        }
        if (!string.IsNullOrWhiteSpace(entity))
            sb.AppendLine($"_Entities matching `{entity.Trim()}` and their direct neighbours._").AppendLine();
        foreach (var context in selection.Contexts) {
            var view = DataModelView.BuildContext(context);
            var project = string.IsNullOrEmpty(context.ProjectName) ? "" : $" ({context.ProjectName})";
            sb.AppendLine($"## {context.Name}{project} — {view.EntityCount} entities, {view.RelationshipCount} relationships");
            sb.AppendLine();
            if (view.EntityCount == 0) {
                sb.AppendLine("No entities discovered for this DbContext.").AppendLine();
                continue;
            }
            sb.AppendLine("```mermaid").AppendLine(DiagramBuilder.ErDiagram(context)).AppendLine("```").AppendLine();
            sb.AppendLine("| Entity | Key | Mapping | Source |");
            sb.AppendLine("| --- | --- | --- | --- |");
            foreach (var e in view.Entities) {
                var location = e.Location is null ? "—" : $"{e.Location.File}:{e.Location.Line}";
                sb.AppendLine($"| {Cell(DataModelView.EntityLabel(view, e))} | {Cell(DataModelView.KeyLabel(e))} | {Cell(DataModelView.MappingLabel(view, e))} | {Cell(location)} |");
            }
            sb.AppendLine();
        }
        if (selection.Omitted > 0)
            sb.AppendLine($"_{selection.Omitted} more DbContext(s) not shown; pass `dbContext` or raise `limit`._");
        return sb.ToString().TrimEnd() + "\n";
    }

    public static JsonObject GenerateJson(AnalysisResult result, string? dbContext = null, string? entity = null, bool containsEntity = false, int limit = 0) {
        var selection = Select(result, dbContext, entity, containsEntity, limit);
        var scoped = new AnalysisResult { RootPath = result.RootPath };
        scoped.DbContexts.AddRange(selection.Contexts);
        var document = JsonReportGenerator.CreateDocument(scoped);
        var node = new JsonObject {
            ["dbContexts"] = JsonSerializer.SerializeToNode(document.DbContexts, JsonOptions),
            ["omittedDbContexts"] = selection.Omitted,
        };
        if (selection.Problem is not null) node["message"] = selection.Problem;
        return node;
    }

    private static DbContextInfo? FilterEntities(DbContextInfo context, string filter, bool contains) {
        bool Matches(EntityInfo e) => contains
            ? e.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            : string.Equals(e.Name, filter, StringComparison.OrdinalIgnoreCase) || string.Equals(e.FullName, filter, StringComparison.OrdinalIgnoreCase);
        var matched = context.Entities.Where(Matches).Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        if (matched.Count == 0) return null;
        var kept = new HashSet<string>(matched, StringComparer.Ordinal);
        foreach (var r in context.Relationships) {
            if (matched.Contains(r.PrincipalEntity)) kept.Add(r.DependentEntity);
            if (matched.Contains(r.DependentEntity)) kept.Add(r.PrincipalEntity);
        }
        foreach (var e in context.Entities) {
            if (matched.Contains(e.FullName) && e.BaseEntity is not null) kept.Add(e.BaseEntity);
            if (e.BaseEntity is not null && matched.Contains(e.BaseEntity)) kept.Add(e.FullName);
        }
        var copy = new DbContextInfo { Name = context.Name, Namespace = context.Namespace, ProjectName = context.ProjectName, Location = context.Location };
        copy.ContainingTypes.AddRange(context.ContainingTypes);
        copy.Entities.AddRange(context.Entities.Where(e => kept.Contains(e.FullName)));
        copy.DbSets.AddRange(context.DbSets.Where(s => s.EntityFullName is null || kept.Contains(s.EntityFullName)));
        copy.Relationships.AddRange(context.Relationships.Where(r => kept.Contains(r.PrincipalEntity) && kept.Contains(r.DependentEntity)));
        return copy;
    }

    private static string Cell(string value) => value.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
}

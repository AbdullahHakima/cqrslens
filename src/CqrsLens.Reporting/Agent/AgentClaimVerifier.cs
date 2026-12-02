using System.Runtime.CompilerServices;
using System.Text;

namespace CqrsLens;

/// <summary>Verifies structured design claims against the scan model and fails closed. Caches per-<see cref="AnalysisResult"/> shape and lookup indices weakly with count-stamp validation.</summary>
internal static class AgentClaimVerifier {
    private static readonly ConditionalWeakTable<AnalysisResult, ClaimModelIndex> IndexCache = new();

    internal enum ClaimSubjectKind { Project, Request, Handler, Notification, NotificationHandler, Validator, Behavior, DbContext, Entity, Entrypoint }

    internal sealed record ClaimRelation(string Id, string Display, bool IsAbsence, bool ObjectRequired, IReadOnlyList<ClaimSubjectKind> SubjectKinds);

    internal sealed record ClaimCheck(ClaimVerdict Verdict, string Subject, string Relation,
        string? Object, string Basis, IReadOnlyList<string> Evidence, string? Reason, string? Detail);

    private sealed record Shape(string Kind, string Name, string FullName, string? ProjectName, SourceLocation? Location);
    private enum Match { Found, Ambiguous, Absent }
    private static readonly ClaimRelation[] Relations = [
        Rel("has handler", false, false, [ClaimSubjectKind.Request]), Rel("has no handler", true, false, [ClaimSubjectKind.Request]),
        Rel("has validator", false, false, [ClaimSubjectKind.Request]), Rel("has no validator", true, false, [ClaimSubjectKind.Request]),
        Rel("publishes", false, true, [ClaimSubjectKind.Request, ClaimSubjectKind.Handler, ClaimSubjectKind.NotificationHandler, ClaimSubjectKind.Entrypoint]),
        Rel("does not publish", true, true, [ClaimSubjectKind.Request, ClaimSubjectKind.Handler, ClaimSubjectKind.NotificationHandler, ClaimSubjectKind.Entrypoint]),
        Rel("handled notification", false, true, [ClaimSubjectKind.NotificationHandler]),
        Rel("does not handle notification", true, true, [ClaimSubjectKind.NotificationHandler]),
        Rel("uses DbContext", false, true, [ClaimSubjectKind.Handler, ClaimSubjectKind.Request, ClaimSubjectKind.Entrypoint]),
        Rel("does not use DbContext", true, true, [ClaimSubjectKind.Handler, ClaimSubjectKind.Request, ClaimSubjectKind.Entrypoint]),
        Rel("uses data store", false, true, [ClaimSubjectKind.Entrypoint, ClaimSubjectKind.Handler, ClaimSubjectKind.Request, ClaimSubjectKind.Project]),
        Rel("does not use data store", true, true, [ClaimSubjectKind.Entrypoint, ClaimSubjectKind.Handler, ClaimSubjectKind.Request, ClaimSubjectKind.Project]),
        Rel("depends on", false, true, [ClaimSubjectKind.Handler, ClaimSubjectKind.NotificationHandler]),
        Rel("does not depend on", true, true, [ClaimSubjectKind.Handler, ClaimSubjectKind.NotificationHandler]),
        Rel("belongs to layer", false, true, AllShapeKinds()), Rel("does not belong to layer", true, true, AllShapeKinds()),
        Rel("dispatched by", false, true, [ClaimSubjectKind.Request, ClaimSubjectKind.Notification]),
        Rel("not dispatched by", true, true, [ClaimSubjectKind.Request, ClaimSubjectKind.Notification]),
        Rel("calls service", false, true, [ClaimSubjectKind.Request, ClaimSubjectKind.Handler, ClaimSubjectKind.NotificationHandler, ClaimSubjectKind.Entrypoint]),
        Rel("does not call service", true, true, [ClaimSubjectKind.Request, ClaimSubjectKind.Handler, ClaimSubjectKind.NotificationHandler, ClaimSubjectKind.Entrypoint]),
        Rel("references project", false, true, [ClaimSubjectKind.Project]), Rel("does not reference project", true, true, [ClaimSubjectKind.Project]),
        Rel("communicates with", false, true, [ClaimSubjectKind.Project]), Rel("does not communicate with", true, true, [ClaimSubjectKind.Project]),
        Rel("touches entity", false, true, [ClaimSubjectKind.Handler, ClaimSubjectKind.Request, ClaimSubjectKind.Entrypoint]),
        Rel("does not touch entity", true, true, [ClaimSubjectKind.Handler, ClaimSubjectKind.Request, ClaimSubjectKind.Entrypoint]),
        Rel("has test reference", false, false, [ClaimSubjectKind.Request, ClaimSubjectKind.Handler, ClaimSubjectKind.Validator]),
        Rel("has no test reference", true, false, [ClaimSubjectKind.Request, ClaimSubjectKind.Handler, ClaimSubjectKind.Validator]),];
    private static readonly Dictionary<string, ClaimRelation> ByCanonical = Relations.ToDictionary(r => r.Id, StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Aliases = BuildAliases();
    private static readonly string KnownRelations = string.Join(", ", Relations.Select(r => $"`{r.Id}`"));
    private static ClaimRelation Rel(string id, bool isAbsence, bool objectRequired, ClaimSubjectKind[] kinds) => new(id, id, isAbsence, objectRequired, kinds);
    private static ClaimSubjectKind[] AllShapeKinds() => [
        ClaimSubjectKind.Project, ClaimSubjectKind.Request, ClaimSubjectKind.Handler, ClaimSubjectKind.Notification, ClaimSubjectKind.NotificationHandler,
        ClaimSubjectKind.Validator, ClaimSubjectKind.Behavior, ClaimSubjectKind.DbContext, ClaimSubjectKind.Entity, ClaimSubjectKind.Entrypoint,];
    private static Dictionary<string, string> BuildAliases() {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        (string Id, string[] Keys)[] groups = [
            ("has handler", ["has handler", "has a handler", "handled by", "is handled by"]),
            ("has no handler", ["has no handler", "has no handlers", "no handler", "not handled by", "is not handled by", "does not have a handler", "does not have handler"]),
            ("has validator", ["has validator", "has a validator", "validated by", "is validated by"]),
            ("has no validator", ["has no validator", "has no validators", "no validator", "not validated by", "is not validated by", "does not have a validator"]),
            ("publishes", ["publishes", "publish", "publishes notification", "publishes a notification"]),
            ("does not publish", ["does not publish", "publishes no", "publishes no notification", "does not publish notification"]),
            ("handled notification", ["handled notification", "handles notification", "handles", "handle notification"]),
            ("does not handle notification", ["does not handle notification", "does not handle", "handles no notification"]),
            ("uses DbContext", ["uses dbcontext", "uses db context", "uses efcore dbcontext"]),
            ("does not use DbContext", ["does not use dbcontext", "does not use db context", "uses no dbcontext"]),
            ("uses data store", ["uses data store", "uses datastore", "accesses data store", "accesses store", "uses store"]),
            ("does not use data store", ["does not use data store", "does not use datastore", "does not access data store", "does not access store", "uses no data store"]),
            ("depends on", ["depends on", "depends upon", "has dependency"]),
            ("does not depend on", ["does not depend on", "does not depend upon", "does not have dependency"]),
            ("belongs to layer", ["belongs to layer", "belongs to", "is in layer", "in layer"]),
            ("does not belong to layer", ["does not belong to layer", "does not belong to", "is not in layer", "not in layer"]),
            ("dispatched by", ["dispatched by", "is dispatched by", "sent by", "is sent by"]),
            ("not dispatched by", ["not dispatched by", "is not dispatched by", "not sent by", "is not sent by"]),
            ("calls service", ["calls service", "call service", "calls", "invokes", "invokes service"]),
            ("does not call service", ["does not call service", "does not call", "calls no service", "does not invoke", "does not invoke service"]),
            ("references project", ["references project", "reference project", "project references", "references"]),
            ("does not reference project", ["does not reference project", "does not reference", "references no project", "project does not reference"]),
            ("communicates with", ["communicates with", "communicate with", "integrates with", "integrate with"]),
            ("does not communicate with", ["does not communicate with", "does not integrate with", "communicates with no", "integrates with no"]),
            ("touches entity", ["touches entity", "touch entity", "touches", "reads or writes entity", "uses entity"]),
            ("does not touch entity", ["does not touch entity", "does not touch", "touches no entity", "does not read or write entity", "does not use entity"]),
            ("has test reference", ["has test reference", "has test references", "has a test reference", "referenced by tests", "is referenced by tests", "has tests", "has test"]),
            ("has no test reference", ["has no test reference", "has no test references", "no test reference", "not referenced by tests", "is not referenced by tests", "has no tests", "has no test", "does not have tests", "does not have test reference"]),
        ];
        foreach (var (id, keys) in groups)
            foreach (var k in keys) map[k] = id;
        return map;
    }
    private static bool TryResolveRelation(string? relation, out ClaimRelation spec) {
        spec = null!;
        if (string.IsNullOrWhiteSpace(relation)) return false;
        var norm = string.Join(' ', relation.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        return Aliases.TryGetValue(norm, out var canonical) && ByCanonical.TryGetValue(canonical, out spec!);
    }
    internal static ClaimCheck Verify(AnalysisResult result, string? subject, string? relation, string? claimObject) {
        ArgumentNullException.ThrowIfNull(result);
        var subjectText = (subject ?? "").Trim();
        var relationText = (relation ?? "").Trim();
        var objectText = string.IsNullOrWhiteSpace(claimObject) ? null : claimObject.Trim();
        if (subjectText.Length == 0) return NotDeterminable(subjectText, relationText, objectText, "invalid claim", "subject is required.");
        if (relationText.Length == 0) return NotDeterminable(subjectText, relationText, objectText, "invalid claim", "relation is required.");
        if (!TryResolveRelation(relationText, out var spec)) {
            return NotDeterminable(subjectText, relationText, objectText, "outside the scan model",
                $"relation \"{relationText}\" is not in the verify_claim vocabulary, so the scan model cannot prove or refute it. " + $"Known relations: {KnownRelations}.");
        }
        if (spec.ObjectRequired && objectText is null)
            return NotDeterminable(subjectText, relationText, objectText, "invalid claim", $"relation \"{spec.Display}\" requires an object.");
        var idx = ClaimModelIndex.Get(result);
        return spec.Id switch {
            "has handler" or "has no handler" => VerifyRequestMemberLink(true, idx, spec, subjectText, objectText),
            "has validator" or "has no validator" => VerifyRequestMemberLink(false, idx, spec, subjectText, objectText),
            "publishes" or "does not publish" => VerifyPublishes(idx, spec, subjectText, objectText),
            "handled notification" or "does not handle notification" => VerifyHandlesNotification(idx, spec, subjectText, objectText),
            "uses DbContext" or "does not use DbContext" => VerifyUsesDbContext(idx, spec, subjectText, objectText),
            "uses data store" or "does not use data store" => VerifyUsesDataStore(idx, spec, subjectText, objectText),
            "depends on" or "does not depend on" => VerifyDependsOn(idx, spec, subjectText, objectText),
            "belongs to layer" or "does not belong to layer" => VerifyLayer(idx, spec, subjectText, objectText),
            "dispatched by" or "not dispatched by" => VerifyDispatchedBy(idx, spec, subjectText, objectText),
            "calls service" or "does not call service" => VerifyCallsService(idx, spec, subjectText, objectText),
            "references project" or "does not reference project" => VerifyReferencesProject(idx, spec, subjectText, objectText),
            "communicates with" or "does not communicate with" => VerifyCommunicatesWith(idx, spec, subjectText, objectText),
            "touches entity" or "does not touch entity" => VerifyTouchesEntity(idx, spec, subjectText, objectText),
            "has test reference" or "has no test reference" => VerifyHasTestReference(idx, spec, subjectText, objectText),
            _ => NotDeterminable(subjectText, relationText, objectText, "outside the scan model", $"relation \"{relationText}\" is not in the verify_claim vocabulary."),
        };
    }
    private static ClaimCheck VerifyRequestMemberLink(bool isHandler, ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var noun = isHandler ? "handler" : "validator";
        var (outcome, requestShape) = idx.ResolveShape(subject, "request");
        if (outcome != Match.Found || requestShape is null) return SubjectNotResolved(idx, subject, spec, claimed, "request");
        var (reqOutcome, request) = idx.ResolveRequest(subject);
        if (reqOutcome != Match.Found || request is null) return SubjectNotResolved(idx, subject, spec, claimed, "request");
        var linked = isHandler ? request.Handlers : request.Validators;
        var list = FormatList(linked);
        if (claimed is null) {
            if (linked.Count > 0) {
                return Decide(spec, subject, claimed, true, $"the scan model links {noun}(s) to the request",
                    $"request `{request.Name}`{Loc(request.Location)} lists {noun}s: {list}");
            }
            if (Guard(idx, requestShape, subject, spec, claimed, $"{noun} link", true) is { } noArgGuard) return noArgGuard;
            return Decide(spec, subject, claimed, false,
                spec.IsAbsence ? $"no {noun} is linked to the request in the scan model" : $"the scan model links no {noun} to the request",
                $"request `{request.Name}`{Loc(request.Location)} lists no {noun}s");
        }
        var matches = linked.Where(m => NamesMatch(m, claimed)).ToList();
        var (objOutcome, objectShape) = idx.ResolveShape(claimed, noun);
        if (objOutcome == Match.Ambiguous && matches.Count == 0) return AmbiguousObject(subject, spec, claimed, noun);
        if (matches.Count > 0) {
            return Decide(spec, subject, claimed, true, spec.IsAbsence
                    ? $"the scan model links the named {noun} to the request" : $"{noun} is linked to the request in the scan model",
                $"request `{request.Name}`{Loc(request.Location)} lists {noun} `{matches[0]}`", !spec.IsAbsence && objectShape is not null
                    ? (isHandler ? $"{noun} `{objectShape.Name}`{Loc(objectShape.Location)}" : $"{noun} `{objectShape.Name}`{Loc(objectShape.Location)} validates the request")
                    : "");
        }
        if (Guard(idx, requestShape, subject, spec, claimed, $"{noun} link", true) is { } guard) return guard;
        if (spec.IsAbsence)
            return Supported(subject, spec, claimed, $"the named {noun} is not linked to the request", $"request `{request.Name}`{Loc(request.Location)} lists {noun}s: {list}");
        var missingBasis = objectShape is null ? $"no {noun} by that name is present anywhere in the scanned model"
            : isHandler ? "the named handler is not linked to this request in the scan model"
                : "the named validator is linked to a different request (or none) in the scan model";
        return NotSupported(subject, spec, claimed, missingBasis, $"request `{request.Name}`{Loc(request.Location)} lists {noun}s: {list}",
            objectShape is null ? $"no {noun} named `{claimed}` is present in the scanned model" : $"{noun} `{objectShape.Name}`{Loc(objectShape.Location)} is not among them");
    }
    private static ClaimCheck VerifyPublishes(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveShape(subject, "request", "handler", "notification handler");
        if (outcome == Match.Absent) {
            var (epOut, ep) = ResolveEntrypoint(idx.Result, subject);
            if (epOut == Match.Found && ep is not null) return VerifyEntrypointPublishes(idx, spec, subject, claimed, ep);
            if (epOut == Match.Ambiguous) return AmbiguousEntrypointSubject(subject, spec, claimed);
        }
        if (outcome != Match.Found || shape is null)
            return SubjectNotResolved(idx, subject, spec, claimed, "request, handler, notification handler or entrypoint");
        var published = PublishedNotifications(idx, shape);
        var list = FormatList(published);
        var objectShape = claimed is null ? null : idx.FindShape(claimed, "notification");
        var matches = claimed is null ? [] : published.Where(n => NamesMatch(n, claimed)).ToList();
        if (matches.Count > 0) {
            return Decide(spec, subject, claimed, true,
                spec.IsAbsence ? "the scan model records the notification as published" : "the scan model records the published notification",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} publishes notification `{matches[0]}`",
                !spec.IsAbsence && objectShape is not null ? $"notification `{objectShape.Name}`{Loc(objectShape.Location)}" : "");
        }
        if (Guard(idx, shape, subject, spec, claimed, "published notification", true) is { } guard) return guard;
        if (spec.IsAbsence) {
            if (idx.ProdUnresolvedCount > 0)
                return UnresolvedDispatch(subject, spec, claimed, idx.ProdUnresolvedCount, "non-publication", $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} publishes: {list}");
            return Supported(subject, spec, claimed, "the scan model does not record that notification as published", $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} publishes: {list}");
        }
        return NotSupported(subject, spec, claimed,
            objectShape is null ? "no notification by that name is present anywhere in the scanned model" : "the named notification is not published by this shape in the scan model",
            $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} publishes: {list}",
            objectShape is null ? $"no notification named `{claimed}` is present in the scanned model" : $"notification `{objectShape.Name}`{Loc(objectShape.Location)} is not among them");
    }
    private static ClaimCheck VerifyHandlesNotification(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveShape(subject, "notification handler");
        if (outcome != Match.Found || shape is null) return SubjectNotResolved(idx, subject, spec, claimed, "notification handler");
        var (nhOut, handler) = idx.ResolveNotificationHandler(subject);
        if (nhOut != Match.Found || handler is null) return SubjectNotResolved(idx, subject, spec, claimed, "notification handler");
        var handled = handler.NotificationName ?? "";
        var matches = claimed is not null && NamesMatch(handled, claimed);
        var objectShape = claimed is null ? null : idx.FindShape(claimed, "notification");
        if (matches) {
            return Decide(spec, subject, claimed, true,
                spec.IsAbsence ? "the scan model links the handler to the named notification" : "the scan model links the handler to the notification",
                spec.IsAbsence ? $"notification handler `{handler.Name}`{Loc(handler.Location)} handles `{claimed}`" : $"notification handler `{handler.Name}`{Loc(handler.Location)} handles `{handled}`",
                !spec.IsAbsence && objectShape is not null ? $"notification `{objectShape.Name}`{Loc(objectShape.Location)}" : "");
        }
        if (Guard(idx, shape, subject, spec, claimed, "handled notification", true) is { } guard) return guard;
        if (spec.IsAbsence)
            return Supported(subject, spec, claimed, "the handler is not linked to the named notification", $"notification handler `{handler.Name}`{Loc(handler.Location)} handles `{handled}`");
        return NotSupported(subject, spec, claimed,
            objectShape is null ? "no notification by that name is present anywhere in the scanned model" : "the handler handles a different notification in the scan model",
            $"notification handler `{handler.Name}`{Loc(handler.Location)} handles `{handled}` (not `{claimed}`)");
    }
    private static ClaimCheck VerifyUsesDbContext(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveShape(subject, "handler", "request");
        if (outcome == Match.Absent) {
            var (epOut, ep) = ResolveEntrypoint(idx.Result, subject);
            if (epOut == Match.Found && ep is not null) return VerifyEntrypointUsesDbContext(idx, spec, subject, claimed, ep);
            if (epOut == Match.Ambiguous) return AmbiguousEntrypointSubject(subject, spec, claimed);
        }
        if (outcome != Match.Found || shape is null) return SubjectNotResolved(idx, subject, spec, claimed, "handler, request or entrypoint");
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var (ctxOutcome, contextShape) = idx.ResolveShape(claimed, "DbContext");
        if (ctxOutcome == Match.Ambiguous) return AmbiguousObject(subject, spec, claimed, "DbContext");
        if (ctxOutcome != Match.Found || contextShape is null) {
            if (Guard(idx, shape, subject, spec, claimed, "DbContext use", true) is { } g) return g;
            return NotSupported(subject, spec, claimed, "no DbContext by that name is present in the scanned model",
                $"no DbContext named `{claimed}` is present in the scanned model ({idx.Result.DbContexts.Count} DbContext(s) inventoried)");
        }
        var owners = Owners(idx, shape);
        var usesDirect = owners.Any(h => HandlerUsesContext(idx, h, contextShape));
        var resolvedHops = owners.SelectMany(h => idx.FindResolvedDbEdges(h.FullName)).Distinct().Where(e => NamesMatch(e.To, contextShape.FullName)).ToList();
        var uses = usesDirect || resolvedHops.Count > 0;
        var ownerNames = owners.Count == 0 ? "none resolved" : string.Join(", ", owners.Take(AgentReportGenerator.MaxListItems).Select(h => $"`{h.Name}`"));
        var edgeCount = idx.HandlerToDbContextEdgeCount;
        var modelNote = $"the scan model holds {edgeCount} direct handler→DbContext edge(s) and {idx.Result.ResolvedEdges.Count} DI-resolved edge(s); unresolved interface/repository hops stop fail-closed, so absence is not proof of non-use.";
        if (!spec.IsAbsence) {
            if (usesDirect)
                return Supported(subject, spec, claimed, "the scan model records direct DbContext use",
                    $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} owner handler(s): {ownerNames}",
                    $"DbContext `{contextShape.Name}`{Loc(contextShape.Location)} is named by a handler dependency or flow edge");
            if (resolvedHops.Count > 0) {
                var hops = string.Join("; ", resolvedHops.Take(AgentReportGenerator.MaxListItems).Select(e =>
                    $"`{e.From}` -> `{e.To}` via `{(e.ViaChain is { Count: > 1 } ? string.Join(" -> ", e.ViaChain) : e.Via)}`{Loc(e.Location)}"));
                return Supported(subject, spec, claimed, "the scan model records DI-resolved DbContext use",
                    $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} owner handler(s): {ownerNames}",
                    $"DI hop chain to `{contextShape.Name}`{Loc(contextShape.Location)}: {hops}");
            }
            if (Guard(idx, shape, subject, spec, claimed, "DbContext use", true) is { } gf) return gf;
            return NotDeterminable(subject, spec.Display, claimed, "outside the scan model",
                $"{modelNote} No direct or DI-resolved DbContext edge to `{claimed}` was recorded for {ownerNames}.",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}", $"DbContext `{contextShape.Name}`{Loc(contextShape.Location)}");
        }
        if (uses)
            return NotSupported(subject, spec, claimed, "the scan model records DbContext use",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} owner handler(s): {ownerNames}",
                $"DbContext `{contextShape.Name}`{Loc(contextShape.Location)} is reached by {ownerNames}");
        if (Guard(idx, shape, subject, spec, claimed, "DbContext use", true) is { } ag) return ag;
        if (idx.Result.DbContexts.Count == 0)
            return Supported(subject, spec, claimed, "the scan model holds no DbContexts at all", "this scan inventories 0 DbContexts");
        return NotDeterminable(subject, spec.Display, claimed, "outside the scan model", modelNote,
            $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}", $"DbContext `{contextShape.Name}`{Loc(contextShape.Location)}");
    }
    private static ClaimCheck VerifyDependsOn(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveShape(subject, "handler", "notification handler");
        if (outcome != Match.Found || shape is null) return SubjectNotResolved(idx, subject, spec, claimed, "handler or notification handler");
        var deps = Dependencies(idx, shape);
        var list = FormatList(deps);
        var matches = claimed is not null && deps.Any(d => NamesMatch(d, claimed));
        if (matches) {
            return Decide(spec, subject, claimed, true, "the scan model records the dependency",
                spec.IsAbsence ? $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} dependencies include `{claimed}`" : $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} dependencies: {list}");
        }
        if (Guard(idx, shape, subject, spec, claimed, "dependency", true) is { } guard) return guard;
        return Decide(spec, subject, claimed, false, "the dependency is not in the model's dependency set",
            spec.IsAbsence ? $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} dependencies: {list}" : $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} dependencies: {list} (no `{claimed}`)");
    }
    private static ClaimCheck VerifyLayer(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveShape(subject, "project", "request", "handler", "notification handler", "validator", "behavior", "DbContext", "entity", "notification");
        if (outcome == Match.Absent) {
            var (epOut, ep) = ResolveEntrypoint(idx.Result, subject);
            if (epOut == Match.Found && ep is not null)
                (outcome, shape) = (Match.Found, new Shape("entrypoint", ep.Name, ep.Name, ep.ProjectName, ep.Location));
            else if (epOut == Match.Ambiguous) return AmbiguousEntrypointSubject(subject, spec, claimed);
        }
        if (outcome != Match.Found || shape is null) return SubjectNotResolved(idx, subject, spec, claimed, "project or shape with a project");
        if (claimed is null) return MissingObject(subject, spec, claimed);
        ProjectInfo? project;
        if (shape.Kind == "project") project = idx.FindProjectOrdinal(shape.FullName);
        else if (string.IsNullOrEmpty(shape.ProjectName))
            return NotDeterminable(subject, spec.Display, claimed, "outside the scan model",
                $"{shape.Kind} `{shape.Name}` has no resolved project in the scan model, so its layer is not recorded.",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}");
        else {
            var (po, resolved) = idx.ResolveProject(shape.ProjectName);
            if (po != Match.Found || resolved is null)
                return NotDeterminable(subject, spec.Display, claimed, "could not resolve",
                    $"{shape.Kind} `{shape.Name}` belongs to project `{shape.ProjectName}`, which did not resolve uniquely ({DescribeOutcome(po)}).",
                    $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} project: `{shape.ProjectName}`");
            project = resolved;
        }
        if (project is null) return SubjectNotResolved(idx, subject, spec, claimed, "project or shape with a project");
        if (Guard(idx, shape, subject, spec, claimed, "project layer", false) is { } guard) return guard;
        var isInLayer = string.Equals(project.Layer, claimed, StringComparison.OrdinalIgnoreCase);
        return Decide(spec, subject, claimed, isInLayer,
            isInLayer ? "the project's layer is the named layer" : "the project's layer differs from the named layer",
            $"project `{project.Name}`{Loc(ProjectLocation(idx.Result, project))} layer: `{project.Layer}`",
            shape.Kind == "project" ? "" : $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} project: `{project.Name}`");
    }
    private static ClaimCheck VerifyDispatchedBy(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveShape(subject, "request", "notification");
        if (outcome != Match.Found || shape is null) return SubjectNotResolved(idx, subject, spec, claimed, "request or notification");
        var targetKind = shape.Kind == "notification" ? DispatchTargetKind.Notification : DispatchTargetKind.Request;
        var sites = idx.FindDispatchSites(targetKind, shape.FullName).ToList();
        var matches = claimed is null ? sites : sites.Where(s => SenderMatches(s.SenderFullName, claimed)).ToList();
        if (!spec.IsAbsence ? (matches.Count > 0 && sites.Count > 0) : matches.Count > 0)
            return Decide(spec, subject, claimed, true, "a resolved dispatch call site matches",
                $"dispatch site `{matches[0].SenderFullName ?? "?"}` → `{shape.FullName}`{Loc(matches[0].Location)}");
        if (Guard(idx, shape, subject, spec, claimed, "dispatch call site", true) is { } guard) return guard;
        var unresolved = idx.ProdUnresolved;
        if (unresolved.Count > 0) {
            var note = $"the scan holds {unresolved.Count} unresolved dispatch call site(s), e.g. " +
                string.Join("; ", unresolved.Take(3).Select(u => $"`{u.Method}(...)` at {Loc(u.Location, true)}")) +
                " — their targets could not be resolved (runtime-typed send).";
            return NotDeterminable(subject, spec.Display, claimed, "unresolved dispatch (runtime-typed send)", note,
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} has no resolved dispatch site from `{claimed}`", EdgeList(sites));
        }
        return Decide(spec, subject, claimed, false,
            sites.Count > 0 ? "the named caller is not among the recorded dispatch call sites" : "the scan model records no dispatch of this shape at all",
            sites.Count > 0 ? EdgeList(sites) : $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} has 0 resolved dispatch call sites and 0 unresolved dispatches");
    }
    private static ClaimCheck VerifyCallsService(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveShape(subject, "request", "handler", "notification handler");
        if (outcome == Match.Absent) {
            var (epOut, ep) = ResolveEntrypoint(idx.Result, subject);
            if (epOut == Match.Found && ep is not null) return VerifyEntrypointCallsService(idx, spec, subject, claimed, ep);
            if (epOut == Match.Ambiguous) return AmbiguousEntrypointSubject(subject, spec, claimed);
        }
        if (outcome != Match.Found || shape is null)
            return SubjectNotResolved(idx, subject, spec, claimed, "request, handler, notification handler or entrypoint");
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var (ownerNames, ownerDeps, ownerIncomplete) = ResolveServiceCallOwners(idx, shape);
        var ownerEdges = ownerNames.SelectMany(owner => idx.FindServiceCallsFrom(owner)).Distinct().ToList();
        var matches = ownerEdges.Where(e => ServiceCallEdgeMatches(e, claimed)).ToList();
        if (matches.Count > 0) {
            var first = matches[0];
            return Decide(spec, subject, claimed, true, "the scan model records a matching service-call edge",
                $"service call `{first.From}` → `{first.To}`.`{first.Method}` via `{first.Via}`{Loc(first.Location)}",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}");
        }
        if (Guard(idx, shape, subject, spec, claimed, "service call", true) is { } guard) return guard;
        if (ownerIncomplete)
            return NotDeterminable(subject, spec.Display, claimed, "could not resolve",
                $"{shape.Kind} `{shape.Name}` has an unlinked or ambiguous handler declaration in the scan model, so service calls cannot be resolved.",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}");
        if (HasAmbiguousServiceResolution(idx.Result, ownerDeps))
            return NotDeterminable(subject, spec.Display, claimed, "ambiguous service resolution",
                $"{shape.Kind} `{shape.Name}` injects an interface with an ambiguous service resolution, so calls through it cannot be settled statically.",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}");
        if (spec.IsAbsence && idx.ProdUnresolvedCount > 0)
            return UnresolvedDispatch(subject, spec, claimed, idx.ProdUnresolvedCount, "non-invocation", $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} has 0 matching service-call edges");
        var edgeList = ownerEdges.Count == 0 ? "none" : string.Join(", ", ownerEdges.Take(AgentReportGenerator.MaxListItems).Select(e => $"`{e.To}.{e.Method}`"));
        return Decide(spec, subject, claimed, false, "no matching service-call edge is recorded for this shape in the scanned model",
            $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} recorded service calls: {edgeList}");
    }
    private static ClaimCheck VerifyReferencesProject(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveShape(subject, "project");
        if (outcome != Match.Found || shape is null) return SubjectNotResolved(idx, subject, spec, claimed, "project");
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var project = idx.FindProjectOrdinal(shape.FullName);
        if (project is null) return SubjectNotResolved(idx, subject, spec, claimed, "project");
        var projectLoc = ProjectLocation(idx.Result, project);
        var targetBase = ProjectBaseName(claimed);
        var targetProjects = idx.Result.Projects
            .Where(p => string.Equals(p.Name, claimed, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, targetBase, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (targetProjects.Count > 1)
            return NotDeterminable(subject, spec.Display, claimed, "could not resolve", $"target project name \"{claimed}\" matches more than one project in the scan model.", $"project `{project.Name}`{Loc(projectLoc)}");
        var matchedRef = project.ReferenceNames.FirstOrDefault(r => string.Equals(r, claimed, StringComparison.OrdinalIgnoreCase) || string.Equals(r, targetBase, StringComparison.OrdinalIgnoreCase));
        if (matchedRef is not null) {
            var targetProj = targetProjects.Count == 1 ? targetProjects[0] : null;
            return Decide(spec, subject, claimed, true, "the project unconditionally references the target project",
                $"project `{project.Name}`{Loc(projectLoc)} references `{matchedRef}`",
                targetProj is null ? "" : $"target project `{targetProj.Name}`{Loc(ProjectLocation(idx.Result, targetProj))}");
        }
        var cond = project.ConditionalReferences.Where(cr => ConditionalReferenceMatches(cr, claimed, targetBase)).ToList();
        if (cond.Count > 0) {
            return NotDeterminable(subject, spec.Display, claimed, "conditional project reference",
                $"project `{project.Name}` declares conditional reference(s) ({string.Join("; ", cond.Select(c => $"`{c.Include}` when Condition=\"{c.Condition}\""))}); conditional reference activation cannot be resolved statically.",
                cond.Take(AgentReportGenerator.MaxListItems).Select(c => $"project `{project.Name}`{Loc(projectLoc)} conditional reference `{c.Include}` (Condition: `{c.Condition}`)").ToArray());
        }
        var unresolved = project.ReferenceIncludes.FirstOrDefault(inc => IncludeMatchesProject(inc, claimed, targetBase));
        if (unresolved is not null)
            return NotDeterminable(subject, spec.Display, claimed, "unresolved project reference",
                $"project `{project.Name}` declares ProjectReference `{unresolved}`, which did not resolve to a scanned project.",
                $"project `{project.Name}`{Loc(projectLoc)} raw include `{unresolved}`");
        if (Guard(idx, shape, subject, spec, claimed, "project reference", false) is { } guard) return guard;
        var refList = FormatList(project.ReferenceNames);
        var targetInfo = targetProjects.Count == 1 ? $"target project `{targetProjects[0].Name}`{Loc(ProjectLocation(idx.Result, targetProjects[0]))} is not referenced" : $"no project named `{claimed}` is referenced by `{project.Name}`";
        return Decide(spec, subject, claimed, false,
            targetProjects.Count == 0 ? "no project by that name is referenced or present in the scanned model" : "the project does not reference the target project in the scan model",
            $"project `{project.Name}`{Loc(projectLoc)} references: {refList}", targetInfo);
    }
    private static ClaimCheck VerifyCommunicatesWith(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveProjectShape(subject);
        if (outcome != Match.Found || shape is null) return SubjectNotResolved(idx, subject, spec, claimed, "project");
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var project = idx.FindProjectOrdinal(shape.FullName);
        if (project is null) return SubjectNotResolved(idx, subject, spec, claimed, "project");
        var projectLoc = ProjectLocation(idx.Result, project);
        var targetBase = ProjectBaseName(claimed);
        var targetProjects = idx.Result.Projects
            .Where(p => string.Equals(p.Name, claimed, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, targetBase, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (targetProjects.Count > 1)
            return NotDeterminable(subject, spec.Display, claimed, "could not resolve", $"target project name \"{claimed}\" matches more than one project in the scan model.", $"project `{project.Name}`{Loc(projectLoc)}");
        var matchingFlows = idx.Result.IntegrationFlows.Where(f => string.Equals(f.FromProject, project.Name, StringComparison.OrdinalIgnoreCase) &&
                        (string.Equals(f.ToProject, claimed, StringComparison.OrdinalIgnoreCase) || string.Equals(f.ToProject, targetBase, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (matchingFlows.Count > 0) {
            var first = matchingFlows[0];
            var targetProj = targetProjects.Count == 1 ? targetProjects[0] : null;
            return Decide(spec, subject, claimed, true, "the scan model records an integration flow between the projects",
                $"integration flow `{first.FromProject}` → `{first.ToProject}` [{SystemViewFilter.FlowKindLabel(first.Kind)}: `{first.Label}`]{Loc(first.Location ?? projectLoc)}",
                targetProj is null ? "" : $"target project `{targetProj.Name}`{Loc(ProjectLocation(idx.Result, targetProj))}");
        }
        if (Guard(idx, shape, subject, spec, claimed, "inter-project integration flow", false) is { } guard) return guard;
        if (!spec.IsAbsence && targetProjects.Count == 0 && idx.Result.IntegrationFlows.Count == 0)
            return NotSupported(subject, spec, claimed, "no target project by that name exists in the scanned model", $"no project named `{claimed}` is present in the scanned model");
        var outgoing = idx.Result.IntegrationFlows.Where(f => string.Equals(f.FromProject, project.Name, StringComparison.OrdinalIgnoreCase)).Select(f => $"`{f.ToProject}`").Distinct(StringComparer.OrdinalIgnoreCase).Take(AgentReportGenerator.MaxListItems).ToList();
        var summary = outgoing.Count == 0 ? "none" : string.Join(", ", outgoing);
        return NotDeterminable(subject, spec.Display, claimed, "outside the scan model",
            $"no static integration flow edge from `{project.Name}` to `{claimed}` was recorded in the scan model (recorded outgoing targets: {summary}); static analysis cannot prove or refute runtime HTTP, gRPC, or broker communication without full wiring proof.",
            $"project `{project.Name}`{Loc(projectLoc)}");
    }
    private static ClaimCheck VerifyTouchesEntity(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        var (outcome, shape) = idx.ResolveShape(subject, "handler", "request");
        if (outcome == Match.Absent) {
            var (epOut, ep) = ResolveEntrypoint(idx.Result, subject);
            if (epOut == Match.Found && ep is not null) return VerifyEntrypointTouchesEntity(idx, spec, subject, claimed, ep);
            if (epOut == Match.Ambiguous) return AmbiguousEntrypointSubject(subject, spec, claimed);
        }
        if (outcome != Match.Found || shape is null) return SubjectNotResolved(idx, subject, spec, claimed, "handler, request or entrypoint");
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var (touched, ownerIncomplete) = CollectTouchedEntities(idx, shape);
        var matches = touched.Where(l => TouchedEntityMatches(l, claimed)).ToList();
        var entityShape = idx.FindShape(claimed, "entity");
        if (matches.Count > 0) {
            return Decide(spec, subject, claimed, true, "the scan model records the entity touch",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} touches `{matches[0]}`",
                entityShape is null ? "" : $"entity `{entityShape.Name}`{Loc(entityShape.Location)}");
        }
        if (Guard(idx, shape, subject, spec, claimed, "entity touch", true, includeEfUnresolved: true) is { } guard) return guard;
        if (ownerIncomplete)
            return NotDeterminable(subject, spec.Display, claimed, "could not resolve",
                $"{shape.Kind} `{shape.Name}` has an unlinked or ambiguous handler declaration in the scan model, so entity touches cannot be settled.",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}");
        return Decide(spec, subject, claimed, false, "the scan model records no matching entity touch for this shape",
            $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)} touched entities: {FormatList(touched)}");
    }
    private static ClaimCheck VerifyHasTestReference(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        const string caveat = "static test references show test-project coupling, not runtime assertion coverage";
        var (outcome, shape) = idx.ResolveShape(subject, "request", "handler", "validator");
        if (outcome != Match.Found || shape is null) return SubjectNotResolved(idx, subject, spec, claimed, "request, handler or validator");
        IReadOnlyList<TestMethodReference> allShapeRefs;
        if (shape.Kind == "request") {
            var (rqOut, req) = idx.ResolveRequest(shape.FullName);
            if (rqOut != Match.Found || req is null) return SubjectNotResolved(idx, subject, spec, claimed, "request");
            allShapeRefs = TestProjectDiscovery.FindTestReferencesForSlice(idx.Result, req);
        } else {
            allShapeRefs = TestProjectDiscovery.FindAllTestReferences(idx.Result)
                .Where(r => (string.IsNullOrEmpty(r.TargetKind) || string.Equals(r.TargetKind, shape.Kind, StringComparison.OrdinalIgnoreCase)) && NamesMatch(r.TargetFullName, shape.FullName))
                .ToList();
        }
        var matching = claimed is null ? allShapeRefs : allShapeRefs.Where(r => TestReferenceMatchesFilter(r, claimed)).ToList();
        if (matching.Count > 0) {
            var ev = matching.Take(AgentReportGenerator.MaxListItems)
                .Select(r => $"test `{r.ClassName}.{r.MethodName}` in `{r.ProjectName}` ({r.ReferenceKind} → `{r.TargetFullName}`) (`{r.File}:{r.Line}`)")
                .Append($"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}").Append($"note: {caveat}.").ToArray();
            return Decide(spec, subject, claimed, true, $"the scan model records static test reference(s) ({caveat})", ev);
        }
        if (Guard(idx, shape, subject, spec, claimed, "test reference", true, noteSuffix: $" ({caveat}.)") is { } guard) return guard;
        var summary = claimed is null ? "0 static test references were discovered" : $"0 static test references matching `{claimed}` were discovered ({allShapeRefs.Count} total for this shape)";
        return Decide(spec, subject, claimed, false, $"no matching static test references were discovered in the scanned model ({caveat})",
            $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}: {summary}", $"note: {caveat}.");
    }
    private static ClaimCheck VerifyUsesDataStore(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed) {
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var result = idx.Result;
        Shape? resolvedShape = null;
        SystemEntrypointInfo? resolvedEp = null;
        string? resolvedServiceKey = null;
        var (epOut, epMatch) = ResolveEntrypoint(result, subject);
        if (epOut == Match.Found && epMatch is not null) {
            resolvedEp = epMatch;
            resolvedShape = new Shape("entrypoint", epMatch.Name, epMatch.Name, epMatch.ProjectName, epMatch.Location);
        } else if (epOut == Match.Ambiguous) return AmbiguousEntrypointSubject(subject, spec, claimed);
        else {
            var (shapeOut, shapeMatch) = idx.ResolveShape(subject, "handler", "request", "project");
            if (shapeOut == Match.Absent) (shapeOut, shapeMatch) = idx.ResolveProjectShape(subject);
            if (shapeOut == Match.Found && shapeMatch is not null) resolvedShape = shapeMatch;
            else if (shapeOut == Match.Ambiguous) return SubjectNotResolved(idx, subject, spec, claimed, "entrypoint, handler, request, project or service");
            else {
                var (svcOut, svcKey) = ResolveServiceEffectKeyResult(result, subject);
                if (svcOut == Match.Found && svcKey is not null && result.ServiceClassEffects.TryGetValue(svcKey, out var eff)) {
                    resolvedServiceKey = svcKey;
                    resolvedShape = new Shape("service", CSharpScanner.SimpleName(svcKey), svcKey, eff.ProjectName, eff.Location);
                } else if (svcOut == Match.Ambiguous)
                    return NotDeterminable(subject, spec.Display, claimed, "ambiguous subject", $"multiple scanned services match `{subject}`; pass a namespace-qualified type name.");
                else return SubjectNotResolved(idx, subject, spec, claimed, "entrypoint, handler, request, project or service");
            }
        }
        var matchingStores = result.DataStores.Where(s => DataStoreMatchesClaim(s, claimed)).ToList();
        if (matchingStores.Count == 0) {
            if (Guard(idx, resolvedShape, subject, spec, claimed, "data store use", false) is { } eg) return eg;
            if (spec.IsAbsence) {
                if (result.DataStores.Count == 0 && idx.ProdUnresolvedCount == 0)
                    return Supported(subject, spec, claimed, "the scan model holds no data stores at all", "this scan inventories 0 data stores");
                return NotDeterminable(subject, spec.Display, claimed, "outside the scan model",
                    $"no data store matching `{claimed}` is present in the scanned model ({result.DataStores.Count} data store(s) inventoried); unknown or unmodeled drivers cannot be proven absent statically.",
                    $"{resolvedShape.Kind} `{resolvedShape.Name}`{Loc(resolvedShape.Location)}");
            }
            return NotSupported(subject, spec, claimed, $"no data store matching `{claimed}` is present in the scanned model ({result.DataStores.Count} data store(s) inventoried)",
                $"no data store matching `{claimed}` exists in the scan model");
        }
        var subjectStores = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        void AddStore(string name) { if (!string.IsNullOrWhiteSpace(name) && !subjectStores.Contains(name, StringComparer.Ordinal)) subjectStores.Add(name); }
        void Enqueue(string type) { if (!string.IsNullOrWhiteSpace(type) && visited.Add(type)) queue.Enqueue(type); }
        void CollectAccessors(string p) {
            if (string.IsNullOrWhiteSpace(p)) return;
            foreach (var store in matchingStores)
                if (store.AccessedBy.Any(a => NamesMatch(a, p))) AddStore(store.Name);
        }
        void CollectHandlerEdges(string hFull) {
            foreach (var e in idx.FindFlowDbEdges(hFull)) AddStore(CSharpScanner.SimpleName(e.To));
            foreach (var e in idx.FindResolvedDbEdges(hFull)) AddStore(CSharpScanner.SimpleName(e.To));
        }
        void CollectEp(SystemEntrypointInfo ep) {
            foreach (var ds in ep.TouchedDataStores) AddStore(ds);
            foreach (var db in ep.TouchedDbContexts) AddStore(CSharpScanner.SimpleName(db));
            CollectAccessors(ep.Name);
            Enqueue(ep.Name);
        }
        if (resolvedEp is not null) {
            CollectEp(resolvedEp);
            foreach (var rawSvc in resolvedEp.CalledServices) { var a = rawSvc.IndexOf(" -> ", StringComparison.Ordinal); Enqueue(a >= 0 ? rawSvc[(a + 4)..].Trim() : rawSvc.Trim()); }
            foreach (var targetReq in resolvedEp.TargetRequests)
                foreach (var req in result.Requests.Where(r => NamesMatch(r.FullName, targetReq) || string.Equals(r.Name, targetReq, StringComparison.Ordinal)))
                    foreach (var h in Owners(idx, new Shape("request", req.Name, req.FullName, req.ProjectName, req.Location)))
                    { CollectHandlerEdges(h.FullName); Enqueue(h.FullName); }
        } else if (resolvedServiceKey is not null) Enqueue(resolvedServiceKey);
        else if (resolvedShape.Kind == "project") {
            var pn = resolvedShape.FullName;
            foreach (var s in result.DataStores) if (string.Equals(s.ProjectName, pn, StringComparison.OrdinalIgnoreCase)) AddStore(s.Name);
            foreach (var ep in result.SystemEntrypoints.Where(e => string.Equals(e.ProjectName, pn, StringComparison.OrdinalIgnoreCase))) CollectEp(ep);
            foreach (var kv in result.ServiceClassEffects.Where(kv => string.Equals(kv.Value.ProjectName, pn, StringComparison.OrdinalIgnoreCase))) Enqueue(kv.Key);
            foreach (var h in result.Handlers.Where(h => string.Equals(h.ProjectName, pn, StringComparison.OrdinalIgnoreCase))) { CollectHandlerEdges(h.FullName); Enqueue(h.FullName); }
        } else {
            foreach (var h in Owners(idx, resolvedShape)) { CollectHandlerEdges(h.FullName); Enqueue(h.FullName); }
        }
        while (queue.Count > 0) {
            var cur = queue.Dequeue();
            CollectAccessors(cur);
            if (!result.ServiceClassEffects.TryGetValue(cur, out var eff)) idx.ServiceEffectsBySimple.TryGetValue(CSharpScanner.SimpleName(cur), out eff);
            if (eff is not null) {
                foreach (var ds in eff.TouchedDataStores) AddStore(ds);
                foreach (var db in eff.TouchedDbContexts) AddStore(CSharpScanner.SimpleName(db));
            }
            if (idx.ServiceCallsByFrom.TryGetValue(cur, out var outgoing))
                foreach (var call in outgoing) Enqueue(call.To);
        }
        var hits = matchingStores.Where(ms => subjectStores.Any(ss => string.Equals(ss, ms.Name, StringComparison.OrdinalIgnoreCase) || NamesMatch(ss, ms.Name))).ToList();
        if (hits.Count > 0) {
            var m = hits[0];
            var prov = string.IsNullOrWhiteSpace(m.Provider) ? "" : $" [{m.Provider}]";
            return Decide(spec, subject, claimed, true, "the scan model records data store usage",
                $"{resolvedShape.Kind} `{resolvedShape.Name}`{Loc(resolvedShape.Location)} uses data store `{m.Name}` ({m.Technology}{prov})",
                $"data store `{m.Name}`{Loc(m.Location)}");
        }
        if (Guard(idx, resolvedShape, subject, spec, claimed, "data store use", false) is { } gf) return gf;
        if (spec.IsAbsence && result.DataStores.Count == 0 && idx.ProdUnresolvedCount == 0)
            return Supported(subject, spec, claimed, "the scan model holds no data stores at all", "this scan inventories 0 data stores");
        var ambiguityNote = result.ServiceResolutions.Any(r => r.IsAmbiguous) ? " ambiguous service resolutions or" : "";
        return NotDeterminable(subject, spec.Display, claimed, "outside the scan model",
            $"no hop from `{resolvedShape.Name}` to data store `{claimed}` was recorded (recorded stores: {FormatList(subjectStores)});{ambiguityNote} unresolved interface/repository hops stop fail-closed, so usage/non-use cannot be settled statically.",
            $"{resolvedShape.Kind} `{resolvedShape.Name}`{Loc(resolvedShape.Location)}");
    }
    private static ClaimCheck VerifyEntrypointPublishes(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed, SystemEntrypointInfo ep) {
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var shape = new Shape("entrypoint", ep.Name, ep.Name, ep.ProjectName, ep.Location);
        var matches = ep.PublishedMessages.Where(m => NamesMatch(m, claimed) || string.Equals(CSharpScanner.SimpleName(m), claimed, StringComparison.OrdinalIgnoreCase)).ToList();
        var objectShape = idx.FindShape(claimed, "notification");
        var list = FormatList(ep.PublishedMessages);
        if (matches.Count > 0)
            return Decide(spec, subject, claimed, true, "the scan model records the published message/event on this entrypoint",
                $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)} publishes `{matches[0]}`",
                objectShape is null ? "" : $"notification `{objectShape.Name}`{Loc(objectShape.Location)}");
        if (Guard(idx, shape, subject, spec, claimed, "published message", false) is { } guard) return guard;
        if (spec.IsAbsence && idx.ProdUnresolvedCount > 0)
            return UnresolvedDispatch(subject, spec, claimed, idx.ProdUnresolvedCount, "non-publication", $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)} publishes: {list}");
        return Decide(spec, subject, claimed, false,
            spec.IsAbsence ? "the scan model does not record that message/event as published by this entrypoint" : "the named message/event is not published by this entrypoint in the scan model",
            $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)} publishes: {list}");
    }
    private static ClaimCheck VerifyEntrypointUsesDbContext(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed, SystemEntrypointInfo ep) {
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var (ctxOut, contextShape) = idx.ResolveShape(claimed, "DbContext");
        if (ctxOut == Match.Ambiguous) return AmbiguousObject(subject, spec, claimed, "DbContext");
        var shape = new Shape("entrypoint", ep.Name, ep.Name, ep.ProjectName, ep.Location);
        if (ctxOut != Match.Found || contextShape is null) {
            if (Guard(idx, shape, subject, spec, claimed, "DbContext use", false) is { } eg) return eg;
            return NotSupported(subject, spec, claimed, "no DbContext by that name is present in the scanned model",
                $"no DbContext named `{claimed}` is present in the scanned model ({idx.Result.DbContexts.Count} DbContext(s) inventoried)");
        }
        if (ep.TouchedDbContexts.Any(c => DbContextNamesMatch(idx, c, contextShape)))
            return Decide(spec, subject, claimed, true, "the scan model records DbContext use by this entrypoint",
                $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)} reaches DbContext `{contextShape.Name}`",
                $"DbContext `{contextShape.Name}`{Loc(contextShape.Location)}");
        if (Guard(idx, shape, subject, spec, claimed, "DbContext use", false) is { } gf) return gf;
        if (spec.IsAbsence && idx.Result.DbContexts.Count == 0)
            return Supported(subject, spec, claimed, "the scan model holds no DbContexts at all", "this scan inventories 0 DbContexts");
        return NotDeterminable(subject, spec.Display, claimed, "outside the scan model",
            $"no DbContext hop to `{claimed}` was recorded for entrypoint `{ep.Name}` (recorded DbContexts: {FormatList(ep.TouchedDbContexts)}); unresolved interface/repository hops stop fail-closed, so absence is not proof of non-use.",
            $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)}", $"DbContext `{contextShape.Name}`{Loc(contextShape.Location)}");
    }
    private static ClaimCheck VerifyEntrypointCallsService(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed, SystemEntrypointInfo ep) {
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var shape = new Shape("entrypoint", ep.Name, ep.Name, ep.ProjectName, ep.Location);
        var matchedDirect = ep.CalledServices.Where(s => NamesMatch(s, claimed) || string.Equals(CSharpScanner.SimpleName(s), claimed, StringComparison.OrdinalIgnoreCase)).ToList();
        var dot = ep.Name.LastIndexOf('.');
        var ownerPrefix = dot > 0 ? ep.Name[..dot] : ep.Name;
        var edgeMatches = ep.CalledServices.Append(ep.Name).Append(ownerPrefix).Where(s => !string.IsNullOrEmpty(s))
            .SelectMany(s => idx.FindServiceCallsFrom(s)).Distinct().Where(e => ServiceCallEdgeMatches(e, claimed)).ToList();
        if (edgeMatches.Count > 0 || matchedDirect.Count > 0) {
            var detailEv = edgeMatches.Count > 0
                ? $"service call `{edgeMatches[0].From}` → `{edgeMatches[0].To}`.`{edgeMatches[0].Method}` via `{edgeMatches[0].Via}`{Loc(edgeMatches[0].Location)}"
                : $"traced service dependency `{matchedDirect[0]}`";
            return Decide(spec, subject, claimed, true, "the scan model records a matching service call/dependency on this entrypoint",
                $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)}", detailEv);
        }
        if (Guard(idx, shape, subject, spec, claimed, "service call", false) is { } gf) return gf;
        if (HasAmbiguousServiceResolution(idx.Result, ep.CalledServices))
            return NotDeterminable(subject, spec.Display, claimed, "ambiguous service resolution",
                $"entrypoint `{ep.Name}` depends on a service interface with an ambiguous service resolution, so calls through it cannot be settled statically.",
                $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)}");
        if (spec.IsAbsence && idx.Result.UnresolvedDispatches.Count > 0)
            return UnresolvedDispatch(subject, spec, claimed, idx.Result.UnresolvedDispatches.Count, "non-invocation", $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)} has 0 matching service calls");
        return Decide(spec, subject, claimed, false, "no matching service call is recorded for this entrypoint in the scanned model",
            $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)} called services: {FormatList(ep.CalledServices)}");
    }
    private static ClaimCheck VerifyEntrypointTouchesEntity(ClaimModelIndex idx, ClaimRelation spec, string subject, string? claimed, SystemEntrypointInfo ep) {
        if (claimed is null) return MissingObject(subject, spec, claimed);
        var shape = new Shape("entrypoint", ep.Name, ep.Name, ep.ProjectName, ep.Location);
        var matches = ep.TouchedEntities.Where(l => TouchedEntityMatches(l, claimed)).ToList();
        var entityShape = idx.FindShape(claimed, "entity");
        if (matches.Count > 0)
            return Decide(spec, subject, claimed, true, "the scan model records the entity touch on this entrypoint",
                $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)} touches `{matches[0]}`",
                entityShape is null ? "" : $"entity `{entityShape.Name}`{Loc(entityShape.Location)}");
        if (Guard(idx, shape, subject, spec, claimed, "entity touch", false, includeEfUnresolved: true) is { } gf) return gf;
        if (HasAmbiguousServiceResolution(idx.Result, ep.CalledServices))
            return NotDeterminable(subject, spec.Display, claimed, "ambiguous service resolution",
                $"entrypoint `{ep.Name}` depends on a service interface with an ambiguous service resolution, so entity touches cannot be settled statically.",
                $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)}");
        return Decide(spec, subject, claimed, false, "the scan model records no matching entity touch for this entrypoint",
            $"entrypoint `{ep.Name}` (`{ep.DisplayLabel}`){Loc(ep.Location)} touched entities: {FormatList(ep.TouchedEntities)}");
    }
    private static ClaimCheck SubjectNotResolved(ClaimModelIndex idx, string subject, ClaimRelation spec, string? claimed, string kindWord, bool forceAmbiguous = false)
    {
        var (outcome, _) = idx.ResolveShape(subject, spec.SubjectKinds.Select(ToKindLabel).ToArray());
        if (forceAmbiguous || outcome == Match.Ambiguous)
            return NotDeterminable(subject, spec.Display, claimed, "could not resolve",
                $"subject name \"{subject}\" matches more than one {kindWord} shape in the scan model; qualify it with a namespace.",
                "ambiguous subject — no fact can be proven or refuted");
        if (DiagnosticHint(idx.Result, subject, spec.Display, claimed) is { } hint) return hint;
        if (!idx.ScanComplete)
            return NotDeterminable(subject, spec.Display, claimed, "scan incomplete",
                $"the scan reported error diagnostics, so the absence of \"{subject}\" from the {kindWord} model is not a proof.",
                "scan has error-severity diagnostics");
        return NotSupported(subject, spec, claimed, $"subject absent from the scanned model: no {kindWord} named `{subject}` exists in the scan",
            $"no {kindWord} named `{subject}` is present in the scanned model");
    }
    private static ClaimCheck? DiagnosticHint(AnalysisResult result, string subject, string relation, string? claimed) {
        foreach (var d in result.Diagnostics) {
            if (!d.Message.Contains(subject, StringComparison.Ordinal)) continue;
            if (string.Equals(d.Code, AnalysisResult.UnresolvedContractCode, StringComparison.Ordinal))
                return NotDeterminable(subject, relation, claimed, "package-opaque wrapper", $"the scan stopped discovery at an external base type: {d.Message}", $"diagnostic `{d.Code}`{Loc(d.Location)}");
            if (string.Equals(d.Code, AnalysisResult.AmbiguousContractCode, StringComparison.Ordinal))
                return NotDeterminable(subject, relation, claimed, "could not resolve", d.Message, $"diagnostic `{d.Code}`{Loc(d.Location)}");
        }
        return null;
    }
    private static ClaimCheck? Guard(ClaimModelIndex idx, Shape shape, string subject, ClaimRelation spec, string? claimed,
        string factNoun, bool includeContractDiagnostics, bool includeEfUnresolved = false, string noteSuffix = "") {
        if (!idx.Result.CanRunStrictChecks || !idx.ScanComplete)
            return NotDeterminable(subject, spec.Display, claimed, "scan incomplete",
                $"the scan reported errors or incomplete analysis diagnostics, so absence of a {factNoun} cannot be proved.{noteSuffix}",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}");
        if (idx.Result.HasSourceFilters)
            return NotDeterminable(subject, spec.Display, claimed, "source filters active",
                $"the scan was restricted by include/exclude source filters, so omitted files may contain a {factNoun}.{noteSuffix}",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}");
        if (includeContractDiagnostics && DiagnosticHint(idx.Result, subject, spec.Display, claimed) is { } hint) return hint;
        if (includeEfUnresolved && idx.HasEfUnresolved)
            return NotDeterminable(subject, spec.Display, claimed, "unresolved entity",
                $"the scan reported an unresolved EF Core entity diagnostic, so entity-touch absence cannot be proved.{noteSuffix}",
                $"{shape.Kind} `{shape.Name}`{Loc(shape.Location)}");
        return null;
    }
    private static string ToKindLabel(ClaimSubjectKind kind) => kind switch {
        ClaimSubjectKind.Request => "request", ClaimSubjectKind.Handler => "handler",
        ClaimSubjectKind.NotificationHandler => "notification handler", ClaimSubjectKind.Validator => "validator",
        ClaimSubjectKind.Behavior => "behavior", ClaimSubjectKind.DbContext => "DbContext",
        ClaimSubjectKind.Entity => "entity", ClaimSubjectKind.Project => "project",
        ClaimSubjectKind.Notification => "notification", ClaimSubjectKind.Entrypoint => "entrypoint", _ => "shape",
    };
    private static List<string> PublishedNotifications(ClaimModelIndex idx, Shape shape) => shape.Kind switch {
        "request" => idx.FindRequestOrdinal(shape.FullName)?.PublishedNotifications ?? [],
        "handler" => idx.FindHandlerOrdinal(shape.FullName)?.PublishedNotifications ?? [],
        "notification handler" => idx.FindNotificationHandlerOrdinal(shape.FullName)?.PublishedNotifications ?? [], _ => [],
    };
    private static List<string> Dependencies(ClaimModelIndex idx, Shape shape) => shape.Kind switch {
        "handler" => idx.FindHandlerOrdinal(shape.FullName)?.Dependencies ?? [],
        "notification handler" => idx.FindNotificationHandlerOrdinal(shape.FullName)?.Dependencies ?? [], _ => [],
    };
    private static List<HandlerInfo> Owners(ClaimModelIndex idx, Shape shape) {
        if (shape.Kind == "handler") { var h = idx.FindHandlerOrdinal(shape.FullName); return h is null ? [] : [h]; }
        var req = idx.FindRequestOrdinal(shape.FullName);
        if (req is null) return [];
        return idx.Result.Handlers.Where(h => req.Handlers.Any(name => NamesMatch(name, h.FullName))).ToList();
    }
    private static bool HandlerUsesContext(ClaimModelIndex idx, HandlerInfo handler, Shape context) {
        var isUnique = idx.IsUniqueDbContextName(context.Name);
        foreach (var rawDep in handler.Dependencies) {
            var depBase = StripGenericArguments(rawDep).TrimEnd('?').Trim();
            if (depBase.Length == 0) continue;
            if (depBase.Contains('.', StringComparison.Ordinal)) { if (NamesMatch(depBase, context.FullName)) return true; }
            else if (isUnique && string.Equals(depBase, context.Name, StringComparison.Ordinal)) return true;
        }
        return idx.FindFlowDbEdges(handler.FullName).Any(e => DbContextNamesMatch(idx, e.To, context));
    }
    private static bool DbContextNamesMatch(ClaimModelIndex idx, string candidateName, Shape context) {
        if (string.Equals(candidateName, context.FullName, StringComparison.Ordinal)) return true;
        var isUnique = idx.IsUniqueDbContextName(context.Name);
        if (candidateName.Contains('.', StringComparison.Ordinal))
            return NamesMatch(candidateName, context.FullName) && (isUnique || context.FullName.Contains('.', StringComparison.Ordinal));
        return isUnique && string.Equals(candidateName, context.Name, StringComparison.Ordinal);
    }
    private static (List<string> OwnerNames, List<string> OwnerDeps, bool Incomplete) ResolveServiceCallOwners(ClaimModelIndex idx, Shape shape) {
        if (shape.Kind == "handler") {
            var h = idx.FindUniqueHandler(shape.FullName);
            return h is null ? ([shape.FullName], [], true) : ([h.FullName], h.Dependencies, false);
        }
        if (shape.Kind == "notification handler") {
            var nh = idx.FindUniqueNotificationHandler(shape.FullName);
            return nh is null ? ([shape.FullName], [], true) : ([nh.FullName], nh.Dependencies, false);
        }
        var req = idx.FindUniqueRequest(shape.FullName);
        if (req is null) return ([], [], true);
        var ownerNames = new List<string>();
        var ownerDeps = new List<string>();
        var incomplete = false;
        foreach (var hn in req.Handlers) {
            var (o, h) = idx.ResolveHandler(hn);
            if (o == Match.Found && h is not null) { ownerNames.Add(h.FullName); ownerDeps.AddRange(h.Dependencies); }
            else { incomplete = true; ownerNames.Add(hn); }
        }
        return (ownerNames, ownerDeps, incomplete);
    }
    private static (List<string> Touched, bool Incomplete) CollectTouchedEntities(ClaimModelIndex idx, Shape shape) {
        var touched = new List<string>();
        void AddUnique(IEnumerable<string> items) { foreach (var i in items) if (!touched.Contains(i, StringComparer.Ordinal)) touched.Add(i); }
        if (shape.Kind == "handler") {
            var h = idx.FindUniqueHandler(shape.FullName);
            if (h is null) return (touched, true);
            AddUnique(h.TouchedEntities);
            return (touched, false);
        }
        var req = idx.FindUniqueRequest(shape.FullName);
        if (req is null) return (touched, true);
        AddUnique(req.TouchedEntities);
        var incomplete = false;
        foreach (var hn in req.Handlers) {
            var (o, h) = idx.ResolveHandler(hn);
            if (o == Match.Found && h is not null) AddUnique(h.TouchedEntities);
            else incomplete = true;
        }
        return (touched, incomplete);
    }
    private static bool SenderMatches(string? sender, string claimed) => !string.IsNullOrEmpty(sender) && NamesMatch(sender, claimed);
    private static bool NamesMatch(string stored, string claimed)
        => string.Equals(stored, claimed, StringComparison.Ordinal) || stored.EndsWith("." + claimed, StringComparison.Ordinal) || claimed.EndsWith("." + stored, StringComparison.Ordinal);
    private static SourceLocation? ProjectLocation(AnalysisResult r, ProjectInfo p) => SourceLocation.FromLine(p.FilePath, r.RootPath, 1, 1);
    private static string StripGenericArguments(string t) { var i = t.IndexOf('<'); return i > 0 ? t[..i].Trim() : t; }
    private static bool ServiceCallEdgeMatches(ServiceCallEdge e, string claimed) {
        if (NamesMatch(e.To, claimed) || NamesMatch(e.Via, claimed) || string.Equals(e.Method, claimed, StringComparison.Ordinal)) return true;
        var dot = claimed.LastIndexOf('.');
        if (dot <= 0 || dot >= claimed.Length - 1) return false;
        var t = claimed[..dot];
        return string.Equals(e.Method, claimed[(dot + 1)..], StringComparison.Ordinal) && (NamesMatch(e.To, t) || NamesMatch(e.Via, t));
    }
    private static bool HasAmbiguousServiceResolution(AnalysisResult r, IReadOnlyList<string> deps) => deps.Count > 0 && r.ServiceResolutions.Count > 0 &&
           deps.Any(dep => { var b = StripGenericArguments(dep); return r.ServiceResolutions.Any(sr => (sr.IsAmbiguous || sr.Implementation is null) && (NamesMatch(sr.InterfaceName, b) || NamesMatch(sr.Interface, dep))); });
    private static string ProjectBaseName(string name) {
        var norm = name.Replace('\\', '/').Trim();
        if (norm.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return Path.GetFileNameWithoutExtension(norm);
        var slash = norm.LastIndexOf('/');
        return slash >= 0 ? norm[(slash + 1)..] : norm;
    }
    private static bool ConditionalReferenceMatches(ConditionalProjectReference cr, string claimed, string targetBase)
        => (!string.IsNullOrWhiteSpace(cr.ResolvedProjectName) &&
            (string.Equals(cr.ResolvedProjectName, claimed, StringComparison.OrdinalIgnoreCase) || string.Equals(cr.ResolvedProjectName, targetBase, StringComparison.OrdinalIgnoreCase))) ||
           IncludeMatchesProject(cr.Include, claimed, targetBase);
    private static bool IncludeMatchesProject(string include, string claimed, string targetBase) {
        var ni = include.Replace('\\', '/').Trim();
        return string.Equals(ni, claimed.Replace('\\', '/').Trim(), StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.GetFileName(ni), claimed, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.GetFileNameWithoutExtension(ni), targetBase, StringComparison.OrdinalIgnoreCase);
    }
    private static bool TouchedEntityMatches(string label, string claimed) {
        if (string.Equals(label, claimed, StringComparison.OrdinalIgnoreCase)) return true;
        var extracted = AgentReportGenerator.EntityNameFromLabel(label);
        return NamesMatch(extracted, claimed) || string.Equals(extracted, claimed, StringComparison.OrdinalIgnoreCase);
    }
    private static bool TestReferenceMatchesFilter(TestMethodReference r, string filter) {
        if (string.Equals(r.ProjectName, filter, StringComparison.OrdinalIgnoreCase) || NamesMatch(r.ClassName, filter)) return true;
        var dot = filter.LastIndexOf('.');
        return dot > 0 && dot < filter.Length - 1 && NamesMatch(r.ClassName, filter[..dot]) && string.Equals(r.MethodName, filter[(dot + 1)..], StringComparison.Ordinal);
    }
    private static (Match Outcome, string? Key) ResolveServiceEffectKeyResult(AnalysisResult r, string subject) {
        if (r.ServiceClassEffects.ContainsKey(subject)) return (Match.Found, subject);
        var ciFull = r.ServiceClassEffects.Keys.Where(k => string.Equals(k, subject, StringComparison.OrdinalIgnoreCase)).ToList();
        if (ciFull.Count == 1) return (Match.Found, ciFull[0]);
        if (ciFull.Count > 1) return (Match.Ambiguous, null);
        var simple = r.ServiceClassEffects.Keys.Where(k => string.Equals(CSharpScanner.SimpleName(k), subject, StringComparison.OrdinalIgnoreCase)).ToList();
        return simple.Count == 1 ? (Match.Found, simple[0]) : ((Match, string?))(simple.Count > 1 ? (Match.Ambiguous, null) : (Match.Absent, null));
    }
    private static bool DataStoreMatchesClaim(DataStoreInfo s, string claimed) => string.Equals(s.Name, claimed, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(s.Technology, claimed, StringComparison.OrdinalIgnoreCase) ||
           (!string.IsNullOrWhiteSpace(s.Provider) && string.Equals(s.Provider, claimed, StringComparison.OrdinalIgnoreCase)) || NamesMatch(s.Name, claimed);
    private static (Match Outcome, SystemEntrypointInfo? Entrypoint) ResolveEntrypoint(AnalysisResult result, string subject) {
        var eps = result.SystemEntrypoints;
        if (eps.Count == 0) return (Match.Absent, null);
        var exact = eps.Where(e => string.Equals(e.Name, subject, StringComparison.OrdinalIgnoreCase) || string.Equals(e.RouteOrTrigger, subject, StringComparison.OrdinalIgnoreCase) || string.Equals(e.DisplayLabel, subject, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return (Match.Found, exact[0]);
        if (exact.Count > 1) return (Match.Ambiguous, null);
        var dotSubject = "." + subject;
        var suffix = eps.Where(e => e.Name.EndsWith(dotSubject, StringComparison.OrdinalIgnoreCase) || e.RouteOrTrigger.EndsWith(dotSubject, StringComparison.OrdinalIgnoreCase)).ToList();
        return suffix.Count == 1 ? (Match.Found, suffix[0]) : ((Match, SystemEntrypointInfo?))(suffix.Count > 1 ? (Match.Ambiguous, null) : (Match.Absent, null));
    }
    private static ClaimCheck MissingObject(string subject, ClaimRelation spec, string? claimed)
        => NotDeterminable(subject, spec.Display, claimed, "invalid claim", "relation requires an object.");
    private static ClaimCheck UnresolvedDispatch(string subject, ClaimRelation spec, string? claimed, int count, string actionNoun, string evidenceLine)
        => NotDeterminable(subject, spec.Display, claimed, "unresolved dispatch (runtime-typed send)", $"the scan holds {count} unresolved dispatch call site(s), so {actionNoun} cannot be guaranteed.", evidenceLine);
    private static ClaimCheck AmbiguousEntrypointSubject(string subject, ClaimRelation spec, string? claimed)
        => NotDeterminable(subject, spec.Display, claimed, "could not resolve", $"subject name \"{subject}\" matches more than one entrypoint shape in the scan model; qualify it with class.method or route.", "ambiguous subject — no fact can be proven or refuted");
    private static ClaimCheck AmbiguousObject(string subject, ClaimRelation spec, string? claimed, string kindLabel)
        => NotDeterminable(subject, spec.Display, claimed, "could not resolve", $"{kindLabel} name \"{claimed}\" matches more than one {kindLabel} shape in the scan model; qualify it with its full type name.", $"ambiguous {kindLabel} — no fact can be proven or refuted");
    private static string EdgeList(IReadOnlyList<DispatchCallSite> sites) => sites.Count == 0 ? "no resolved dispatch call sites target this shape"
        : $"resolved dispatch sites: {string.Join("; ", sites.Take(3).Select(s => $"`{s.SenderFullName ?? "?"}` at {Loc(s.Location, true)}"))}";
    private static string DescribeOutcome(Match outcome) => outcome switch { Match.Found => "1 match", Match.Ambiguous => "2 or more matches", _ => "no match" };
    private static string FormatList(IReadOnlyList<string> items) => items.Count == 0 ? "none" : string.Join(", ", items.Take(AgentReportGenerator.MaxListItems).Select(x => $"`{x}`"));
    private static ClaimCheck Decide(ClaimRelation spec, string subject, string? claimed, bool factPresent, string basis, params string[] evidence)
        => factPresent ^ spec.IsAbsence ? Supported(subject, spec, claimed, basis, evidence) : NotSupported(subject, spec, claimed, basis, evidence);
    private static ClaimCheck Supported(string subject, ClaimRelation spec, string? claimed, string basis, params string[] evidence)
        => new(ClaimVerdict.Supported, subject, spec.Display, claimed, basis, Clean(evidence), null, null);
    private static ClaimCheck NotSupported(string subject, ClaimRelation spec, string? claimed, string basis, params string[] evidence)
        => new(ClaimVerdict.NotSupported, subject, spec.Display, claimed, basis, Clean(evidence), null, null);
    private static ClaimCheck NotDeterminable(string subject, string relation, string? claimed, string reason, string detail, params string[] evidence)
        => new(ClaimVerdict.NotDeterminable, subject, relation, claimed, "not determinable", Clean(evidence), reason, detail);
    private static IReadOnlyList<string> Clean(IEnumerable<string> evidence) => evidence.Where(e => !string.IsNullOrEmpty(e)).ToList();
    private static string Loc(SourceLocation? loc, bool plain = false) => loc is null ? "" : plain ? $"{loc.File}:{loc.Line}" : $" (`{loc.File}:{loc.Line}`)";
    internal static string Format(ClaimCheck check) {
        var sb = new StringBuilder();
        sb.Append("verdict: ").AppendLine(check.Verdict switch { ClaimVerdict.Supported => "supported", ClaimVerdict.NotSupported => "not supported", _ => "not determinable" });
        sb.Append("claim: subject=\"").Append(check.Subject).Append("\" relation=\"").Append(check.Relation).Append("\" object=").AppendLine(check.Object is null ? "(none)" : $"\"{check.Object}\"");
        if (check.Verdict == ClaimVerdict.NotDeterminable) {
            sb.Append("reason: ").AppendLine(check.Reason ?? "not determinable");
            sb.Append("detail: ").AppendLine(check.Detail ?? "");
        } else
            sb.Append("basis: ").AppendLine(check.Basis);
        sb.Append("evidence: ").Append(check.Evidence.Count).AppendLine(" fact(s)");
        foreach (var line in check.Evidence) sb.Append("- ").AppendLine(line);
        return sb.ToString();
    }

    private sealed class ClaimModelIndex {
        private readonly int _stamp;
        internal AnalysisResult Result { get; } internal bool ScanComplete { get; }
        internal bool HasEfUnresolved { get; } internal int HandlerToDbContextEdgeCount { get; }
        internal IReadOnlyList<UnresolvedDispatch> ProdUnresolved { get; }
        internal int ProdUnresolvedCount => ProdUnresolved.Count;
        internal Dictionary<string, ServiceClassEffect> ServiceEffectsBySimple { get; }
        internal Dictionary<string, List<ServiceCallEdge>> ServiceCallsByFrom { get; }
        private readonly Dictionary<string, List<Shape>> _shapesByKindFull = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Shape>> _shapesByKindSimple = new(StringComparer.Ordinal); private readonly List<Shape> _projectShapes = [];
        private readonly Dictionary<string, List<CqrsRequest>> _reqFull = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<CqrsRequest>> _reqSimple = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<HandlerInfo>> _handlerFull = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<HandlerInfo>> _handlerSimple = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<NotificationHandlerInfo>> _nhFull = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<NotificationHandlerInfo>> _nhSimple = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ProjectInfo>> _projName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _dbContextSimpleCounts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<FlowEdge>> _flowDbBySimpleFrom = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ResolvedEdge>> _resolvedDbBySimpleFrom = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ServiceCallEdge>> _svcBySimpleFrom = new(StringComparer.Ordinal);
        private readonly Dictionary<(DispatchTargetKind Kind, string SimpleTarget), List<DispatchCallSite>> _dispatchBySimple = [];
        private ClaimModelIndex(AnalysisResult r, int stamp) {
            Result = r;
            _stamp = stamp;
            ScanComplete = !r.Diagnostics.Any(d => d.Severity == AnalysisDiagnosticSeverity.Error);
            HasEfUnresolved = r.Diagnostics.Any(d => string.Equals(d.Code, AnalysisResult.EfEntityUnresolvedCode, StringComparison.Ordinal));
            ProdUnresolved = r.UnresolvedDispatches.Where(u => !u.IsTestProject).ToList();
            ServiceEffectsBySimple = r.ServiceClassEffects.GroupBy(kv => CSharpScanner.SimpleName(kv.Key), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Value, StringComparer.OrdinalIgnoreCase);
            ServiceCallsByFrom = r.ServiceCallEdges.GroupBy(e => e.From, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var flowDbCount = 0;
            foreach (var e in r.FlowEdges)
                if (e.Kind == FlowEdgeKind.HandlerToDbContext)
                { flowDbCount++; AddList(_flowDbBySimpleFrom, CSharpScanner.SimpleName(e.From), e); }
            HandlerToDbContextEdgeCount = flowDbCount;
            foreach (var e in r.ResolvedEdges)
                if (e.Kind == FlowEdgeKind.HandlerToDbContextResolved) AddList(_resolvedDbBySimpleFrom, CSharpScanner.SimpleName(e.From), e);
            foreach (var e in r.ServiceCallEdges) AddList(_svcBySimpleFrom, CSharpScanner.SimpleName(e.From), e);
            foreach (var d in r.DispatchCallSites) {
                var key = (d.TargetKind, CSharpScanner.SimpleName(d.TargetFullName));
                if (!_dispatchBySimple.TryGetValue(key, out var list)) _dispatchBySimple[key] = list = [];
                list.Add(d);
            }
            void AddShape(string kind, string name, string fullName, string? project, SourceLocation? loc) {
                var s = new Shape(kind, name, fullName, project, loc);
                AddList(_shapesByKindFull, kind + "\0" + fullName, s);
                AddList(_shapesByKindSimple, kind + "\0" + name, s);
                if (kind == "project") _projectShapes.Add(s);
            }
            foreach (var x in r.Requests) { AddShape("request", x.Name, x.FullName, x.ProjectName, x.Location); AddList(_reqFull, x.FullName, x); AddList(_reqSimple, x.Name, x); }
            var seenH = new HashSet<(string Full, string Project, string File, int Line)>();
            foreach (var x in r.Handlers) {
                if (!seenH.Add((x.FullName, x.ProjectName ?? "", x.Location?.File ?? "", x.Location?.Line ?? 0))) continue;
                AddShape("handler", x.Name, x.FullName, x.ProjectName, x.Location);
                AddList(_handlerFull, x.FullName, x);
                AddList(_handlerSimple, x.Name, x);
            }
            var seenNh = new HashSet<(string Full, string Project, string File, int Line)>();
            foreach (var x in r.NotificationHandlers) {
                if (!seenNh.Add((x.FullName, x.ProjectName ?? "", x.Location?.File ?? "", x.Location?.Line ?? 0))) continue;
                AddShape("notification handler", x.Name, x.FullName, x.ProjectName, x.Location);
                AddList(_nhFull, x.FullName, x);
                AddList(_nhSimple, x.Name, x);
            }
            foreach (var x in r.Validators) AddShape("validator", x.Name, x.FullName, x.ProjectName, x.Location);
            foreach (var x in r.Behaviors) AddShape("behavior", x.Name, x.Name, x.ProjectName, x.Location);
            foreach (var x in r.DbContexts) {
                AddShape("DbContext", x.Name, x.FullName, x.ProjectName, x.Location);
                _dbContextSimpleCounts[x.Name] = _dbContextSimpleCounts.TryGetValue(x.Name, out var c) ? c + 1 : 1;
            }
            foreach (var x in r.Notifications) AddShape("notification", x.Name, x.FullName, x.ProjectName, x.Location);
            foreach (var p in r.Projects) { AddShape("project", p.Name, p.Name, p.Name, ProjectLocation(r, p)); AddList(_projName, p.Name, p); }
            var seenEntity = new HashSet<string>(StringComparer.Ordinal);
            var seenEntityFull = new HashSet<string>(StringComparer.Ordinal);
            foreach (var d in r.DbContexts) {
                foreach (var e in d.Entities) {
                    if (seenEntityFull.Add(e.FullName)) AddShape("entity", e.Name, e.FullName, e.ProjectName ?? d.ProjectName, e.Location);
                    seenEntity.Add(e.Name);
                }
                foreach (var s in d.DbSets) {
                    var simple = CSharpScanner.SimpleName(s.Entity);
                    if (seenEntity.Add(simple) && seenEntityFull.Add(s.EntityFullName ?? simple))
                        AddShape("entity", simple, s.EntityFullName ?? simple, d.ProjectName, d.Location);
                }
            }
        }
        internal IEnumerable<FlowEdge> FindFlowDbEdges(string fromName) => _flowDbBySimpleFrom.TryGetValue(CSharpScanner.SimpleName(fromName), out var list)
                ? list.Where(e => NamesMatch(e.From, fromName)) : [];
        internal IEnumerable<ResolvedEdge> FindResolvedDbEdges(string fromName)
            => _resolvedDbBySimpleFrom.TryGetValue(CSharpScanner.SimpleName(fromName), out var list) ? list.Where(e => NamesMatch(e.From, fromName)) : [];
        internal IEnumerable<ServiceCallEdge> FindServiceCallsFrom(string fromName)
            => _svcBySimpleFrom.TryGetValue(CSharpScanner.SimpleName(fromName), out var list) ? list.Where(e => NamesMatch(e.From, fromName)) : [];
        internal IEnumerable<DispatchCallSite> FindDispatchSites(DispatchTargetKind kind, string targetFull)
            => _dispatchBySimple.TryGetValue((kind, CSharpScanner.SimpleName(targetFull)), out var list)
                ? list.Where(s => NamesMatch(s.TargetFullName, targetFull)) : [];
        internal static ClaimModelIndex Get(AnalysisResult r) {
            var stamp = HashCode.Combine(
                HashCode.Combine(r.Requests.Count, r.Handlers.Count, r.NotificationHandlers.Count, r.Validators.Count, r.Behaviors.Count, r.DbContexts.Count, r.Notifications.Count, r.Projects.Count),
                HashCode.Combine(r.DataStores.Count, r.FlowEdges.Count, r.ResolvedEdges.Count, r.ServiceCallEdges.Count, r.IntegrationFlows.Count, r.DispatchCallSites.Count, r.SystemEntrypoints.Count, r.Checks.Count),
                HashCode.Combine(r.ServiceClassEffects.Count, r.UnresolvedDispatches.Count, r.ServiceResolutions.Count, r.Diagnostics.Count, r.CanRunStrictChecks, r.HasSourceFilters, r.RootPath));
            if (IndexCache.TryGetValue(r, out var existing) && existing._stamp == stamp) return existing;
            var created = new ClaimModelIndex(r, stamp);
            IndexCache.AddOrUpdate(r, created);
            return created;
        }
        internal Shape? FindShape(string name, params string[] kinds) => ResolveShape(name, kinds).Shape;
        internal (Match Outcome, Shape? Shape) ResolveShape(string name, params string[] kinds) {
            Shape? fullHit = null;
            var fullCount = 0;
            foreach (var k in kinds)
                if (_shapesByKindFull.TryGetValue(k + "\0" + name, out var list))
                    foreach (var s in list) { if (fullCount == 0) fullHit = s; fullCount++; }
            if (fullCount == 1) return (Match.Found, fullHit);
            if (fullCount > 1) return (Match.Ambiguous, null);
            Shape? simpleHit = null;
            var simpleCount = 0;
            foreach (var k in kinds)
                if (_shapesByKindSimple.TryGetValue(k + "\0" + name, out var list))
                    foreach (var s in list) { if (simpleCount == 0) simpleHit = s; simpleCount++; }
            return simpleCount == 1 ? (Match.Found, simpleHit) : ((Match, Shape?))(simpleCount > 1 ? (Match.Ambiguous, null) : (Match.Absent, null));
        }
        internal (Match Outcome, Shape? Shape) ResolveProjectShape(string subject) {
            var res = ResolveShape(subject, "project");
            if (res.Outcome != Match.Absent) return res;
            var ci = _projectShapes.Where(s => string.Equals(s.Name, subject, StringComparison.OrdinalIgnoreCase)).ToList();
            return ci.Count == 1 ? (Match.Found, ci[0]) : ((Match, Shape?))(ci.Count > 1 ? (Match.Ambiguous, null) : (Match.Absent, null));
        }
        internal bool IsUniqueDbContextName(string name) => _dbContextSimpleCounts.TryGetValue(name, out var c) && c == 1;
        internal (Match Outcome, CqrsRequest? Value) ResolveRequest(string name) => ResolvePair(_reqFull, _reqSimple, name);
        internal (Match Outcome, HandlerInfo? Value) ResolveHandler(string name) => ResolvePair(_handlerFull, _handlerSimple, name);
        internal (Match Outcome, NotificationHandlerInfo? Value) ResolveNotificationHandler(string name) => ResolvePair(_nhFull, _nhSimple, name);
        internal (Match Outcome, ProjectInfo? Value) ResolveProject(string name) => ResolvePair(_projName, _projName, name);
        internal CqrsRequest? FindUniqueRequest(string name) => ResolveRequest(name).Value;
        internal HandlerInfo? FindUniqueHandler(string name) => ResolveHandler(name).Value;
        internal NotificationHandlerInfo? FindUniqueNotificationHandler(string name) => ResolveNotificationHandler(name).Value;
        internal CqrsRequest? FindRequestOrdinal(string full) => _reqFull.TryGetValue(full, out var l) && l.Count > 0 ? l[0] : null;
        internal HandlerInfo? FindHandlerOrdinal(string full) => _handlerFull.TryGetValue(full, out var l) && l.Count > 0 ? l[0] : null;
        internal NotificationHandlerInfo? FindNotificationHandlerOrdinal(string full) => _nhFull.TryGetValue(full, out var l) && l.Count > 0 ? l[0] : null;
        internal ProjectInfo? FindProjectOrdinal(string name) => _projName.TryGetValue(name, out var l) && l.Count > 0 ? l[0] : null;
        private static (Match Outcome, T? Value) ResolvePair<T>(Dictionary<string, List<T>> full, Dictionary<string, List<T>> simple, string name) where T : class
        {
            if (full.TryGetValue(name, out var f)) return f.Count == 1 ? (Match.Found, f[0]) : ((Match, T?))(f.Count > 1 ? (Match.Ambiguous, null) : (Match.Absent, null));
            return simple.TryGetValue(name, out var s) ? (s.Count == 1 ? (Match.Found, s[0]) : ((Match, T?))(s.Count > 1 ? (Match.Ambiguous, null) : (Match.Absent, null))) : (Match.Absent, null);
        }
        private static void AddList<T>(Dictionary<string, List<T>> map, string key, T item) {
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            list.Add(item);
        }
    }
}

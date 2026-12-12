using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>
/// Reuse of per-file Roslyn shape facts between scans (P6.2, docs/design/incremental-rescans.md).
/// </summary>
internal sealed partial class RoslynArchitectureScanner {
    private abstract record ShapeFact;
    private sealed record NonConcreteRequestFact(string Name) : ShapeFact;
    private sealed record RequestFact(string Name, string Namespace, string[] ContainingTypes, string? ResponseType, string? ProjectName,
        string? ViaMarker, SourceLocation? Location, string? Kind) : ShapeFact;
    private sealed record NotificationFact(string Name, string Namespace, string[] ContainingTypes, string? ProjectName, string? ViaMarker,
        SourceLocation? Location) : ShapeFact;
    private sealed record OwnerFacts(string Name, string Namespace, string[] ContainingTypes, string FullName, string? ProjectName,
        SourceLocation? Location, string[] ImportedNamespaces);
    private sealed record HandlerFact(OwnerFacts Owner, string TargetName, string? TargetNamespace, string? TargetHint) : ShapeFact;
    private sealed record NotificationHandlerFact(OwnerFacts Owner, string TargetName, string? TargetNamespace, string? TargetHint) : ShapeFact;
    private sealed record ValidatorFact(OwnerFacts Owner, string TargetName, string? TargetNamespace, string? TargetHint) : ShapeFact;
    private sealed record BehaviorFact(string Key, string Name, string? ProjectName, SourceLocation? Location) : ShapeFact;
    private sealed record DbContextFact(string Name, string Namespace, string[] ContainingTypes, string? ProjectName, SourceLocation? Location,
        DbSetInfo[] DbSets) : ShapeFact;
    private sealed record UnboundCheckFact(string Name, string Namespace, int TypeParameters, string[] ContainingTypes) : ShapeFact;

    /// <summary>What one file contributes: contract names that do not bind (with the first one's location) and its shape facts.</summary>
    private sealed record FileFacts(string[] Unresolved, SourceLocation? FirstUnresolved, ShapeFact[] Facts, string? Error);

    private static readonly ConditionalWeakTable<SyntaxTree, byte[]> SkeletonHashes = new();

    /// <summary>Files whose Roslyn facts were reused since the process started (diagnostics and tests).</summary>
    internal static long ReusedFactFiles => FactSession.ReusedFiles;

    /// <summary>Unchanged files whose facts were recomputed because they name a changed declaration (diagnostics and tests).</summary>
    internal static long InvalidatedFactFiles => FactSession.InvalidatedFiles;

    /// <summary>
    /// Decides, once per scan, whether the previous scan's facts can be reused, and collects this scan's facts for the next one.
    /// <para>
    /// A file's facts come from binding its own syntax against the compilation. Binding reads other files only through their
    /// declarations (types, base lists, members and their signatures, attributes, usings, directives), never through member bodies.
    /// So when no file's declarations changed, an unchanged file binds exactly as before and its facts can be reused; only the edited
    /// files are bound again. "Declarations" is made precise by <see cref="SkeletonHash"/>: every token and directive of the file
    /// except the insides of method, constructor, operator and accessor bodies. The scan reuses facts only when the ordered list of
    /// (path, project, skeleton) for every file, the contract stubs, the root and the markers all match the previous scan, and the
    /// text-scanner declarations of each edited file (which feed <see cref="TypeHierarchy"/>) are unchanged too. Facts are keyed by the
    /// syntax tree, which is reused only for an unchanged file with unchanged injected usings.
    /// </para>
    /// </summary>
    private sealed class FactSession {
        /// <summary>What a file declares and mentions outside member bodies (see <see cref="Outline"/>).</summary>
        private sealed record FileOutline(byte[] Skeleton, string[] Declared, string[] Namespaces, HashSet<string> Mentioned, bool AffectsAllFiles);
        private sealed record State(string Root, byte[] Frame, ConditionalWeakTable<SyntaxTree, FileFacts> Facts,
            Dictionary<string, string> TextDeclarations, Dictionary<string, FileOutline> Outlines, Dictionary<string, string> Projects);
        private static readonly object Gate = new();
        private static readonly List<State> States = new();
        private static readonly ConditionalWeakTable<SyntaxTree, FileOutline> Outlines = new();
        private const int MaxRoots = 4;
        private static long _reusedFiles;
        private static long _invalidatedFiles;

        private readonly string _root;
        private readonly byte[] _frame;
        private readonly ConditionalWeakTable<SyntaxTree, FileFacts>? _previous;
        private readonly HashSet<SyntaxTree>? _invalidated;
        private readonly ConditionalWeakTable<SyntaxTree, FileFacts> _next = new();
        private readonly IReadOnlyList<(SourceFile File, SyntaxTree Tree)> _parsed;
        private readonly IReadOnlyDictionary<string, CSharpScanner.FileScan> _scans;
        private readonly Dictionary<string, string>? _previousText;
        private readonly bool _enabled;

        /// <summary>Files whose facts were reused since the process started (diagnostics and tests).</summary>
        internal static long ReusedFiles => Interlocked.Read(ref _reusedFiles);

        /// <summary>Unchanged files whose facts were recomputed because they depend on a changed declaration (diagnostics and tests).</summary>
        internal static long InvalidatedFiles => Interlocked.Read(ref _invalidatedFiles);

        private FactSession(string root, byte[] frame, bool enabled, ConditionalWeakTable<SyntaxTree, FileFacts>? previous,
            HashSet<SyntaxTree>? invalidated, Dictionary<string, string>? previousText, IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed,
            IReadOnlyDictionary<string, CSharpScanner.FileScan> scans) {
            _root = root; _frame = frame; _enabled = enabled; _previous = previous; _invalidated = invalidated; _previousText = previousText;
            _parsed = parsed; _scans = scans;
        }

        /// <summary>
        /// Starts a scan. Facts of the previous scan of the same root are offered for reuse when the frame (root, markers, the
        /// contract stubs) is the same. Added, deleted and re-projected files count as changed. A file whose declaration skeleton or text-scanner
        /// declarations changed is "changed". The names it declares, before and after the edit (types and delegates, plus the
        /// segments of a namespace that appears or disappears), are the changed names. Binding an unchanged file can only see a changed declaration by naming it, directly or
        /// through a declaration that names it (a base class, an interface, a generic argument): so every unchanged file whose
        /// skeleton mentions a changed name is recomputed, and the names it declares join the changed names, until nothing changes.
        /// A change to a <c>global using</c> or <c>extern alias</c> affects every file's lookups, so it recomputes everything.
        /// </summary>
        internal static FactSession Begin(string root, IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed, Compilation compilation,
            IReadOnlyDictionary<string, CSharpScanner.FileScan> scans, IReadOnlySet<string> markers, IReadOnlySet<string> handlerMarkers,
            IReadOnlySet<string> handlerRoots) {
            if (Analyzer.AnalysisWorkspaceCache.IsDisabled) return new FactSession(root, [], false, null, null, null, parsed, scans);
            var frame = FrameKey(root, parsed, compilation, markers, handlerMarkers, handlerRoots);
            State? previous;
            lock (Gate) previous = States.FirstOrDefault(s => PathComparer.Ordinal.Equals(s.Root, root));
            FactSession Fresh() => new(root, frame, true, null, null, null, parsed, scans);
            if (previous is null || !previous.Frame.AsSpan().SequenceEqual(frame)) return Fresh();

            var changedNames = new HashSet<string>(StringComparer.Ordinal);
            var changedNamespaces = new HashSet<string>(StringComparer.Ordinal);
            var unchanged = new List<(SyntaxTree Tree, FileOutline Outline)>();
            var present = new HashSet<string>(PathComparer.Ordinal);
            foreach (var (file, tree) in parsed) {
                var outline = Outline(tree);
                present.Add(file.Path);
                if (!previous.Outlines.TryGetValue(file.Path, out var before) ||
                    !string.Equals(previous.Projects.GetValueOrDefault(file.Path), file.ProjectName ?? "", StringComparison.Ordinal)) {
                    // A new file, or one that moved to another project: everything it declares now is a changed name.
                    if (outline.AffectsAllFiles || before?.AffectsAllFiles == true) return Fresh();
                    changedNames.UnionWith(outline.Declared);
                    if (before is not null) changedNames.UnionWith(before.Declared);
                    changedNamespaces.UnionWith(outline.Namespaces);
                    continue;
                }
                if (previous.Facts.TryGetValue(tree, out _)) { unchanged.Add((tree, outline)); continue; }
                var declarationsChanged = !before.Skeleton.AsSpan().SequenceEqual(outline.Skeleton) ||
                    !previous.TextDeclarations.TryGetValue(file.Path, out var text) ||
                    !string.Equals(text, TextDeclarations(scans, file.Path), StringComparison.Ordinal);
                if (!declarationsChanged) continue;
                if (before.AffectsAllFiles || outline.AffectsAllFiles) return Fresh();
                changedNames.UnionWith(before.Declared);
                changedNames.UnionWith(outline.Declared);
                changedNamespaces.UnionWith(before.Namespaces.Except(outline.Namespaces, StringComparer.Ordinal));
                changedNamespaces.UnionWith(outline.Namespaces.Except(before.Namespaces, StringComparer.Ordinal));
            }
            foreach (var (path, before) in previous.Outlines) {
                if (present.Contains(path)) continue;
                // A deleted file: what it declared is gone.
                if (before.AffectsAllFiles) return Fresh();
                changedNames.UnionWith(before.Declared);
                changedNamespaces.UnionWith(before.Namespaces);
            }
            if (changedNamespaces.Count > 0) {
                // A namespace that appears or disappears changes lookups of the names that spell it, unless unchanged files declare it too.
                var stillDeclared = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (_, outline) in unchanged) foreach (var ns in outline.Namespaces) foreach (var prefix in Prefixes(ns)) stillDeclared.Add(prefix);
                foreach (var ns in changedNamespaces)
                    foreach (var prefix in Prefixes(ns)) if (!stillDeclared.Contains(prefix)) changedNames.Add(prefix[(prefix.LastIndexOf('.') + 1)..]);
            }

            // Worklist over an index from each mentioned name to the unchanged files that mention it: linear in the mentions.
            var invalidated = new HashSet<SyntaxTree>();
            if (changedNames.Count > 0) {
                var mentionedBy = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                for (var i = 0; i < unchanged.Count; i++)
                    foreach (var name in unchanged[i].Outline.Mentioned) {
                        if (!mentionedBy.TryGetValue(name, out var files)) mentionedBy[name] = files = new List<int>();
                        files.Add(i);
                    }
                var pending = new Queue<string>(changedNames);
                while (pending.Count > 0) {
                    if (!mentionedBy.TryGetValue(pending.Dequeue(), out var files)) continue;
                    foreach (var i in files) {
                        if (!invalidated.Add(unchanged[i].Tree)) continue;
                        foreach (var name in unchanged[i].Outline.Declared) if (changedNames.Add(name)) pending.Enqueue(name);
                    }
                }
            }
            Interlocked.Add(ref _invalidatedFiles, invalidated.Count);
            return new FactSession(root, frame, true, previous.Facts, invalidated, previous.TextDeclarations, parsed, scans);
        }

        internal FileFacts Get(SyntaxTree tree, Func<FileFacts> compute) {
            if (_previous is not null && _invalidated?.Contains(tree) != true && _previous.TryGetValue(tree, out var reused)) {
                Interlocked.Increment(ref _reusedFiles);
                _next.AddOrUpdate(tree, reused);
                return reused;
            }
            var facts = compute();
            if (_enabled && facts.Error is null) _next.AddOrUpdate(tree, facts);
            return facts;
        }

        /// <summary>Keeps this scan's facts for the next scan of the same root.</summary>
        internal void Commit() {
            if (!_enabled) return;
            // Outlines and text declarations of 8,500 files (ABP) cost about 2 s on one core; they are pure, so compute them in parallel.
            var texts = new string[_parsed.Count];
            var fileOutlines = new FileOutline[_parsed.Count];
            void One(int i) {
                var (file, tree) = _parsed[i];
                texts[i] = _previousText is not null && _previous!.TryGetValue(tree, out _) && _previousText.TryGetValue(file.Path, out var kept)
                    ? kept : TextDeclarations(_scans, file.Path);
                fileOutlines[i] = Outline(tree);
            }
            if (_parsed.Count < 8) for (var i = 0; i < _parsed.Count; i++) One(i);
            else Parallel.For(0, _parsed.Count, One);
            var text = new Dictionary<string, string>(PathComparer.Ordinal);
            var outlines = new Dictionary<string, FileOutline>(PathComparer.Ordinal);
            var projects = new Dictionary<string, string>(PathComparer.Ordinal);
            for (var i = 0; i < _parsed.Count; i++) {
                var file = _parsed[i].File;
                projects[file.Path] = file.ProjectName ?? "";
                text[file.Path] = texts[i];
                outlines[file.Path] = fileOutlines[i];
            }
            lock (Gate) {
                States.RemoveAll(s => PathComparer.Ordinal.Equals(s.Root, _root));
                if (States.Count >= MaxRoots) States.RemoveAt(0);
                States.Add(new State(_root, _frame, _next, text, outlines, projects));
            }
        }

        private static byte[] FrameKey(string root, IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed, Compilation compilation,
            IReadOnlySet<string> markers, IReadOnlySet<string> handlerMarkers, IReadOnlySet<string> handlerRoots) {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string? value) { hash.AppendData(Encoding.UTF8.GetBytes(value ?? "\u0000")); hash.AppendData("\u001f"u8); }
            Add(root);
            foreach (var set in new[] { markers, handlerMarkers, handlerRoots }) {
                foreach (var m in set.OrderBy(x => x, StringComparer.Ordinal)) Add(m);
                Add("\u001e");
            }
            // The contract stubs and global usings the builder added; their text depends on which contracts the sources declare.
            foreach (var tree in compilation.SyntaxTrees.Skip(parsed.Count)) { Add(tree.FilePath); Add(tree.GetText().ToString()); }
            return hash.GetHashAndReset();
        }

        private static IEnumerable<string> Prefixes(string ns) {
            for (var i = ns.IndexOf('.'); i >= 0; i = ns.IndexOf('.', i + 1)) yield return ns[..i];
            yield return ns;
        }

        /// <summary>
        /// The names a file declares (types, delegates, namespaces) and every identifier its skeleton mentions, so a
        /// reference from a declaration (base list, attribute, signature, using) to a changed name is seen.
        /// </summary>
        private static FileOutline Outline(SyntaxTree tree) => Outlines.GetValue(tree, static t => {
            var root = t.GetRoot();
            var declared = new HashSet<string>(StringComparer.Ordinal);
            var namespaces = new HashSet<string>(StringComparer.Ordinal);
            var mentioned = new HashSet<string>(StringComparer.Ordinal);
            var affectsAll = false;
            var stack = new Stack<SyntaxNode>();
            stack.Push(root);
            while (stack.Count > 0) {
                var node = stack.Pop();
                if (IsMemberBody(node)) continue;
                switch (node) {
                    case BaseTypeDeclarationSyntax type: declared.Add(type.Identifier.ValueText); break;
                    case DelegateDeclarationSyntax del: declared.Add(del.Identifier.ValueText); break;
                    case BaseNamespaceDeclarationSyntax ns:
                        namespaces.Add(string.Join('.', ns.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
                            .Select(n => n.Name.ToString().Replace(" ", "", StringComparison.Ordinal))));
                        break;
                    case UsingDirectiveSyntax u when u.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword):
                    case ExternAliasDirectiveSyntax:
                        affectsAll = true; break;
                }
                foreach (var child in node.ChildNodesAndTokens()) {
                    if (child.IsNode) stack.Push(child.AsNode()!);
                    else if (child.IsKind(SyntaxKind.IdentifierToken)) mentioned.Add(child.AsToken().ValueText);
                }
            }
            return new FileOutline(SkeletonHash(t), declared.ToArray(), namespaces.ToArray(), mentioned, affectsAll);
        });

        /// <summary>The text scanner's view of a file's declarations: what <see cref="TypeHierarchy"/> and the shape facts read from it.</summary>
        private static string TextDeclarations(IReadOnlyDictionary<string, CSharpScanner.FileScan> scans, string path) {
            if (!scans.TryGetValue(path, out var scan)) return "";
            var sb = new StringBuilder();
            void Usings(List<UsingDirective> usings) { foreach (var u in usings) sb.Append(u.ToUsingDeclaration()).Append('\u001d'); sb.Append('\u001e'); }
            sb.Append(scan.Namespace).Append('\u001f');
            Usings(scan.Usings);
            foreach (var (name, bases) in scan.Interfaces.OrderBy(p => p.Key, StringComparer.Ordinal)) sb.Append(name).Append(':').AppendJoin(',', bases).Append('\u001f');
            foreach (var c in scan.Classes) {
                sb.Append("C\u001f").Append(c.Name).Append('\u001f').Append(c.Namespace).Append('\u001f').Append(c.BaseList).Append('\u001f')
                  .AppendJoin(',', c.BaseTypeNames).Append('\u001f').AppendJoin(',', c.BaseRawNames).Append('\u001f').AppendJoin(',', c.TypeParameters)
                  .Append('\u001f').AppendJoin('.', c.ContainingTypes).Append('\u001f').Append(c.IsAbstract).Append(c.IsRecord).Append('\u001f')
                  .Append(c.PrimaryConstructorParameters).Append('\u001f');
                Usings(c.Usings);
            }
            foreach (var i in scan.InterfaceDecls) {
                sb.Append("I\u001f").Append(i.Name).Append('\u001f').Append(i.Namespace).Append('\u001f').Append(i.BaseList).Append('\u001f')
                  .AppendJoin(',', i.TypeParameters).Append('\u001f').AppendJoin('.', i.ContainingTypes).Append('\u001f');
                Usings(i.Usings);
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        }
    }

    /// <summary>
    /// SHA-256 of a tree's declaration skeleton: the kind and text of every token, except that the body of a method, constructor,
    /// destructor, operator, conversion, accessor, property or indexer is replaced by a marker, plus the text of every directive in
    /// the file (directives such as <c>#nullable</c> inside a body still affect the declarations after it).
    /// </summary>
    internal static byte[] SkeletonHash(SyntaxTree tree) => SkeletonHashes.GetValue(tree, static t => {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var root = t.GetRoot();
        var stack = new Stack<SyntaxNodeOrToken>();
        stack.Push(root);
        Span<byte> kind = stackalloc byte[4];
        while (stack.Count > 0) {
            var item = stack.Pop();
            if (item.IsToken) {
                var token = item.AsToken();
                BitConverter.TryWriteBytes(kind, token.RawKind);
                hash.AppendData(kind);
                hash.AppendData(Encoding.UTF8.GetBytes(token.Text));
                hash.AppendData("\u001f"u8);
                continue;
            }
            var node = item.AsNode()!;
            if (IsMemberBody(node)) {
                hash.AppendData(node is BlockSyntax ? "\u0001{}"u8 : "\u0001=>"u8);
                continue;
            }
            var children = node.ChildNodesAndTokens();
            for (var i = children.Count - 1; i >= 0; i--) stack.Push(children[i]);
        }
        hash.AppendData("\u001e"u8);
        for (var directive = ((CSharpSyntaxNode)root).GetFirstDirective(); directive is not null; directive = directive.GetNextDirective()) { hash.AppendData(Encoding.UTF8.GetBytes(directive.ToFullString())); hash.AppendData("\u001f"u8); }
        return hash.GetHashAndReset();
    });

    private static bool IsMemberBody(SyntaxNode node) =>
        node is BlockSyntax or ArrowExpressionClauseSyntax &&
        node.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or BasePropertyDeclarationSyntax;
}

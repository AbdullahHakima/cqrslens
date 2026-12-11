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
        private sealed record State(string Root, byte[] Key, ConditionalWeakTable<SyntaxTree, FileFacts> Facts, Dictionary<string, string> TextDeclarations);
        private static readonly object Gate = new();
        private static readonly List<State> States = new();
        private const int MaxRoots = 4;
        private static long _reusedFiles;

        private readonly string _root;
        private readonly byte[] _key;
        private readonly ConditionalWeakTable<SyntaxTree, FileFacts>? _previous;
        private readonly ConditionalWeakTable<SyntaxTree, FileFacts> _next = new();
        private readonly IReadOnlyList<(SourceFile File, SyntaxTree Tree)> _parsed;
        private readonly IReadOnlyDictionary<string, CSharpScanner.FileScan> _scans;
        private readonly Dictionary<string, string>? _previousText;
        private readonly bool _enabled;

        /// <summary>Files whose facts were reused since the process started (diagnostics and tests).</summary>
        internal static long ReusedFiles => Interlocked.Read(ref _reusedFiles);

        private FactSession(string root, byte[] key, bool enabled, ConditionalWeakTable<SyntaxTree, FileFacts>? previous,
            Dictionary<string, string>? previousText, IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed,
            IReadOnlyDictionary<string, CSharpScanner.FileScan> scans) {
            _root = root; _key = key; _enabled = enabled; _previous = previous; _previousText = previousText; _parsed = parsed; _scans = scans;
        }

        internal static FactSession Begin(string root, IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed, Compilation compilation,
            IReadOnlyDictionary<string, CSharpScanner.FileScan> scans, IReadOnlySet<string> markers, IReadOnlySet<string> handlerMarkers,
            IReadOnlySet<string> handlerRoots) {
            if (Analyzer.AnalysisWorkspaceCache.IsDisabled) return new FactSession(root, [], false, null, null, parsed, scans);
            var key = SessionKey(root, parsed, compilation, markers, handlerMarkers, handlerRoots);
            State? previous;
            lock (Gate) previous = States.FirstOrDefault(s => PathComparer.Ordinal.Equals(s.Root, root));
            if (previous is null || !previous.Key.AsSpan().SequenceEqual(key)) return new FactSession(root, key, true, null, null, parsed, scans);
            // Same declarations everywhere per Roslyn; the edited files must also look the same to the text scanner's hierarchy.
            foreach (var (file, tree) in parsed) {
                if (previous.Facts.TryGetValue(tree, out _)) continue;
                if (!previous.TextDeclarations.TryGetValue(file.Path, out var before) ||
                    !string.Equals(before, TextDeclarations(scans, file.Path), StringComparison.Ordinal))
                    return new FactSession(root, key, true, null, null, parsed, scans);
            }
            return new FactSession(root, key, true, previous.Facts, previous.TextDeclarations, parsed, scans);
        }

        internal FileFacts Get(SyntaxTree tree, Func<FileFacts> compute) {
            if (_previous is not null && _previous.TryGetValue(tree, out var reused)) {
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
            var text = new Dictionary<string, string>(PathComparer.Ordinal);
            foreach (var (file, tree) in _parsed) {
                text[file.Path] = _previousText is not null && _previous!.TryGetValue(tree, out _) && _previousText.TryGetValue(file.Path, out var kept)
                    ? kept : TextDeclarations(_scans, file.Path);
            }
            lock (Gate) {
                States.RemoveAll(s => PathComparer.Ordinal.Equals(s.Root, _root));
                if (States.Count >= MaxRoots) States.RemoveAt(0);
                States.Add(new State(_root, _key, _next, text));
            }
        }

        private static byte[] SessionKey(string root, IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed, Compilation compilation,
            IReadOnlySet<string> markers, IReadOnlySet<string> handlerMarkers, IReadOnlySet<string> handlerRoots) {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Add(string? value) { hash.AppendData(Encoding.UTF8.GetBytes(value ?? "\u0000")); hash.AppendData("\u001f"u8); }
            Add(root);
            foreach (var set in new[] { markers, handlerMarkers, handlerRoots }) {
                foreach (var m in set.OrderBy(x => x, StringComparer.Ordinal)) Add(m);
                Add("\u001e");
            }
            foreach (var (file, tree) in parsed) {
                Add(file.Path); Add(file.ProjectName);
                hash.AppendData(SkeletonHash(tree));
            }
            // The contract stubs and global usings the builder added; their text depends on which contracts the sources declare.
            foreach (var tree in compilation.SyntaxTrees.Skip(parsed.Count)) { Add(tree.FilePath); Add(tree.GetText().ToString()); }
            return hash.GetHashAndReset();
        }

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

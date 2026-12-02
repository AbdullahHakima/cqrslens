using System.Diagnostics;
using System.Text;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem01_LexingScanningPropertyTests
{
    [Fact]
    public void Bug01_LongSingleLineLiteralsDoNotTriggerQuadraticBacktracking_Property()
    {
        Prop.Check("BUG-01-LongLinePropertyScan", rng =>
        {
            var litLen = rng.Int(50_000, 140_000);
            var noise = rng.StringFrom("ABCDEF0123456789 .,;[]<>?", litLen, litLen);
            var propA = rng.Ident("PropA");
            var propB = rng.Ident("PropB");
            var code = $$"""
                namespace Bench;
                public class LongContainer
                {
                    public string {{propA}} { get; set; } = "";
                    public string Payload => "{{noise}}";
                    public int {{propB}} { get; private set; }
                }
                """;
            return (code, propA, propB);
        }, input =>
        {
            var sw = Stopwatch.StartNew();
            var scan = CSharpScanner.ScanText(input.code);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Slow scan: {sw.ElapsedMilliseconds} ms");
            var cls = Assert.Single(scan.Classes, c => c.Name == "LongContainer");
            Assert.Contains(cls.Properties, p => p.Name == input.propA);
            Assert.Contains(cls.Properties, p => p.Name == input.propB);
            Assert.DoesNotContain(cls.Properties, p => p.Name.Length > 25);
        }, trials: 8);
    }

    [Fact]
    public void Bug02_AdversarialArrayBracketSequencesDoNotReDoS_Property()
    {
        Prop.Check("BUG-02-ArrayBracketReDoS", rng =>
        {
            var count = rng.Int(20, 65);
            var sb = new StringBuilder();
            sb.Append("public class BracketStress { ");
            sb.Append("int");
            for (var i = 0; i < count; i++)
                sb.Append(rng.Pick([" [] ", "[,] ", "\t[]\t"]));
            sb.Append("! ");
            var prop = rng.Ident("RealProp");
            sb.Append($"public string {prop} {{ get; set; }} = \"\"; }}");
            return (code: sb.ToString(), prop);
        }, input =>
        {
            var sw = Stopwatch.StartNew();
            var scan = CSharpScanner.ScanText(input.code);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 1000, $"ReDoS slowness: {sw.ElapsedMilliseconds} ms");
            var cls = Assert.Single(scan.Classes, c => c.Name == "BracketStress");
            Assert.Contains(cls.Properties, p => p.Name == input.prop);
        }, trials: 25);
    }

    [Fact]
    public void Bug03_BracesInsideCommentsAndLiteralsDoNotCorruptClassSpans_Property()
    {
        Prop.Check("BUG-03-BraceMaskingAndDbSetIsolation", rng =>
        {
            var count = rng.Int(2, 4);
            var sb = new StringBuilder();
            sb.AppendLine("using Microsoft.EntityFrameworkCore;");
            sb.AppendLine("namespace Demo;");
            var expected = new List<(string Ctx, string Entity)>();
            for (var i = 0; i < count; i++)
            {
                var ctx = rng.Ident($"Ctx{i}_");
                var ent = rng.Ident($"Ent{i}_");
                expected.Add((ctx, ent));
                sb.AppendLine($"public class {ctx} : DbContext");
                sb.AppendLine("{");
                var decoys = rng.Int(2, 5);
                for (var d = 0; d < decoys; d++)
                    sb.AppendLine("    " + PropertyGenerators.DecoyBracesCommentOrLiteral(rng, $"Ghost{i}_{d}"));
                sb.AppendLine($"    public DbSet<{ent}> Items{i} {{ get; set; }} = null!;");
                sb.AppendLine("}");
            }
            return (code: sb.ToString(), expected);
        }, input =>
        {
            var mask = SourceMask.Build(input.code);
            var scan = CSharpScanner.ScanText(input.code, mask);
            var result = new AnalysisResult { RootPath = "/tmp/p" };
            CSharpScanner.ApplyScan(scan, input.code, "Demo", result, "Ctx.cs", mask);

            Assert.DoesNotContain(scan.Classes, c => c.Name.StartsWith("Ghost", StringComparison.Ordinal));
            Assert.Equal(input.expected.Count, result.DbContexts.Count);
            foreach (var (ctx, ent) in input.expected)
            {
                var found = Assert.Single(result.DbContexts, c => c.Name == ctx);
                var set = Assert.Single(found.DbSets);
                Assert.Equal(ent, set.Entity);
            }
        }, trials: 25);
    }

    [Fact]
    public void Bug04_RawInterpolatedStringsNestedInterpolationsAndUnclosedQuotes_Property()
    {
        Prop.Check("BUG-04-RawStringsDeepInterpAndUnclosedLine", rng =>
        {
            var dollars = rng.Int(2, 4);
            var quotes = rng.Int(3, 5);
            var dStr = new string('$', dollars);
            var qStr = new string('"', quotes);
            var openInterp = new string('{', dollars);
            var closeInterp = new string('}', dollars);
            var realA = rng.Ident("RealCmdA");
            var realB = rng.Ident("RealCmdB");
            var depth = rng.Int(2, 12);
            var deepNest = 80;

            var sb = new StringBuilder();
            sb.AppendLine("namespace Demo;");
            sb.AppendLine("public class Holder {");
            sb.AppendLine($"    string r = {dStr}{qStr}");
            sb.AppendLine($"        {openInterp} \"\\\"\\\"\\\"\" + 1 {closeInterp}");
            sb.AppendLine($"        class FakeRawCmd : IRequest {{ }}");
            sb.AppendLine($"        {qStr};");
            sb.Append("    string deep = ");
            for (var k = 0; k < depth; k++) sb.Append("$\"{");
            sb.Append("42");
            for (var k = 0; k < depth; k++) sb.Append("}\"");
            sb.AppendLine(";");
            if (rng.Bool())
                sb.AppendLine("    // broken line with \"unclosed non-verbatim string -> ");
            else
                sb.AppendLine("    var broken = \"unclosed string before newline");
            sb.AppendLine("}");
            sb.AppendLine($"public sealed record {realA} : IRequest<int>;");
            sb.AppendLine($"public sealed record {realB} : IRequest<int>;");
            var overLimit = string.Concat(Enumerable.Repeat("$\"{", deepNest)) + "1" + string.Concat(Enumerable.Repeat("}\"", deepNest));
            return (code: sb.ToString(), realA, realB, overLimit);
        }, input =>
        {
            _ = SourceMask.Build(input.overLimit);
            var mask = SourceMask.Build(input.code);
            var scan = CSharpScanner.ScanText(input.code, mask);
            Assert.DoesNotContain(scan.Classes, c => c.Name == "FakeRawCmd");
            Assert.Contains(scan.Classes, c => c.Name == input.realA);
            Assert.Contains(scan.Classes, c => c.Name == input.realB);
        }, trials: 25);
    }

    [Fact]
    public void Bug05_InactivePreprocessorBranchesAndDirectivesAreMasked_Property()
    {
        Prop.Check("BUG-05-PreprocessorDeadBranchesMasked", rng =>
        {
            var live1 = rng.Ident("Live1_");
            var live2 = rng.Ident("Live2_");
            var dead1 = rng.Ident("Dead1_");
            var dead2 = rng.Ident("Dead2_");
            var dead3 = rng.Ident("Dead3_");
            var code = $$$"""
                namespace Demo;
                #region class {{{dead1}}} { public int Broken {
                public sealed record {{{live1}}} : IRequest<int>;
                #if false
                public sealed class {{{dead2}}} : IRequest<int> { { {
                #elif false
                public sealed class {{{dead3}}} : IRequest<int> {
                #else
                public sealed record {{{live2}}} : IRequest<int>;
                #endif
                #if true
                // active branch
                #else
                public sealed class {{{dead3}}}Alt : IRequest<int> { }
                #endif
                #endregion
                """;
            return (code, live1, live2, dead1, dead2, dead3);
        }, input =>
        {
            var mask = SourceMask.Build(input.code);
            var scan = CSharpScanner.ScanText(input.code, mask);
            Assert.Contains(scan.Classes, c => c.Name == input.live1);
            Assert.Contains(scan.Classes, c => c.Name == input.live2);
            Assert.DoesNotContain(scan.Classes, c => c.Name.StartsWith("Dead", StringComparison.Ordinal));
        }, trials: 25);
    }

    [Fact]
    public void Bug06_MultipleAndNestedBlockNamespacesAssignExactNamespaces_Property()
    {
        Prop.Check("BUG-06-NestedAndMultipleNamespaces", rng =>
        {
            var segA = rng.Ident("NsA");
            var segB = rng.Ident("NsB");
            var segC = rng.Ident("NsC");
            var cGlobal = rng.Ident("GlobalCls");
            var cA = rng.Ident("ClsA");
            var cAB = rng.Ident("ClsAB");
            var cC = rng.Ident("ClsC");
            var code = $$"""
                public sealed class {{cGlobal}} { }
                namespace {{segA}}
                {
                    public sealed class {{cA}} { }
                    namespace {{segB}}
                    {
                        public sealed class {{cAB}} { }
                    }
                }
                namespace {{segC}}
                {
                    public sealed class {{cC}} { }
                }
                """;
            return (code, segA, segB, segC, cGlobal, cA, cAB, cC);
        }, input =>
        {
            var scan = CSharpScanner.ScanText(input.code);
            Assert.Equal("", Assert.Single(scan.Classes, c => c.Name == input.cGlobal).Namespace);
            Assert.Equal(input.segA, Assert.Single(scan.Classes, c => c.Name == input.cA).Namespace);
            Assert.Equal($"{input.segA}.{input.segB}", Assert.Single(scan.Classes, c => c.Name == input.cAB).Namespace);
            Assert.Equal(input.segC, Assert.Single(scan.Classes, c => c.Name == input.cC).Namespace);
        }, trials: 30);
    }

    [Fact]
    public void Bug07_VerbatimAtEscapedIdentifiersStripAtPrefix_Property()
    {
        var keywords = new[] { "event", "object", "class", "default", "namespace", "record", "operator", "params" };
        Prop.Check("BUG-07-VerbatimIdentifiers", rng =>
        {
            var nsKw = rng.Pick(keywords);
            var clsKw = rng.Pick(keywords);
            var ns = $"App.@{nsKw}.Core";
            var code = $$"""
                namespace {{ns}};
                public sealed class @{{clsKw}} : MediatR.IRequest<int> { }
                """;
            return (code, expectedNs: $"App.{nsKw}.Core", expectedName: clsKw);
        }, input =>
        {
            var scan = CSharpScanner.ScanText(input.code);
            var cls = Assert.Single(scan.Classes);
            Assert.Equal(input.expectedNs, cls.Namespace);
            Assert.Equal(input.expectedName, cls.Name);
        }, trials: 30);
    }

    [Fact]
    public void Bug08_PrimaryConstructorClassesWithBaseArgsAndTupleGenerics_Property()
    {
        Prop.Check("BUG-08-PrimaryConstructorBaseArgs", rng =>
        {
            var cls = rng.Ident("Ctx");
            var iface = rng.Ident("ISvc");
            var defVal = $"Math.Max({rng.Int(1, 9)}, {rng.Int(10, 99)})";
            var code = $$"""
                using Microsoft.EntityFrameworkCore;
                namespace Demo;
                public class {{cls}}(string a = "{{rng.Ident("x")}}", int b = {{defVal}})
                    : DbContext(new object()), {{iface}}<(int, string)>
                {
                    public DbSet<Order> Orders => Set<Order>();
                }
                """;
            return (code, cls, iface);
        }, input =>
        {
            var scan = CSharpScanner.ScanText(input.code);
            var decl = Assert.Single(scan.Classes, c => c.Name == input.cls);
            Assert.Contains("DbContext", decl.BaseRawNames);
            Assert.Contains(input.iface, decl.BaseRawNames);
            Assert.True(CSharpSyntax.IsDbContextBase(decl.BaseList));

            var (parsedName, parsedArgs) = CSharpSyntax.ParseTypeReference($"{input.iface}<(int, string), Dictionary<string, int>>(arg1, Fn(1, 2))");
            Assert.Equal(input.iface, parsedName);
            Assert.Equal(["(int, string)", "Dictionary<string, int>"], parsedArgs);
        }, trials: 25);
    }

    [Fact]
    public void Bug09_GenericWhereConstraintsDoNotPolluteBaseList_Property()
    {
        Prop.Check("BUG-09-GenericWhereConstraints", rng =>
        {
            var cls = rng.Ident("Helper");
            var realBase = rng.Ident("IBase");
            var hasBase = rng.Bool();
            var baseClause = hasBase ? $" : {realBase}" : "";
            var code = $$"""
                namespace Demo;
                public class {{cls}}<TReq, TRes>{{baseClause}}
                    where TReq : IRequest<TRes>, new()
                    where TRes : class
                {
                }
                """;
            return (code, cls, realBase, hasBase);
        }, input =>
        {
            var scan = CSharpScanner.ScanText(input.code);
            var decl = Assert.Single(scan.Classes, c => c.Name == input.cls);
            Assert.DoesNotContain("IRequest", decl.BaseRawNames);
            if (input.hasBase)
                Assert.Equal([input.realBase], decl.BaseRawNames);
            else
                Assert.Empty(decl.BaseRawNames);
        }, trials: 25);
    }

    [Fact]
    public void Bug10_TypeDecorationsAndGenericOuterTypesParseCorrectly_Property()
    {
        Prop.Check("BUG-10-NestedGenericAndArraySuffixes", rng =>
        {
            var ns = $"{rng.Ident("N1")}.{rng.Ident("N2")}";
            var outer = rng.Ident("Outer");
            var inner = rng.Ident("Inner");
            var t1 = rng.Ident("ArgA");
            var t2 = rng.Ident("ArgB");
            var suffix = rng.Pick(["?", "[]", "[,]?", "?[]?", "[]?"]);
            var typeRef = $"{ns}.{outer}<{t1}, List<int>>.{inner}<{t1}, {t2}>{suffix}";
            return (typeRef, expectedNs: $"{ns}.{outer}", inner, t1, t2);
        }, input =>
        {
            Assert.Equal(input.inner, CSharpSyntax.UnqualifiedTypeName(input.typeRef));
            Assert.Equal(input.expectedNs, CSharpSyntax.NamespaceOfType(input.typeRef));
            var (name, args) = CSharpSyntax.ParseTypeReference(input.typeRef);
            Assert.Equal($"{input.expectedNs}.{input.inner}", name);
            Assert.Equal([input.t1, input.t2], args);
        }, trials: 40);
    }

    [Fact]
    public void Bug11_IsAbstractDeclarationIgnoresCommentsStringsAndAttributes_Property()
    {
        Prop.Check("BUG-11-IsAbstractDeclaration", rng =>
        {
            var isAbs = rng.Bool();
            var cls = rng.Ident("Decl");
            var mod = isAbs ? "public abstract" : "public sealed";
            var code = $$"""
                namespace Demo;
                // abstract comment before class
                [System.ComponentModel.Description("abstract class")]
                [MyAbstractAttr]
                {{mod}} class {{cls}} : MediatR.IRequest<int> { }
                """;
            return (code, isAbs, cls);
        }, input =>
        {
            var scan = CSharpScanner.ScanText(input.code);
            var decl = Assert.Single(scan.Classes, c => c.Name == input.cls);
            Assert.Equal(input.isAbs, decl.IsAbstract);
        }, trials: 30);
    }

    [Fact]
    public void Bug12_TypeDeclarationsIgnoreSubstringsCommentsStringsAndScaleLinearly_Property()
    {
        Prop.Check("BUG-12-WordBoundaryMaskAndContainingTypes", rng =>
        {
            var n = rng.Int(10, 40);
            var sb = new StringBuilder();
            sb.AppendLine("namespace Demo;");
            sb.AppendLine("// subclass Fake1 { }");
            sb.AppendLine("/* class Fake2 { } */");
            sb.AppendLine("public class Holder { string s = \"class Fake3 : IRequest {}\"; string subclass = \"ok\"; }");
            var names = new List<string>();
            for (var i = 0; i < n; i++)
            {
                var name = rng.Ident($"Item{i}_");
                names.Add(name);
                sb.AppendLine($"public sealed class {name} {{ public int Id {{ get; set; }} }}");
            }
            return (code: sb.ToString(), names);
        }, input =>
        {
            var sw = Stopwatch.StartNew();
            var scan = CSharpScanner.ScanText(input.code);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 500);
            Assert.DoesNotContain(scan.Classes, c => c.Name.StartsWith("Fake", StringComparison.Ordinal));
            Assert.Equal(input.names.Count + 1, scan.Classes.Count);
            foreach (var name in input.names)
                Assert.Contains(scan.Classes, c => c.Name == name);
        }, trials: 15);
    }

    [Fact]
    public void Bug13_NonRecordPrimaryCtorParamsAreNotEntityPropertiesInTextAndRoslyn_Property()
    {
        Prop.Check("BUG-13-ClassVsRecordPrimaryCtorProps", rng =>
        {
            var cls = rng.Ident("SvcEntity");
            var rec = rng.Ident("DtoRec");
            var svcParam = rng.Ident("injectedSvc");
            var recProp = rng.Ident("Title");
            var explicitProp = rng.Ident("Count");
            var code = $$"""
                using Microsoft.EntityFrameworkCore;
                namespace Demo;
                public class {{cls}}(object {{svcParam}})
                {
                    public int {{explicitProp}} { get; set; }
                }
                public record {{rec}}(string {{recProp}}, int Version);
                """;
            return (code, cls, rec, svcParam, recProp, explicitProp);
        }, input =>
        {
            var scan = CSharpScanner.ScanText(input.code);
            var c = Assert.Single(scan.Classes, x => x.Name == input.cls);
            Assert.DoesNotContain(c.Properties, p => p.Name == input.svcParam);
            Assert.Contains(c.Properties, p => p.Name == input.explicitProp);

            var r = Assert.Single(scan.Classes, x => x.Name == input.rec);
            Assert.Contains(r.Properties, p => p.Name == input.recProp && p.IsPrimaryConstructorParameter);
            Assert.Contains(r.Properties, p => p.Name == "Version" && p.IsPrimaryConstructorParameter);
        }, trials: 25);
    }

    [Fact]
    public void Bug14_CommaSeparatedAttributesAndNestedBracketsSplitCleanly_Property()
    {
        Prop.Check("BUG-14-AttributeListSplitting", rng =>
        {
            var prop = rng.Ident("Field");
            var msg = rng.Ident("hello, world");
            var code = $$"""
                namespace Demo;
                public class Entity
                {
                    [Key, Required]
                    [MaxLength(64)]
                    public string {{prop}} { get; set; } = "";
                }
                public record ParamRec([Key, Required, Custom(arr[0], Msg = "{{msg}}")] string {{prop}}Param);
                """;
            return (code, prop);
        }, input =>
        {
            var scan = CSharpScanner.ScanText(input.code);
            var cls = Assert.Single(scan.Classes, c => c.Name == "Entity");
            var prop = Assert.Single(cls.Properties, p => p.Name == input.prop);
            Assert.Equal(3, prop.Attributes.Count);
            Assert.Contains(prop.Attributes, a => a == "[Key]");
            Assert.Contains(prop.Attributes, a => a == "[Required]");
            Assert.Contains(prop.Attributes, a => a == "[MaxLength(64)]");

            var rec = Assert.Single(scan.Classes, c => c.Name == "ParamRec");
            var p2 = Assert.Single(rec.Properties, p => p.Name == $"{input.prop}Param");
            Assert.Equal(3, p2.Attributes.Count);
            Assert.Contains(p2.Attributes, a => a.StartsWith("[Custom(", StringComparison.Ordinal) && a.Contains("arr[0]", StringComparison.Ordinal));
        }, trials: 25);
    }

    [Fact]
    public void Bug15_NestedTypeIdentitiesStayDistinctAcrossOuterClasses_Property()
    {
        Prop.Check("BUG-15-NestedTypeIdentities", rng =>
        {
            var k = rng.Int(2, 4);
            var sb = new StringBuilder();
            sb.AppendLine(PropertyGenerators.CoreContracts);
            sb.AppendLine("namespace Shop.Features;");
            var outers = new List<string>();
            for (var i = 0; i < k; i++)
            {
                var outer = rng.Ident($"Feature{i}_");
                outers.Add(outer);
                sb.AppendLine($$"""
                    public static class {{outer}}
                    {
                        public sealed record Command(int Id) : MediatR.IRequest<int>;
                        public sealed class Handler : MediatR.IRequestHandler<Command, int>
                        {
                            public System.Threading.Tasks.Task<int> Handle(Command r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(r.Id);
                        }
                        public sealed class Validator : FluentValidation.AbstractValidator<Command> { }
                    }
                    """);
            }
            return (code: sb.ToString(), outers);
        }, input =>
        {
            foreach (var mode in new[] { AnalysisMode.Text, AnalysisMode.Roslyn })
            {
                using var scope = new TempSolutionScope("bug15");
                scope.Write("Shop/Shop.csproj", PropertyGenerators.BuildCsproj());
                scope.Write("Shop/Features.cs", input.code);
                var result = Analyzer.Analyze(scope.Root, mode);
                Assert.Equal(input.outers.Count, result.Requests.Count);
                Assert.Equal(input.outers.Count, result.Handlers.Count);
                Assert.Equal(input.outers.Count, result.Validators.Count);
                Assert.Equal(input.outers.Count, result.Requests.Select(r => r.FullName).Distinct(StringComparer.Ordinal).Count());
                foreach (var req in result.Requests)
                {
                    Assert.Single(req.Handlers);
                    Assert.Single(req.Validators);
                }
            }
        }, trials: 5);
    }

    [Fact]
    public void Bug16_PartialBehaviorsAndDbContextsDeduplicateAndExcludeAbstractBehaviors_Property()
    {
        Prop.Check("BUG-16-PartialAndAbstractBehaviors", rng =>
        {
            var parts = rng.Int(2, 4);
            var behName = rng.Ident("LoggingBeh");
            var absName = rng.Ident("BaseBeh");
            var ctxName = rng.Ident("AppCtx");
            var files = new List<(string path, string code)>();
            files.Add(("App/Contracts.cs", PropertyGenerators.CoreContracts));
            files.Add(("App/FakeBeh.cs", $$"""
                using MediatR;
                namespace App;
                public interface IMyIPipelineBehavior<TReq, TRes> { }
                public abstract class {{absName}}<TReq, TRes> : IPipelineBehavior<TReq, TRes> where TReq : notnull { }
                public class DecoyBeh<TReq, TRes> : IMyIPipelineBehavior<TReq, TRes> { }
                """));
            for (var i = 0; i < parts; i++)
            {
                var basePart = i == 0 ? ": IPipelineBehavior<TReq, TRes> where TReq : notnull" : "";
                var ctxBase = i == 0 ? ": Microsoft.EntityFrameworkCore.DbContext" : "";
                files.Add(($"App/Part{i}.cs", $$"""
                    using MediatR;
                    namespace App;
                    public partial class {{behName}}<TReq, TRes> {{basePart}} { }
                    public partial class {{ctxName}} {{ctxBase}} { }
                    """));
            }
            return (files, behName, absName, ctxName);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug16");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            foreach (var (p, c) in input.files)
                scope.Write(p, c);
            foreach (var mode in new[] { AnalysisMode.Text, AnalysisMode.Roslyn })
            {
                var result = Analyzer.Analyze(scope.Root, mode);
                Assert.Single(result.Behaviors, b => b.Name == input.behName);
                Assert.DoesNotContain(result.Behaviors, b => b.Name == input.absName || b.Name == "DecoyBeh");
                Assert.Single(result.DbContexts, c => c.Name == input.ctxName);
            }
        }, trials: 5);
    }

    [Fact]
    public void Bug17_SourceLocationMatchesNaiveLineColScanForAllOffsets_Property()
    {
        Prop.Check("BUG-17-SourceLocationLineColExactness", rng =>
        {
            var lines = rng.Int(1, 25);
            var sb = new StringBuilder();
            for (var i = 0; i < lines; i++)
            {
                sb.Append(rng.StringFrom("abc012 ", 0, 20));
                if (i < lines - 1)
                    sb.Append(rng.Bool() ? "\r\n" : "\n");
            }
            var text = sb.ToString();
            var idx = rng.Int(-3, text.Length + 3);
            return (text, idx);
        }, input =>
        {
            var actual = SourceLocation.Create("/repo/src/File.cs", "/repo", input.text, input.idx);
            if (input.idx < 0 || input.idx > input.text.Length)
            {
                Assert.Null(actual);
                return;
            }
            var line = 1;
            var lineStart = 0;
            for (var i = 0; i < input.idx; i++)
            {
                if (input.text[i] != '\n') continue;
                line++;
                lineStart = i + 1;
            }
            Assert.NotNull(actual);
            Assert.Equal("src/File.cs", actual!.File);
            Assert.Equal(line, actual.Line);
            Assert.Equal(input.idx - lineStart + 1, actual.Column);
        }, trials: 80);
    }
}

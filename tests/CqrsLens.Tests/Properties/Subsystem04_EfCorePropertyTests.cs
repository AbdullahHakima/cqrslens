using System.Text;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem04_EfCorePropertyTests
{
    [Fact]
    public void Bug46_DbSetAttributedStrictlyToOwningDbContextInSameFile_Property()
    {
        Prop.Check("BUG-46-MultipleDbContextsInSameFile", rng =>
        {
            var m = rng.Int(2, 4);
            var sb = new StringBuilder();
            sb.AppendLine(PropertyGenerators.CoreContracts);
            sb.AppendLine("namespace App.Data;");
            var map = new List<(string Ctx, string Ent)>();
            for (var i = 0; i < m; i++)
            {
                var ctx = rng.Ident($"Ctx{i}_");
                var ent = rng.Ident($"Ent{i}_");
                map.Add((ctx, ent));
                sb.AppendLine($"public class {ent} {{ public int Id {{ get; set; }} }}");
                sb.AppendLine($"public class {ctx} : Microsoft.EntityFrameworkCore.DbContext");
                sb.AppendLine("{");
                sb.AppendLine("    " + PropertyGenerators.DecoyBracesCommentOrLiteral(rng));
                sb.AppendLine($"    public Microsoft.EntityFrameworkCore.DbSet<{ent}> Set{i} {{ get; set; }} = null!;");
                sb.AppendLine("}");
            }
            var decoyEnt = rng.Ident("NonCtxEnt");
            sb.AppendLine($"public class {decoyEnt} {{ public int Id {{ get; set; }} }}");
            sb.AppendLine($"public class NotADbContext {{ public Microsoft.EntityFrameworkCore.DbSet<{decoyEnt}> Bad {{ get; set; }} = null!; }}");
            return (code: sb.ToString(), map);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug46");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Data.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Equal(input.map.Count, result.DbContexts.Count);
            foreach (var (ctx, ent) in input.map)
            {
                var c = Assert.Single(result.DbContexts, d => d.Name == ctx);
                Assert.Single(c.DbSets, s => s.Entity == ent);
            }
        }, trials: 8);
    }

    [Fact]
    public void Bug47_ExpressionBodiedGlobalDbSetsAndTestDbContextIsolation_Property()
    {
        Prop.Check("BUG-47-ExpressionBodiedAndTestDbSetIsolation", rng =>
        {
            var ent1 = rng.Ident("Customer");
            var ent2 = rng.Ident("Invoice");
            var prodCtx = rng.Ident("ProdDb");
            var testCtx = rng.Ident("FakeTestDb");
            return (ent1, ent2, prodCtx, testCtx);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug47");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/C.cs", PropertyGenerators.CoreContracts);
            scope.Write("App/Prod.cs", $$"""
                namespace App.Prod;
                public class {{input.ent1}} { public int Id { get; set; } }
                public class {{input.ent2}} { public int Id { get; set; } }
                public class {{input.prodCtx}} : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<{{input.ent1}}> Items1 => Set<{{input.ent1}}>();
                    public global::Microsoft.EntityFrameworkCore.DbSet<{{input.ent2}}> Items2 { get; set; } = null!;
                }
                """);
            scope.Write("App.Tests/App.Tests.csproj", PropertyGenerators.BuildCsproj(["../App/App.csproj"], ["xunit"]));
            scope.Write("App.Tests/Fake.cs", $$"""
                namespace App.Tests;
                public class {{input.ent1}} { public int Id { get; set; } }
                public class {{input.testCtx}} : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<{{input.ent1}}> FakeItems { get; set; } = null!;
                }
                """);

            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var prod = Assert.Single(result.DbContexts, d => d.Name == input.prodCtx);
            Assert.Contains(prod.DbSets, s => s.Entity == input.ent1);
            Assert.Contains(prod.DbSets, s => s.Entity == input.ent2);
            Assert.DoesNotContain(result.Diagnostics, d => d.Code == "EfEntityAmbiguous");
        }, trials: 6);
    }

    [Fact]
    public void Bug48_AnnotationsWithColonsClrValueTypesAndArrayReferenceTypes_Property()
    {
        Prop.Check("BUG-48-AnnotationsColonClrAndArrays", rng =>
        {
            var ent = rng.Ident("Doc");
            var reqClr = rng.Pick(["Int32", "Boolean", "Guid", "DateTime", "Decimal"]);
            var arrType = rng.Pick(["byte[]", "byte[]?"]);
            var colonProp = rng.Ident("Code");
            var clrProp = rng.Ident("Count");
            var blobProp = rng.Ident("Blob");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public class {{ent}}
                {
                    public int Id { get; set; }
                    [property: Required(ErrorMessage = "a:b:c")]
                    public string? {{colonProp}} { get; set; }
                    public {{reqClr}} {{clrProp}} { get; set; }
                    public {{arrType}} {{blobProp}} { get; set; } = default!;
                }
                public class Ctx : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<{{ent}}> Docs { get; set; } = null!;
                }
                """;
            return (code, ent, colonProp, clrProp, blobProp);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug48");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Doc.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var ctx = Assert.Single(result.DbContexts);
            var entity = Assert.Single(ctx.Entities, e => e.Name == input.ent);
            Assert.True(Assert.Single(entity.Properties, p => p.Name == input.colonProp).IsRequired);
            Assert.True(Assert.Single(entity.Properties, p => p.Name == input.clrProp).IsRequired);
            Assert.False(Assert.Single(entity.Properties, p => p.Name == input.blobProp).IsRequired);
        }, trials: 8);
    }

    [Fact]
    public void Bug49_ExplicitRequiredAndFluentIsRequiredOverrideNullableQuestionMark_Property()
    {
        Prop.Check("BUG-49-ExplicitRequiredOverridesNullable", rng =>
        {
            var ent = rng.Ident("Profile");
            var pAttrNullable = rng.Ident("AnnotatedStr");
            var pFluentReq = rng.Ident("FluentReqStr");
            var pFluentOpt = rng.Ident("FluentOptInt");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public class ParentItem { public int Id { get; set; } }
                public class {{ent}}
                {
                    public int Id { get; set; }
                    [Required]
                    public string? {{pAttrNullable}} { get; set; }
                    public string? {{pFluentReq}} { get; set; }
                    public ParentItem? Parent { get; set; }
                }
                public class AppCtx : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<{{ent}}> Profiles { get; set; } = null!;
                    public Microsoft.EntityFrameworkCore.DbSet<ParentItem> Parents { get; set; } = null!;
                    protected void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder mb)
                    {
                        mb.Entity<{{ent}}>(b =>
                        {
                            b.HasKey(x => x.Id);
                            b.HasOne(x => x.Parent).WithOne().IsRequired(false);
                        });
                    }
                }
                """;
            return (code, ent, pAttrNullable, pFluentReq, pFluentOpt);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug49");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Model.cs", input.code);
            foreach (var mode in new[] { AnalysisMode.Text, AnalysisMode.Roslyn })
            {
                var result = Analyzer.Analyze(scope.Root, mode);
                var ctx = Assert.Single(result.DbContexts);
                var entity = Assert.Single(ctx.Entities, e => e.Name == input.ent);
                Assert.True(Assert.Single(entity.Properties, p => p.Name == input.pAttrNullable).IsRequired);
                Assert.Contains(ctx.Relationships, r => r.DependentEntity.EndsWith("ParentItem", StringComparison.Ordinal) && !r.IsRequired);
            }
        }, trials: 4);
    }

    [Fact]
    public void Bug50_TransitiveDbContextOnModelCreatingIgnoresBaseCallSemicolonsAndComments_Property()
    {
        Prop.Check("BUG-50-TransitiveOnModelCreatingBody", rng =>
        {
            var keyProp = rng.Ident("KeyCode");
            var ctx = rng.Ident("LeafCtx");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public class Item { public string {{keyProp}} { get; set; } = ""; }
                public abstract class MidCtx : Microsoft.EntityFrameworkCore.DbContext { }
                public class {{ctx}} : MidCtx
                {
                    public Microsoft.EntityFrameworkCore.DbSet<Item> Items { get; set; } = null!;
                    protected void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder mb)
                    // { decoy brace before body
                    {
                        mb.Entity<Item>(b => { b.HasKey(x => x.{{keyProp}}); });
                    }
                }
                """;
            return (code, ctx, keyProp);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug50");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Ctx.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var ctx = Assert.Single(result.DbContexts, d => d.Name == input.ctx);
            var ent = Assert.Single(ctx.Entities, e => e.Name == "Item");
            Assert.True(Assert.Single(ent.Properties, p => p.Name == input.keyProp).IsKey);
        }, trials: 8);
    }

    [Fact]
    public void Bug51_FluentBlockLambdasCompositeKeysAndNestedParensParseAllKeys_Property()
    {
        Prop.Check("BUG-51-FluentCompositeKeysAndBlockLambda", rng =>
        {
            var kCount = rng.Int(2, 4);
            var keys = Enumerable.Range(0, kCount).Select(i => rng.Ident($"K{i}_")).ToList();
            var useStringArgs = rng.Bool();
            var keyExpr = useStringArgs
                ? string.Join(", ", keys.Select(k => $"\"{k}\""))
                : $"x => new {{ {string.Join(", ", keys.Select(k => $"x.{k}"))} }}";
            var props = string.Join("\n    ", keys.Select(k => $"public string {k} {{ get; set; }} = \"\";"));
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public class JoinRow
                {
                    {{props}}
                }
                public class Ctx : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<JoinRow> Rows { get; set; } = null!;
                    protected void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder mb)
                    {
                        mb.Entity<JoinRow>(b =>
                        {
                            b.Property("{{keys[0]}}").IsRequired(true);
                            b.HasKey({{keyExpr}});
                        });
                    }
                }
                """;
            return (code, keys);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug51");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Model.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var ent = Assert.Single(Assert.Single(result.DbContexts).Entities, e => e.Name == "JoinRow");
            foreach (var k in input.keys)
                Assert.True(Assert.Single(ent.Properties, p => p.Name == k).IsKey);
        }, trials: 10);
    }

    [Fact]
    public void Bug52_MultipleDistinctSelfForeignKeysEmitSeparateRelationshipsWithoutFalseCollision_Property()
    {
        Prop.Check("BUG-52-DistinctSelfForeignKeys", rng =>
        {
            var count = rng.Int(2, 4);
            var navs = Enumerable.Range(0, count).Select(i => rng.Ident($"User{i}_")).ToList();
            var sb = new StringBuilder();
            sb.AppendLine(PropertyGenerators.CoreContracts);
            sb.AppendLine("namespace App;");
            sb.AppendLine("public class AuditDoc {");
            sb.AppendLine("    public int Id { get; set; }");
            foreach (var n in navs)
            {
                sb.AppendLine($"    public int? {n}Id {{ get; set; }}");
                sb.AppendLine($"    public AppUser? {n} {{ get; set; }}");
            }
            sb.AppendLine("}");
            sb.AppendLine("public class AppUser { public int Id { get; set; } }");
            sb.AppendLine("public class AppDb : Microsoft.EntityFrameworkCore.DbContext {");
            sb.AppendLine("    public Microsoft.EntityFrameworkCore.DbSet<AuditDoc> Docs { get; set; } = null!;");
            sb.AppendLine("    public Microsoft.EntityFrameworkCore.DbSet<AppUser> Users { get; set; } = null!;");
            sb.AppendLine("}");
            return (code: sb.ToString(), navs);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug52");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/SelfFk.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var db = Assert.Single(result.DbContexts);
            Assert.Equal(input.navs.Count, db.Relationships.Count);
            foreach (var n in input.navs)
                Assert.Contains(db.Relationships, r => r.ForeignKey == $"{n}Id");
        }, trials: 8);
    }
}

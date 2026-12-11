using Xunit;
using static CqrsLens.Tests.EfModel.EfModelTestSupport;

namespace CqrsLens.Tests.EfModel;

/// <summary>Issue #6: property shapes that EF Core maps but the text scanner used to miss (found on eShop and jt-clean).</summary>
public sealed class EfPropertyShapeTests
{
    /// <summary>eShop's <c>Entity</c> base declares <c>Id</c> with accessor bodies; jt-clean's <c>TodoItem.Done</c> has a setter body.</summary>
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void PropertiesWithAccessorBodies_AreMapped(AnalysisMode mode)
    {
        var context = ScanSingleContext(mode, "ef-accessor-bodies", """
            using Microsoft.EntityFrameworkCore;
            namespace App;
            public abstract class Entity
            {
                int _id;
                public virtual int Id
                {
                    get { return _id; }
                    protected set { _id = value; }
                }
            }
            public class TodoItem : Entity
            {
                private bool _done;
                public bool Done
                {
                    get => _done;
                    set { if (value && !_done) { Completed = true; } _done = value; }
                }
                public bool Completed { get; private set; }
                public string Computed { get { return "x"; } }
            }
            public class AppDbContext : DbContext { public DbSet<TodoItem> Items { get; set; } = null!; }
            """);

        var item = Entity(context, "TodoItem");
        Assert.Equal(["Id", "Completed", "Done"], PropertyNames(item));
        Assert.True(item.Properties[0].IsKey);
    }
}

using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// P6.3: a domain method is followed only when the receiver's type is that domain class, in both modes; when the type cannot be known
/// the call is not followed. Design: docs/design/failure-paths-2.md §3.
/// </summary>
public sealed class DomainCallMatchingTests
{
    private static List<(string Failure, string Origin, string? Via)> Paths(AnalysisResult result, string request) =>
        Assert.Single(result.Requests, r => r.Name == request).FailurePaths.Select(f => (f.Failure, f.Origin, f.Via)).ToList();

    private static HardeningFixture Solution(string name, string handlers) => new HardeningFixture(name)
        .Project("Domain")
        .File("Domain/Order.cs", """
            namespace Shop.Domain;
            public class Entity { public void Touch() => throw new EntityTouchedException(); }
            public sealed class Order : Entity
            {
                public void Ship() => throw new OrderNotPayableException();
                public void Archive() => throw new OrderArchiveException();
                public static Order Create(int id) => id < 0 ? throw new InvalidOrderIdException() : new Order();
            }
            public sealed class Shipment { public void Archive() => throw new ShipmentArchiveException(); }
            public interface IOrderRepository { System.Threading.Tasks.Task<Order> GetAsync(int id); }
            public sealed class EntityTouchedException : System.Exception { }
            public sealed class OrderNotPayableException : System.Exception { }
            public sealed class OrderArchiveException : System.Exception { }
            public sealed class InvalidOrderIdException : System.Exception { }
            public sealed class ShipmentArchiveException : System.Exception { }
            """)
        .Project("App", extraItems: """<ProjectReference Include="../Domain/Domain.csproj" />""")
        .File("App/Services.cs", """
            namespace App;
            public interface IShippingService { System.Threading.Tasks.Task Ship(int id); }
            public sealed class ShippingService : IShippingService
            {
                public System.Threading.Tasks.Task Ship(int id) => System.Threading.Tasks.Task.CompletedTask;
            }
            """)
        .File("App/Handlers.cs", handlers);

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void ServiceMethodWithTheSameNameAsADomainMethod_IsNotFollowedIntoTheDomain(AnalysisMode mode)
    {
        using var fx = Solution("domain-same-name", """
            using Shop.Domain;
            namespace App;
            public sealed record ShipOrderCommand(int Id) : IRequest;
            public sealed class ShipOrderHandler : IRequestHandler<ShipOrderCommand>
            {
                private readonly IShippingService _shipping;
                public ShipOrderHandler(IShippingService shipping) => _shipping = shipping;
                public async Task Handle(ShipOrderCommand request, CancellationToken ct) => await _shipping.Ship(request.Id);
            }
            public sealed record ShipNowCommand(int Id) : IRequest;
            public sealed class ShipNowHandler(IShippingService shipping) : IRequestHandler<ShipNowCommand>
            {
                public Task Handle(ShipNowCommand request, CancellationToken ct) { IShippingService local = shipping; return local.Ship(request.Id); }
            }
            """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.DoesNotContain(Paths(result, "ShipOrderCommand"), p => p.Origin == "domain");
        Assert.DoesNotContain(Paths(result, "ShipNowCommand"), p => p.Origin == "domain");
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void DomainCalls_FollowTheReceiversType_ThroughFieldsLocalsRepositoriesStaticsAndBaseClasses(AnalysisMode mode)
    {
        using var fx = Solution("domain-typed", """
            using Shop.Domain;
            namespace App;
            public sealed record ShipOrderCommand(int Id) : IRequest;
            public sealed class ShipOrderHandler(IOrderRepository orders) : IRequestHandler<ShipOrderCommand>
            {
                public async Task Handle(ShipOrderCommand request, CancellationToken ct)
                {
                    var order = await orders.GetAsync(request.Id);
                    order.Ship();
                    order.Archive(); // declared by Order and Shipment: the receiver is an Order
                    order.Touch();   // inherited from Entity
                }
            }
            public sealed record CreateOrderCommand(int Id) : IRequest;
            public sealed class CreateOrderHandler : IRequestHandler<CreateOrderCommand>
            {
                public Task Handle(CreateOrderCommand request, CancellationToken ct) { Order.Create(request.Id); return Task.CompletedTask; }
            }
            """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(
            [
                ("OrderArchiveException", "domain", "Order.Archive"),
                ("OrderNotPayableException", "domain", "Order.Ship"),
                ("EntityTouchedException", "domain", "Entity.Touch"),
            ],
            Paths(result, "ShipOrderCommand"));
        Assert.Equal([("InvalidOrderIdException", "domain", "Order.Create")], Paths(result, "CreateOrderCommand"));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void SecondLevelDomainCalls_FollowAnElementTakenFromATypedCollection(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("domain-element")
            .Project("Domain")
            .File("Domain/Basket.cs", """
                namespace Shop.Domain;
                public sealed class Basket
                {
                    private readonly List<BasketLine> _lines = new();
                    public static Basket NewDraft() => new Basket();
                    public void AddItem(int productId, int units)
                    {
                        var existing = _lines.SingleOrDefault(l => l.ProductId == productId);
                        if (existing != null) existing.AddUnits(units);
                    }
                }
                public sealed class BasketLine
                {
                    public int ProductId { get; set; }
                    public void AddUnits(int units) { if (units < 0) throw new InvalidUnitsException(); }
                }
                public sealed class InvalidUnitsException : System.Exception { }
                """)
            .Project("App", extraItems: """<ProjectReference Include="../Domain/Domain.csproj" />""")
            .File("App/Handlers.cs", """
                using Shop.Domain;
                namespace App;
                public sealed record AddItemCommand(int ProductId) : IRequest;
                public sealed class AddItemHandler : IRequestHandler<AddItemCommand>
                {
                    public Task Handle(AddItemCommand request, CancellationToken ct)
                    {
                        var basket = Basket.NewDraft();
                        foreach (var id in new[] { request.ProductId }) basket.AddItem(id, 1);
                        return Task.CompletedTask;
                    }
                }
                """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal([("InvalidUnitsException", "domain", "BasketLine.AddUnits")], Paths(result, "AddItemCommand"));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void ATypeNameDeclaredTwice_IsDecidedByTheUsingInsideTheNamespace_AsCSharpDoes(AnalysisMode mode)
    {
        using var fx = Solution("domain-using-precedence", """
            global using App.Queries;
            namespace App.Commands;
            using Shop.Domain;
            public sealed record ShipOrderCommand(int Id) : IRequest;
            public sealed class ShipOrderHandler : IRequestHandler<ShipOrderCommand>
            {
                public Task Handle(ShipOrderCommand request, CancellationToken ct) { var order = new Order(); order.Ship(); return Task.CompletedTask; }
            }
            """);
        fx.File("App/Queries.cs", "namespace App.Queries; public sealed record Order(int Id) { public void Ship() { } }");

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal([("OrderNotPayableException", "domain", "Order.Ship")], Paths(result, "ShipOrderCommand"));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void DomainCalls_WhoseReceiverTypeIsUnknown_AreNotFollowed(AnalysisMode mode)
    {
        using var fx = Solution("domain-unknown", """
            using Shop.Domain;
            namespace App;
            public sealed record ShipOrderCommand(object Payload) : IRequest;
            public sealed class ShipOrderHandler : IRequestHandler<ShipOrderCommand>
            {
                public Task Handle(ShipOrderCommand request, CancellationToken ct)
                {
                    dynamic order = request.Payload;
                    order.Ship();
                    return Task.CompletedTask;
                }
            }
            """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.DoesNotContain(Paths(result, "ShipOrderCommand"), p => p.Origin == "domain");
    }

    /// <summary>P7.3: text mode types chained receivers, LINQ projections, foreach, patterns, out var and the owner's own methods, like Roslyn.</summary>
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void DomainCalls_FollowChainsProjectionsLoopsPatternsAndOutVars(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("domain-chains")
            .Project("Domain")
            .File("Domain/Order.cs", """
                namespace Shop.Domain;
                public sealed class Customer { public void Rename() => throw new CustomerRenameException(); }
                public sealed class OrderLine { public Product Product { get; } = new(); public void Check() => throw new LineCheckException(); }
                public sealed class Product { public void Reserve() => throw new ReserveException(); }
                public abstract class Entity { protected void CheckRule() => throw new RuleException(); }
                public sealed class RuleException : System.Exception { }
                public sealed class Order : Entity
                {
                    public void Close() { this.CheckRule(); }
                    public Customer Customer { get; } = new();
                    public List<OrderLine> Lines { get; } = new();
                    public OrderLine Primary() => Lines[0];
                    public void Ship() => throw new ShipException();
                }
                public sealed class Shipment { public void Rename() => throw new WrongException(); public void Check() => throw new WrongException(); public void Reserve() => throw new WrongException(); public void Ship() => throw new WrongException(); }
                public interface IOrderRepository { System.Threading.Tasks.Task<Order> GetAsync(int id); bool TryFind(int id, out Order order); }
                public sealed class CustomerRenameException : System.Exception { }
                public sealed class LineCheckException : System.Exception { }
                public sealed class ReserveException : System.Exception { }
                public sealed class ShipException : System.Exception { }
                public sealed class WrongException : System.Exception { }
                """)
            .Project("App", extraItems: """<ProjectReference Include="../Domain/Domain.csproj" />""")
            .File("App/Handlers.cs", """
                using Shop.Domain;
                namespace App;
                public sealed record RenameCommand(int Id) : IRequest;
                public sealed class RenameHandler(IOrderRepository orders) : IRequestHandler<RenameCommand>
                {
                    public async Task Handle(RenameCommand request, CancellationToken ct)
                    {
                        (await orders.GetAsync(request.Id)).Customer.Rename();
                        (await orders.GetAsync(request.Id)).Close(); // Close calls this.CheckRule() on the base class
                    }
                }
                public sealed record CheckCommand(int Id) : IRequest;
                public sealed class CheckHandler(IOrderRepository orders) : IRequestHandler<CheckCommand>
                {
                    public async Task Handle(CheckCommand request, CancellationToken ct)
                    {
                        var order = await orders.GetAsync(request.Id);
                        foreach (var line in order.Lines) line.Check();
                        order.Lines.Select(l => l.Product).First().Reserve();
                    }
                }
                public sealed record ShipCommand(int Id, object Payload) : IRequest;
                public sealed class ShipHandler(IOrderRepository orders) : IRequestHandler<ShipCommand>
                {
                    public Task Handle(ShipCommand request, CancellationToken ct)
                    {
                        if (orders.TryFind(request.Id, out var found)) found.Ship();
                        if (request.Payload is Order typed) typed.Primary().Check();
                        Load().Customer.Rename();
                        Make().Ship();           // object: not followed
                        Pick(1).Ship();          // two declarations with different return types: not followed in text mode
                        return Task.CompletedTask;
                    }
                    private Order Load() => new Order();
                    private object Make() => new Order();
                    private Shipment Pick(int id) => new Shipment();
                    private Order Pick(string id) => new Order();
                }
                """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(
            [("CustomerRenameException", "domain", "Customer.Rename"), ("RuleException", "domain", "Entity.CheckRule")],
            Paths(result, "RenameCommand").OrderBy(p => p.Failure).ToList());
        Assert.Equal(
            [("LineCheckException", "domain", "OrderLine.Check"), ("ReserveException", "domain", "Product.Reserve")],
            Paths(result, "CheckCommand").Where(p => p.Origin == "domain").OrderBy(p => p.Failure).ToList());
        Assert.Equal(
            [("CustomerRenameException", "domain", "Customer.Rename"), ("LineCheckException", "domain", "OrderLine.Check"), ("ShipException", "domain", "Order.Ship")],
            Paths(result, "ShipCommand").Where(p => p.Origin == "domain" && p.Failure != "WrongException").OrderBy(p => p.Failure).ToList());
        // Overload resolution picks Pick(int) in Roslyn mode; text mode cannot, so it refuses rather than guess.
        var wrong = Paths(result, "ShipCommand").Where(p => p.Failure == "WrongException").ToList();
        Assert.Equal(mode == AnalysisMode.Roslyn ? [("WrongException", "domain", "Shipment.Ship")] : [], wrong);
    }
}

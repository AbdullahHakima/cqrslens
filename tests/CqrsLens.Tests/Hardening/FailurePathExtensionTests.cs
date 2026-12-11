using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>P5.3: failure paths beyond handlers. Design: docs/design/failure-paths-2.md.</summary>
public sealed class FailurePathExtensionTests
{
    private static List<(string Failure, string Kind, string Origin, string? Via, int? Status, string Source)> Paths(AnalysisResult result, string request) =>
        Assert.Single(result.Requests, r => r.Name == request).FailurePaths
            .Select(f => (f.Failure, f.Kind, f.Origin, f.Via, f.StatusCode, f.StatusSource)).ToList();

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void NonValidationBehaviors_AttachOnlyToTheRequestsTheirSourceSaysTheyApplyTo(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("failure-behaviors");
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Behaviors.cs", """
              using System.Reflection;
              namespace App;
              [AttributeUsage(AttributeTargets.Class)] public sealed class AuthorizeAttribute : Attribute { public string Roles { get; set; } = ""; }
              public sealed class ForbiddenAccessException : Exception { }
              public sealed class AuditUnavailableException : Exception { }
              public interface IAuditedCommand { }
              public sealed class AuthorizationBehaviour<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
              {
                  private readonly IUser _user;
                  public AuthorizationBehaviour(IUser user) => _user = user ?? throw new ArgumentNullException(nameof(user));
                  public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
                  {
                      var attributes = request.GetType().GetCustomAttributes<AuthorizeAttribute>();
                      if (attributes.Any())
                      {
                          if (_user.Id is null) throw new UnauthorizedAccessException();
                          if (!_user.IsAdmin) throw new ForbiddenAccessException();
                          if (_user.IsLocked) throw new ForbiddenAccessException();
                      }
                      return await next();
                  }
              }
              public sealed class AuditBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse> where TRequest : IAuditedCommand, IRequest<TResponse>
              {
                  public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
                      => DateTime.UtcNow.Year > 3000 ? throw new AuditUnavailableException() : next();
              }
              public sealed class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse> where TRequest : IRequest<TResponse>
              {
                  public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
                  {
                      ArgumentNullException.ThrowIfNull(request);
                      try { return await next(); }
                      catch (Exception) { throw; }
                  }
              }
              public interface IUser { string? Id { get; } bool IsAdmin { get; } bool IsLocked { get; } }
              """)
          .File("App/Requests.cs", """
              namespace App;
              // Authorize on the command
              [Authorize(Roles = "Admin")]
              public sealed record DeleteUserCommand(int Id) : IRequest<bool>, IAuditedCommand;
              public sealed class DeleteUserHandler : IRequestHandler<DeleteUserCommand, bool>
              { public Task<bool> Handle(DeleteUserCommand request, CancellationToken ct) => Task.FromResult(true); }

              public abstract record AuditedCommand : IAuditedCommand;
              [Serializable]
              public sealed record RenameUserCommand(int Id, string Name) : AuditedCommand, IRequest<bool>;
              public sealed class RenameUserHandler : IRequestHandler<RenameUserCommand, bool>
              { public Task<bool> Handle(RenameUserCommand request, CancellationToken ct) => Task.FromResult(true); }

              public sealed record GetUserQuery(int Id) : IRequest<string>;
              public sealed class GetUserHandler : IRequestHandler<GetUserQuery, string>
              { public Task<string> Handle(GetUserQuery request, CancellationToken ct) => Task.FromResult(""); }
              """)
          .File("App/Program.cs", """
              var builder = WebApplication.CreateBuilder(args);
              builder.Services.AddMediatR(cfg => {
                  cfg.AddOpenBehavior(typeof(App.LoggingBehavior<,>));
                  cfg.AddOpenBehavior(typeof(App.AuthorizationBehaviour<,>));
                  cfg.AddOpenBehavior(typeof(App.AuditBehavior<,>));
              });
              builder.Build().Run();
              """)
          // A separate solution in the same repository: its behavior never runs for App's requests.
          .Project("Other")
          .File("Other/OtherBehavior.cs", """
              namespace Other;
              public sealed class OtherBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
              {
                  public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct) => throw new OtherException();
              }
              public sealed class OtherException : Exception { }
              public sealed record OtherCommand : IRequest;
              public sealed class OtherHandler : IRequestHandler<OtherCommand> { public Task Handle(OtherCommand request, CancellationToken ct) => Task.CompletedTask; }
              """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(
            [
                ("UnauthorizedAccessException", "exception", "behavior", "AuthorizationBehaviour", 401, "convention"),
                ("ForbiddenAccessException", "exception", "behavior", "AuthorizationBehaviour", 403, "convention"),
                ("AuditUnavailableException", "exception", "behavior", "AuditBehavior", 500, "unmapped"),
            ],
            Paths(result, "DeleteUserCommand"));
        // Audited through its base record; not [Authorize].
        Assert.Equal([("AuditUnavailableException", "exception", "behavior", "AuditBehavior", 500, "unmapped")], Paths(result, "RenameUserCommand"));
        // Neither gated behavior applies; the logging behavior only rethrows.
        Assert.Empty(Paths(result, "GetUserQuery"));
        Assert.Equal([("OtherException", "exception", "behavior", "OtherBehavior", 500, "unmapped")], Paths(result, "OtherCommand"));
        var forbidden = result.Requests.Single(r => r.Name == "DeleteUserCommand").FailurePaths.Single(f => f.Failure == "ForbiddenAccessException");
        Assert.Equal(("App/Behaviors.cs", 17), (forbidden.Location!.File, forbidden.Location.Line));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void UnambiguousDomainCalls_AreFollowedTwoLevels_FromHandlersAndServices(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("failure-domain-depth");
        fx.Project("Domain", sdk: "Microsoft.NET.Sdk")
          .File("Domain/Order.cs", """
              namespace Shop.Domain;
              public sealed class Order
              {
                  private readonly List<OrderLine> _lines = new();
                  public void AddLine(int productId, int units)
                  {
                      var line = new OrderLine();
                      line.AddUnits(units);   // level 2
                      line.Check();           // declared twice, but `line` is an OrderLine (P6.3)
                      _lines.Add(line);
                  }
                  public void Cancel() { if (_lines.Count == 0) throw new EmptyOrderException(); }
                  public void Check() => throw new AmbiguousException();
              }
              public sealed class OrderLine
              {
                  public int Units { get; private set; }
                  public void AddUnits(int units)
                  {
                      if (units < 0) throw new InvalidUnitsException();
                      new Stock().Reserve(units); // level 3: not followed
                      Units += units;
                  }
                  public void Check() => throw new AmbiguousException();
              }
              public sealed class Stock { public void Reserve(int units) => throw new OutOfStockException(); }
              public sealed class InvalidUnitsException : Exception { }
              public sealed class EmptyOrderException : Exception { }
              public sealed class OutOfStockException : Exception { }
              public sealed class AmbiguousException : Exception { }
              """)
          .Project("App", extraItems: """<ProjectReference Include="../Domain/Domain.csproj" />""", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Orders.cs", """
              using Shop.Domain;
              namespace App;
              public sealed record AddLineCommand(int ProductId, int Units) : IRequest;
              public sealed class AddLineHandler : IRequestHandler<AddLineCommand>
              {
                  public Task Handle(AddLineCommand request, CancellationToken ct) { new Order().AddLine(request.ProductId, request.Units); return Task.CompletedTask; }
              }
              public sealed record CancelOrderCommand(int Id) : IRequest;
              public sealed class CancelOrderHandler(ICancellation cancellation) : IRequestHandler<CancelOrderCommand>
              {
                  public Task Handle(CancelOrderCommand request, CancellationToken ct) => cancellation.Execute(request.Id);
              }
              public interface ICancellation { Task Execute(int id); }
              public sealed class Cancellation : ICancellation
              {
                  public Task Execute(int id) { var order = new Order(); order.Cancel(); return Task.CompletedTask; }
              }
              """)
          .File("App/Program.cs", "var builder = WebApplication.CreateBuilder(args); builder.Services.AddScoped<ICancellation, Cancellation>(); builder.Build().Run();");

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(
            [
                ("InvalidUnitsException", "exception", "domain", "OrderLine.AddUnits", 500, "unmapped"),
                ("AmbiguousException", "exception", "domain", "OrderLine.Check", 500, "unmapped"),
            ],
            Paths(result, "AddLineCommand"));
        // Handler → service → domain.
        Assert.Equal([("EmptyOrderException", "exception", "domain", "Order.Cancel", 500, "unmapped")], Paths(result, "CancelOrderCommand"));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void DocumentedFrameworkExceptions_AreInferredOnlyFromTheirKnownCalls(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("failure-framework");
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Data.cs", """
              using Microsoft.EntityFrameworkCore;
              namespace App;
              public sealed class Item { public int Id { get; set; } public string Name { get; set; } = ""; }
              public interface IAppDb { DbSet<Item> Items { get; } Task<int> SaveChangesAsync(CancellationToken ct); }
              public sealed class AppDb : DbContext, IAppDb { public DbSet<Item> Items => Set<Item>(); }
              public interface IItemRepository { Task SaveChangesAsync(CancellationToken ct); }
              public sealed class ItemRepository : IItemRepository { public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask; }
              """)
          .File("App/Rename.cs", """
              namespace App;
              public sealed record RenameItemCommand(string Id, string Name) : IRequest;
              public sealed class RenameItemHandler(IAppDb db, FluentValidation.IValidator<RenameItemCommand> validator) : IRequestHandler<RenameItemCommand>
              {
                  public async Task Handle(RenameItemCommand request, CancellationToken ct)
                  {
                      await validator.ValidateAndThrowAsync(request, ct);
                      var item = db.Items.First(i => i.Id == int.Parse(request.Id));
                      var other = db.Items.FirstOrDefault(i => i.Name == request.Name); // OrDefault: no exception
                      // db.Items.Single();
                      item.Name = request.Name;
                      await db.SaveChangesAsync(ct);
                  }
              }
              public sealed record ArchiveItemCommand(int Id) : IRequest;
              public sealed class ArchiveItemHandler(IItemRepository items, HttpClient http) : IRequestHandler<ArchiveItemCommand>
              {
                  public async Task Handle(ArchiveItemCommand request, CancellationToken ct)
                  {
                      var response = await http.PostAsync($"/archive/{request.Id}", null, ct);
                      response.EnsureSuccessStatusCode();
                      await items.SaveChangesAsync(ct); // a repository: what it throws depends on its implementation
                  }
              }
              """)
          .File("App/Program.cs", """
              var builder = WebApplication.CreateBuilder(args);
              builder.Services.AddDbContext<App.AppDb>();
              builder.Services.AddScoped<App.IAppDb>(sp => sp.GetRequiredService<App.AppDb>());
              builder.Services.AddScoped<App.IItemRepository, App.ItemRepository>();
              builder.Build().Run();
              """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(
            [
                ("ValidationException", "framework", "handler", null, 400, "convention"),
                ("InvalidOperationException", "framework", "handler", null, 500, "unmapped"),
                ("FormatException", "framework", "handler", null, 500, "unmapped"),
                ("DbUpdateException", "framework", "handler", null, 500, "unmapped"),
                ("DbUpdateConcurrencyException", "framework", "handler", null, 409, "convention"),
            ],
            Paths(result, "RenameItemCommand"));
        Assert.Equal([("HttpRequestException", "framework", "handler", null, 500, "unmapped")], Paths(result, "ArchiveItemCommand"));
        var save = result.Requests.Single(r => r.Name == "RenameItemCommand").FailurePaths.Single(f => f.Failure == "DbUpdateException");
        Assert.Equal(("App/Rename.cs", 12), (save.Location!.File, save.Location.Line));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void EndpointsReturningErrorStatuses_AddDirectStatusPaths(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("failure-endpoint-status");
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Requests.cs", """
              namespace App;
              public sealed record GetItemQuery(int Id) : IRequest<string?>;
              public sealed class GetItemHandler : IRequestHandler<GetItemQuery, string?> { public Task<string?> Handle(GetItemQuery r, CancellationToken ct) => Task.FromResult<string?>(null); }
              public sealed record CreateItemCommand(string Name) : IRequest<int>;
              public sealed class CreateItemHandler : IRequestHandler<CreateItemCommand, int> { public Task<int> Handle(CreateItemCommand r, CancellationToken ct) => Task.FromResult(1); }
              public sealed record DeleteItemCommand(int Id) : IRequest<bool>;
              public sealed class DeleteItemHandler : IRequestHandler<DeleteItemCommand, bool> { public Task<bool> Handle(DeleteItemCommand r, CancellationToken ct) => Task.FromResult(true); }
              public sealed record RenameItemCommand(int Id, string Name) : IRequest<bool>;
              public sealed class RenameItemHandler : IRequestHandler<RenameItemCommand, bool> { public Task<bool> Handle(RenameItemCommand r, CancellationToken ct) => Task.FromResult(true); }
              public sealed record ArchiveItemCommand(int Id) : IRequest<bool>;
              public sealed class ArchiveItemHandler : IRequestHandler<ArchiveItemCommand, bool> { public Task<bool> Handle(ArchiveItemCommand r, CancellationToken ct) => Task.FromResult(true); }
              public sealed record RestoreItemCommand(int Id) : IRequest<bool>;
              public sealed class RestoreItemHandler : IRequestHandler<RestoreItemCommand, bool> { public Task<bool> Handle(RestoreItemCommand r, CancellationToken ct) => Task.FromResult(true); }
              """)
          .File("App/ItemsApi.cs", """
              namespace App;
              public static class ItemsApi
              {
                  public static void MapItems(this IEndpointRouteBuilder app)
                  {
                      app.MapGet("/items/{id}", GetItem);
                      app.MapPost("/items", async (CreateItemCommand command, ISender sender) =>
                      {
                          if (string.IsNullOrEmpty(command.Name)) return Results.BadRequest("name");
                          return Results.Ok(await sender.Send(command));
                      });
                      app.MapDelete("/items/{id}", DeleteItem);
                  }

                  public static async Task<IResult> GetItem(int id, ISender sender)
                  {
                      var item = await sender.Send(new GetItemQuery(id));
                      if (item is null) return TypedResults.NotFound();
                      return TypedResults.Ok(item);
                  }

                  public static async Task<IResult> DeleteItem(int id, ISender sender, int code)
                  {
                      if (id == 0) return TypedResults.Problem(detail: "locked", statusCode: StatusCodes.Status409Conflict);
                      if (id < 0) return TypedResults.Problem(statusCode: code);
                      if (id > 1000) return TypedResults.Problem("too large");
                      return await sender.Send(new DeleteItemCommand(id)) ? TypedResults.NoContent() : TypedResults.StatusCode(304);
                  }
              }
              """)
          .File("App/ItemsController.cs", """
              using Microsoft.AspNetCore.Mvc;
              namespace App;
              [ApiController]
              [Route("api/items")]
              public sealed class ItemsController(ISender sender) : ControllerBase
              {
                  [HttpPut("{id}")]
                  public async Task<IActionResult> Rename(int id, RenameItemCommand command)
                  {
                      if (id != command.Id) return BadRequest();
                      if (!await sender.Send(command)) return new ConflictObjectResult("stale");
                      return id > 100 ? StatusCode(503) : Ok();
                  }
              }
              """)
          .File("App/ArchiveEndpoint.cs", """
              namespace App;
              public sealed class ArchiveEndpoint(ISender sender) : FastEndpoints.EndpointWithoutRequest
              {
                  public override void Configure() { Post("/items/{id}/archive"); }
                  public override async Task HandleAsync(CancellationToken ct)
                  {
                      var id = Route<int>("id");
                      if (id == 0) ThrowError("id is required");
                      if (!await sender.Send(new ArchiveItemCommand(id), ct)) await Send.NotFoundAsync(ct);
                      if (id < 0) BadRequest(id); // a method of this class, not a controller helper
                  }
                  private static void BadRequest(int id) { }
                  private static IResult Unused() => TypedResults.Conflict(); // not reached from HandleAsync
              }
              """)
          .File("App/RestoreEndpoint.cs", """
              using Microsoft.AspNetCore.Http.HttpResults;
              namespace App;
              public sealed class RestoreEndpoint(ISender sender) : FastEndpoints.Endpoint<RestoreItemCommand, Results<Ok, NotFound<string>, ProblemHttpResult>>
              {
                  public override void Configure() { Post("/items/{id}/restore"); }
                  public override async Task<Results<Ok, NotFound<string>, ProblemHttpResult>>
                      ExecuteAsync(RestoreItemCommand request, CancellationToken ct)
                      => await sender.Send(request, ct) ? TypedResults.Ok() : TypedResults.NotFound("gone");
              }
              """)
          .File("App/Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); App.ItemsApi.MapItems(app); app.Run();");

        var result = Analyzer.Analyze(fx.Root, mode);

        string Endpoint(string request) => string.Join(" | ", result.Requests.Single(r => r.Name == request).FailurePaths
            .Where(f => f.Origin == "endpoint").Select(f => $"{f.Failure} {f.StatusCode?.ToString() ?? "?"} {f.StatusSource} {f.Kind} {f.Location!.File}:{f.Location.Line}"));
        Assert.Equal("TypedResults.NotFound 404 direct status App/ItemsApi.cs:18", Endpoint("GetItemQuery"));
        Assert.Equal("Results.BadRequest 400 direct status App/ItemsApi.cs:9", Endpoint("CreateItemCommand"));
        // A computed status is reported as unknown; Problem without one is 500; 304 is not a failure.
        Assert.Equal("TypedResults.Problem 409 direct status App/ItemsApi.cs:24 | TypedResults.Problem ? direct status App/ItemsApi.cs:25 | " +
                     "TypedResults.Problem 500 direct status App/ItemsApi.cs:26", Endpoint("DeleteItemCommand"));
        Assert.Equal("BadRequest() 400 direct status App/ItemsController.cs:10 | new ConflictObjectResult 409 direct status App/ItemsController.cs:11 | " +
                     "StatusCode() 503 direct status App/ItemsController.cs:12", Endpoint("RenameItemCommand"));
        Assert.Equal("ThrowError 400 direct status App/ArchiveEndpoint.cs:8 | Send.NotFoundAsync 404 direct status App/ArchiveEndpoint.cs:9", Endpoint("ArchiveItemCommand"));
        // A return type with generics nested two deep, on its own line.
        Assert.Equal("TypedResults.NotFound 404 direct status App/RestoreEndpoint.cs:8", Endpoint("RestoreItemCommand"));
        var notFound = result.Requests.Single(r => r.Name == "GetItemQuery").FailurePaths.Single(f => f.Origin == "endpoint");
        Assert.Equal("ItemsApi.GetItem", notFound.Via);
        var markdown = ReportGenerator.Generate(result);
        Assert.Contains("| GetItemQuery | `TypedResults.NotFound` | endpoint ItemsApi.GetItem | 404 (direct) |", markdown);
        Assert.Contains("| DeleteItemCommand | `TypedResults.Problem` | endpoint ItemsApi.DeleteItem | computed (direct) |", markdown);
    }
}

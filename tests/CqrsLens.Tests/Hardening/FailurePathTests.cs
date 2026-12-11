using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>R8: failure paths per slice, mapped to HTTP status. Design: docs/design/failure-paths.md.</summary>
public sealed class FailurePathTests
{
    private static HardeningFixture CleanArchitecture(string name)
    {
        var fx = new HardeningFixture(name);
        fx.Project("Domain", sdk: "Microsoft.NET.Sdk")
          .File("Domain/TodoList.cs", """
              namespace Shop.Domain;
              public sealed class TodoList
              {
                  public string Title { get; private set; } = "";
                  public void Rename(string title) { if (title.Length > 200) TitleTooLong(); Title = title; }
                  private static void TitleTooLong() => throw new TitleTooLongException();
                  public void Archive() => throw new ArchivedException();
              }
              public sealed class Board { public void Archive() => throw new InvalidOperationException(); }
              public sealed class TitleTooLongException : Exception { }
              public sealed class ArchivedException : Exception { }
              """)
          .Project("Application", extraItems: """<ProjectReference Include="../Domain/Domain.csproj" />""")
          .File("Application/NotFoundException.cs", "namespace Shop.Application; public class NotFoundException : Exception { } public sealed class TodoListNotFoundException : NotFoundException { }")
          .File("Application/ValidationBehaviour.cs", """
              namespace Shop.Application;
              public sealed class ValidationBehaviour<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
              {
                  public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
                      => throw new FluentValidation.ValidationException("invalid");
              }
              """)
          .File("Application/RenameTodoList.cs", """
              using Shop.Domain;
              namespace Shop.Application;
              public sealed record RenameTodoListCommand(int Id, string Title) : IRequest;
              public sealed class RenameTodoListCommandValidator : FluentValidation.AbstractValidator<RenameTodoListCommand> { }
              public sealed class RenameTodoListCommandHandler : IRequestHandler<RenameTodoListCommand>
              {
                  private readonly IRepo _repo;
                  public RenameTodoListCommandHandler(IRepo repo) => _repo = repo ?? throw new ArgumentNullException(nameof(repo));
                  public async Task Handle(RenameTodoListCommand request, CancellationToken ct)
                  {
                      var list = await _repo.Find(request.Id);
                      Guard.Against.NotFound(request.Id, list);
                      if (list.Title == "locked") throw new TodoListNotFoundException();
                      list.Rename(request.Title);
                      list.Archive(); // declared by two domain classes; `list` is a TodoList (P6.3)
                      // throw new CommentedOutException();
                      var text = "throw new InStringException()";
                  }
              }
              public interface IRepo { Task<TodoList> Find(int id); }
              """)
          .Project("Web", extraItems: """<ProjectReference Include="../Application/Application.csproj" />""", sdk: "Microsoft.NET.Sdk.Web")
          .File("Web/ProblemDetailsExceptionHandler.cs", """
              namespace Shop.Web;
              public sealed class ProblemDetailsExceptionHandler : IExceptionHandler
              {
                  public ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
                  {
                      var status = exception switch
                      {
                          FluentValidation.ValidationException => StatusCodes.Status400BadRequest,
                          Shop.Application.NotFoundException nf => StatusCodes.Status404NotFound,
                          _ => -1,
                      };
                      return ValueTask.FromResult(status > 0);
                  }
              }
              """)
          .File("Web/Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.Run();");
        return fx;
    }

    private static List<(string Failure, string Origin, string? Via, int? Status, string Source)> Paths(AnalysisResult result, string request) =>
        Assert.Single(result.Requests, r => r.Name == request).FailurePaths
            .Select(f => (f.Failure, f.Origin, f.Via, f.StatusCode, f.StatusSource)).ToList();

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void HandlerValidatorAndDomainFailures_AreMappedThroughTheExceptionHandler(AnalysisMode mode)
    {
        using var fx = CleanArchitecture("failure-clean");

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(
            [
                ("ValidationException", "validator", "RenameTodoListCommandValidator", 400, "mapped"),
                ("NotFoundException", "handler", null, 404, "mapped"),
                // Mapped through its source-declared base class.
                ("TodoListNotFoundException", "handler", null, 404, "mapped"),
                // The receiver's type picks TodoList.Archive over the other domain class's Archive (P6.3).
                ("ArchivedException", "domain", "TodoList.Archive", 500, "unmapped"),
                // Followed into the private helper; nothing maps it, so ASP.NET Core answers 500.
                ("TitleTooLongException", "domain", "TodoList.Rename", 500, "unmapped"),
            ],
            Paths(result, "RenameTodoListCommand"));
        Assert.Equal(["ValidationException:400", "NotFoundException:404"],
            result.ExceptionMappings.Select(m => $"{m.Failure}:{m.StatusCode}"));
        var notFound = result.Requests[0].FailurePaths.Single(f => f.Failure == "NotFoundException");
        Assert.Equal("Web/ProblemDetailsExceptionHandler.cs", notFound.MappingLocation?.File);
        Assert.Equal("Application/RenameTodoList.cs", notFound.Location?.File);
    }

    [Fact]
    public void FailurePaths_AppearInJsonMarkdownAgentAndMcp()
    {
        using var fx = CleanArchitecture("failure-surfaces");
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        var json = JsonNode.Parse(JsonReportGenerator.Generate(result))!;
        var path = json["requests"]![0]!["failurePaths"]![1]!;
        Assert.Equal("NotFoundException", path["failure"]!.GetValue<string>());
        Assert.Equal(404, path["statusCode"]!.GetValue<int>());
        Assert.Equal("mapped", path["statusSource"]!.GetValue<string>());
        Assert.Equal(2, json["exceptionMappings"]!.AsArray().Count);

        Assert.Contains("| RenameTodoListCommand | `NotFoundException` | handler | 404 (mapped) |", ReportGenerator.Generate(result));
        Assert.Contains("`TitleTooLongException` → 500 (unhandled) via domain TodoList.Rename", AgentReportGenerator.Generate(result, "RenameTodoList"));

        var call = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"trace_slice","arguments":{"query":"RenameTodoList","format":"json"}}}""" + "\n";
        using var stdout = new StringWriter();
        McpServer.Run(new CliOptions { Path = fx.Root, Mcp = true }, new StringReader(call), stdout, new StringWriter());
        Assert.Contains("\"failurePaths\"", stdout.ToString());
        Assert.Contains("TitleTooLongException", stdout.ToString());
    }

    [Fact]
    public void ResultPatternsAndServiceCalls_UseResultMappingsOrConventions()
    {
        using var fx = new HardeningFixture("failure-results");
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Delete.cs", """
              namespace App;
              public sealed record DeleteItemCommand(int Id) : IRequest<Result>;
              public sealed class DeleteItemHandler(IDeleteService service) : IRequestHandler<DeleteItemCommand, Result>
              {
                  public Task<Result> Handle(DeleteItemCommand request, CancellationToken ct) => service.Delete(request.Id);
              }
              public interface IDeleteService { Task<Result> Delete(int id); }
              public sealed class DeleteService : IDeleteService
              {
                  public async Task<Result> Delete(int id)
                  {
                      if (id < 0) return Result.Invalid(new ValidationError("id"));
                      if (id == 0) return Result.NotFound();
                      return Result.Success();
                  }
              }
              public sealed record ReserveCommand(int Id) : IRequest<ErrorOr<int>>;
              public sealed class ReserveHandler : IRequestHandler<ReserveCommand, ErrorOr<int>>
              {
                  public async Task<ErrorOr<int>> Handle(ReserveCommand request, CancellationToken ct) => Error.Conflict("taken");
              }
              public static class ResultExtensions
              {
                  public static IResult ToHttp(this Result result) => result.Status switch
                  {
                      ResultStatus.Ok => TypedResults.NoContent(),
                      ResultStatus.NotFound => TypedResults.NotFound(),
                      _ => TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest),
                  };
              }
              """)
          .File("App/Program.cs", "var builder = WebApplication.CreateBuilder(args); builder.Services.AddScoped<IDeleteService, DeleteService>(); builder.Build().Run();");

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal(
            [
                ("Result.Invalid", "service", "DeleteService.Delete", 400, "convention"),
                ("Result.NotFound", "service", "DeleteService.Delete", 404, "mapped"),
            ],
            Paths(result, "DeleteItemCommand"));
        Assert.Equal([("Error.Conflict", "handler", null, 409, "convention")], Paths(result, "ReserveCommand"));
    }

    [Fact]
    public void ValidationBehaviorThatWrapsFailures_IsWhatTheCallerSees()
    {
        // eShop: ValidatorBehavior throws OrderingDomainException, which nothing maps, so a validation failure is a 500.
        using var fx = new HardeningFixture("failure-eshop");
        fx.Project("Ordering", sdk: "Microsoft.NET.Sdk.Web")
          .File("Ordering/Ordering.cs", """
              namespace Ordering;
              public sealed record CancelOrderCommand(int Id) : IRequest<bool>;
              public sealed class CancelOrderCommandValidator : FluentValidation.AbstractValidator<CancelOrderCommand> { }
              public sealed class CancelOrderCommandHandler : IRequestHandler<CancelOrderCommand, bool>
              {
                  public Task<bool> Handle(CancelOrderCommand request, CancellationToken ct) => Task.FromResult(true);
              }
              public sealed class ValidatorBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
              {
                  public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
                      => throw new OrderingDomainException("Command Validation Errors", new FluentValidation.ValidationException("x"));
              }
              public sealed class OrderingDomainException(string message, Exception inner) : Exception(message, inner);
              """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal([("OrderingDomainException", "validator", "CancelOrderCommandValidator", 500, "unmapped")], Paths(result, "CancelOrderCommand"));
        Assert.Empty(result.ExceptionMappings);
    }

    [Fact]
    public void ValidationBehaviorThatReturnsErrorOr_ReportsErrorValidation()
    {
        // amantinband/clean-architecture: the behavior returns Error.Validation instead of throwing.
        using var fx = new HardeningFixture("failure-erroror-validation");
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Reminders.cs", """
              namespace App;
              public sealed record SetReminderCommand(int Id) : IRequest<ErrorOr<int>>;
              public sealed class SetReminderCommandValidator : FluentValidation.AbstractValidator<SetReminderCommand> { }
              public sealed class SetReminderCommandHandler : IRequestHandler<SetReminderCommand, ErrorOr<int>>
              {
                  public async Task<ErrorOr<int>> Handle(SetReminderCommand request, CancellationToken ct) => 1;
              }
              public sealed class ValidationBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
              {
                  public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken ct)
                      => (dynamic)new[] { Error.Validation("code", "description") };
              }
              """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal([("Error.Validation", "validator", "SetReminderCommandValidator", 400, "convention")], Paths(result, "SetReminderCommand"));
    }

    [Theory]
    [InlineData("case NotFoundException:\n context.Response.StatusCode = (int)HttpStatusCode.NotFound; break;", 404)]
    [InlineData("catch (ConflictException) { context.Response.StatusCode = 409; }", 409)]
    [InlineData("var map = new Dictionary<Type, Func<HttpContext, Task>> { { typeof(GoneException), HandleGone }, };", 410)]
    [InlineData("options.MapToStatusCode<TeapotException>(StatusCodes.Status418ImATeapot);", 418)]
    public void MappingShapes_AreRecognised(string body, int expected)
    {
        using var fx = new HardeningFixture("failure-mapping-shapes");
        fx.Project("Web", sdk: "Microsoft.NET.Sdk.Web")
          .File("Web/ErrorMiddleware.cs", $$"""
              namespace Web;
              public sealed class ErrorMiddleware
              {
                  public async Task Invoke(HttpContext context, Exception exception)
                  {
                      switch (exception) { default: break; }
                      {{body}}
                  }
                  private static Task HandleGone(HttpContext context) { context.Response.StatusCode = StatusCodes.Status410Gone; return Task.CompletedTask; }
              }
              """)
          .Project("Web.Tests", sdk: "Microsoft.NET.Sdk")
          .File("Web.Tests/Web.Tests.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="xunit" /></ItemGroup></Project>""")
          .File("Web.Tests/Fake.cs", "namespace Web.Tests; public class F { void M() { try { } catch (FakeException) { var s = 500; StatusCode = 503; } } }");

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        var mapping = Assert.Single(result.ExceptionMappings);
        Assert.Equal(expected, mapping.StatusCode);
        Assert.Equal("Web/ErrorMiddleware.cs", mapping.Location?.File);
    }
}

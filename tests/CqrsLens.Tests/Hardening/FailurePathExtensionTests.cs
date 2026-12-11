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
}

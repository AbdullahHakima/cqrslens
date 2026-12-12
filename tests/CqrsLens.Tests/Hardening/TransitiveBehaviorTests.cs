using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// R6: text mode found only pipeline behaviors that name <c>IPipelineBehavior</c> directly, so martinothamar/Mediator's
/// pre/post-processors and exception handlers (which derive from abstract bases) showed 13 behaviors in text mode and
/// 32 in Roslyn mode.
/// </summary>
public sealed class TransitiveBehaviorTests
{
    private const string Contracts = """
        namespace Mediator;
        public interface IMessage { }
        public interface IPipelineBehavior<TMessage, TResponse> where TMessage : notnull, IMessage { }
        public abstract class MessagePreProcessor<TMessage, TResponse> : IPipelineBehavior<TMessage, TResponse> where TMessage : notnull, IMessage { }
        public abstract class MessageExceptionHandler<TMessage, TResponse, TException> : IPipelineBehavior<TMessage, TResponse> where TMessage : notnull, IMessage { }
        public abstract class MessageExceptionHandler<TMessage, TResponse> : MessageExceptionHandler<TMessage, TResponse, System.Exception> where TMessage : notnull, IMessage { }
        public interface IAuditBehavior<TMessage, TResponse> : IPipelineBehavior<TMessage, TResponse> where TMessage : notnull, IMessage { }
        """;

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void BehaviorsReachedThroughBaseClassesOrInterfaces_AreFound_InBothModes(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("transitive-behaviors");
        fx.Project("Mediator").File("Mediator/Contracts.cs", Contracts)
          .Project("App", extraItems: """<ProjectReference Include="../Mediator/Mediator.csproj" />""")
          .File("App/Pipeline.cs", """
              using Mediator;
              namespace App;
              public sealed class Validate<TMessage, TResponse> : MessagePreProcessor<TMessage, TResponse> where TMessage : IMessage { }
              public sealed class LogErrors<TMessage, TResponse> : MessageExceptionHandler<TMessage, TResponse> where TMessage : IMessage { }
              public sealed class Audit<TMessage, TResponse> : IAuditBehavior<TMessage, TResponse> where TMessage : IMessage { }
              public abstract class StillAbstract<TMessage, TResponse> : MessagePreProcessor<TMessage, TResponse> where TMessage : IMessage { }
              public sealed class NotABehavior { }
              """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(["Audit", "LogErrors", "Validate"], result.Behaviors.Select(b => b.Name).Order(StringComparer.Ordinal));
        Assert.All(result.Behaviors, b => Assert.Equal("App/Pipeline.cs", b.Location?.File));
    }
}

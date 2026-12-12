namespace CqrsLens;

/// <summary>
/// <c>cqrslens --serve</c>: a long-lived process for editors. It reads line-delimited JSON-RPC 2.0 from stdin and runs ordinary CLI
/// invocations in-process, so the analysis cache survives between scans. Design: docs/design/serve-mode.md.
/// </summary>
public static class ServeServer {
    public static int Run(TextReader stdin, TextWriter stdout, TextWriter stderr) {
        // stdout is the protocol channel. Anything else that writes to the console goes to stderr, so it can never corrupt the stream.
        var protocol = stdout;
        if (ReferenceEquals(stdout, Console.Out)) Console.SetOut(stderr);
        using var session = new ServeSession(protocol, stderr);
        while (!session.ShutdownRequested && stdin.ReadLine() is { } line) session.Handle(line);
        session.Stop();
        return ExitCodes.Success;
    }
}

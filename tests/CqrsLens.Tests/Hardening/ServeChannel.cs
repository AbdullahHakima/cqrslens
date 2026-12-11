using System.Collections.Concurrent;
using System.Text;

namespace CqrsLens.Tests.Hardening;

/// <summary>A line pipe for driving <c>--serve</c> in-process: the server reads requests from it and writes responses to it.</summary>
internal sealed class ServeChannel : TextReader
{
    private readonly BlockingCollection<string> _lines = new();

    public void Send(string line) => _lines.Add(line);

    /// <summary>Ends the stream: the reader sees end of input once the queued lines are read.</summary>
    public void Complete() => _lines.CompleteAdding();

    public override string? ReadLine() => _lines.TryTake(out var line, Timeout.Infinite) ? line : null;

    public bool TryReceive(out string line, TimeSpan timeout) => _lines.TryTake(out line!, timeout);

    /// <summary>A writer whose complete lines arrive on this channel.</summary>
    public TextWriter AsWriter() => new LineWriter(this);

    protected override void Dispose(bool disposing)
    {
        if (disposing) _lines.Dispose();
        base.Dispose(disposing);
    }

    private sealed class LineWriter(ServeChannel channel) : TextWriter
    {
        private readonly StringBuilder _buffer = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_buffer)
            {
                if (value == '\n')
                {
                    channel.Send(_buffer.ToString().TrimEnd('\r'));
                    _buffer.Clear();
                }
                else _buffer.Append(value);
            }
        }
    }
}

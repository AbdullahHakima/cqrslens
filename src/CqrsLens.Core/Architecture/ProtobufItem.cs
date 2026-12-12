namespace CqrsLens;

/// <summary>
/// A <c>&lt;Protobuf&gt;</c> item: the absolute path of the <c>.proto</c> file ('/'-separated) and its <c>GrpcServices</c> value
/// (<c>Server</c>, <c>Client</c>, <c>Both</c> (the default) or <c>None</c>).
/// </summary>
public sealed record ProtobufItem(string Path, string GrpcServices);

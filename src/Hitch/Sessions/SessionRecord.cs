namespace Hitch.Sessions;

public sealed record SessionRecord(
    string Id,
    int ProcessId,
    string Shell,
    string WorkingDirectory,
    string PipeName,
    DateTimeOffset StartedAt);

namespace Void.Client.Abstractions;

internal interface IManagedProcess : IDisposable
{
    string? CrashCause { get; }
    int? ExitCode { get; }
    bool HasExited { get; }
    int Id { get; }

    // What went wrong: the last error it printed, its memory limit, and whether the system killed it for running out of memory.
    string? LastError { get; }
    int? MemoryMb { get; }
    bool WasOutOfMemoryKilled { get; }

    void KillTree();

    Task WaitForExitAsync(CancellationToken cancellationToken);
}

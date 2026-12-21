using System.Diagnostics;

namespace PackMan.Services;

public interface IWslTerminalRunner
{
    bool IsActive(string distribution);
    Task<int> RunAsync(string launcher, string distribution, IReadOnlyList<string> linuxArguments,
        CancellationToken cancellationToken);
}

public sealed class WslTerminalRunner : IWslTerminalRunner
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Process> _active = new(StringComparer.Ordinal);

    public bool IsActive(string distribution)
    {
        lock (_sync) return _active.TryGetValue(distribution, out var process) && !process.HasExited;
    }

    public async Task<int> RunAsync(string launcher, string distribution, IReadOnlyList<string> linuxArguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Process process;
        lock (_sync)
        {
            if (IsActive(distribution))
                throw new SourceException(SourceIssueKind.Configuration, $"Finish the open {distribution} terminal transaction before retrying.");
            var info = new ProcessStartInfo(launcher) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal };
            foreach (var arg in new[] { "--distribution", distribution, "--exec" }.Concat(linuxArguments))
                info.ArgumentList.Add(arg);
            process = Process.Start(info) ?? throw new SourceException(SourceIssueKind.Command, "Could not open the WSL terminal.");
            _active[distribution] = process;
        }
        // Cancellation stops PackMan waiting, not the Linux transaction. Never terminate a distro
        // or kill dpkg. Track the console until its process exits so another attempt is blocked.
        var completion = ObserveExitAsync(process, distribution);
        return await completion.WaitAsync(cancellationToken);
    }

    private async Task<int> ObserveExitAsync(Process process, string distribution)
    {
        try { await process.WaitForExitAsync(); return process.ExitCode; }
        finally
        {
            lock (_sync)
            {
                if (_active.TryGetValue(distribution, out var tracked) && ReferenceEquals(tracked, process))
                    _active.Remove(distribution);
            }
            process.Dispose();
        }
    }
}

using System.Text.RegularExpressions;

namespace PackMan.Services;

public sealed record WslDistribution(string Name, string State, int Version, bool IsDefault = false)
{
    public bool IsManaged => Name.Equals("docker-desktop", StringComparison.OrdinalIgnoreCase)
        || Name.Equals("docker-desktop-data", StringComparison.OrdinalIgnoreCase)
        || Name.StartsWith("rancher-desktop", StringComparison.OrdinalIgnoreCase)
        || Name.StartsWith("podman-machine", StringComparison.OrdinalIgnoreCase);
    public bool IsEligible => Version == 2 && !IsManaged;
}

public sealed record WslDiscoveryReport(IReadOnlyList<WslDistribution> Distributions, string Message, SourceIssue? Issue = null);

public interface IWslDiscoveryService
{
    Task<WslDiscoveryReport> DiscoverAsync(CancellationToken cancellationToken = default);
    WslAptSource CreateSource(WslDistribution distribution, SourceIssue? issue = null);
}

public sealed class WslDiscoveryService : IWslDiscoveryService
{
    private readonly IProcessRunner _runner;
    private readonly IWslTerminalRunner _terminal;
    private readonly string _launcher;
    private readonly Func<string, bool> _exists;
    private static readonly Regex DistributionRow = new(
        @"^\s*(?<default>\*)?\s*(?<name>.+)\s{2,}(?<state>\S(?:.*?\S)?)\s{2,}(?<version>[12])\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public WslDiscoveryService(IProcessRunner runner, IWslTerminalRunner terminal)
        : this(runner, terminal, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe"), File.Exists) { }

    internal WslDiscoveryService(IProcessRunner runner, IWslTerminalRunner terminal, string launcher, Func<string, bool> exists)
    { _runner = runner; _terminal = terminal; _launcher = launcher; _exists = exists; }

    public async Task<WslDiscoveryReport> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        if (!_exists(_launcher)) return new([], "WSL is not installed on this Windows computer.");
        try
        {
            var result = await _runner.RunAsync(new ProcessInvocation(_launcher, ["--list", "--verbose"],
                new Dictionary<string, string> { ["WSL_UTF8"] = "1" }, TimeSpan.FromSeconds(20),
                DetectTextEncoding: true), cancellationToken: cancellationToken);
            return Parse(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return Failed($"WSL discovery could not run: {ex.Message}"); }
    }

    internal static WslDiscoveryReport Parse(ProcessResult result)
    {
        var text = (result.StdOut + "\n" + result.StdErr).Replace("\0", "").TrimStart('\uFEFF');
        if (text.Contains("WSL_E_DEFAULT_DISTRO_NOT_FOUND", StringComparison.OrdinalIgnoreCase)
            || text.Contains("has no installed distributions", StringComparison.OrdinalIgnoreCase))
            return new([], "WSL is installed, but no distributions are registered.");
        if (text.Contains("WSL_E_WSL_NOT_INSTALLED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("WSL_E_WSL_OPTIONAL_COMPONENT_REQUIRED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Windows Subsystem for Linux is not installed", StringComparison.OrdinalIgnoreCase))
            return new([], "WSL is not installed or enabled.");
        if (!result.Success)
            return Failed(text.Contains("E_ACCESSDENIED", StringComparison.OrdinalIgnoreCase) || text.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
                ? "WSL discovery was denied access. Check WSL in your normal Windows session." : $"WSL discovery failed (exit {result.ExitCode}).");
        var lines = result.StdOut.Replace("\0", "").TrimStart('\uFEFF')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var distributions = new List<WslDistribution>();
        var recognizedHeader = false;
        var invalid = false;
        foreach (var line in lines)
        {
            var match = DistributionRow.Match(line);
            if (match.Success)
            {
                var name = match.Groups["name"].Value.Trim();
                if (name.Length == 0 || name.Any(char.IsControl) || name.StartsWith('-') ||
                    distributions.Any(d => d.Name == name)) { invalid = true; continue; }
                distributions.Add(new(name, match.Groups["state"].Value.Trim(), int.Parse(match.Groups["version"].Value),
                    match.Groups["default"].Success));
            }
            else if (!recognizedHeader && distributions.Count == 0 &&
                Regex.Split(line.Trim(), @"\s{2,}").Length == 3)
                recognizedHeader = true; // header names may be localized
            else invalid = true;
        }
        if (!recognizedHeader || invalid || !string.IsNullOrWhiteSpace(result.StdErr))
            return new(distributions, "WSL returned a partial or unrecognized distribution inventory.",
                new(SourceIssueKind.Parsing, "Not all WSL distributions could be confirmed. Rediscover before updating."));
        var eligible = distributions.Count(d => d.IsEligible);
        return new(distributions, $"Found {eligible} WSL2 distribution(s) to opt into; "
            + $"{distributions.Count - eligible} WSL1 or managed distribution(s) excluded.");
    }

    private static WslDiscoveryReport Failed(string message) => new([], message,
        new(SourceIssueKind.Unavailable, message, "Check WSL in your Windows session and rediscover."));

    public WslAptSource CreateSource(WslDistribution distribution, SourceIssue? issue = null) =>
        new(distribution, _launcher, _runner, _terminal, issue);
}

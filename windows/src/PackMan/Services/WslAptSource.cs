using System.Globalization;
using System.Text.RegularExpressions;

namespace PackMan.Services;

public sealed partial class WslAptSource : IInteractiveBatchSource
{
    private readonly string _launcher;
    private readonly IProcessRunner _runner;
    private readonly IWslTerminalRunner _terminal;
    private WslDistribution _distribution;
    private SourceIssue? _discoveryIssue;
    private DateTimeOffset? _refreshedAt;
    private string? _refreshIdentity;
    private static readonly TimeSpan FreshnessLifetime = TimeSpan.FromHours(24);

    public WslAptSource(WslDistribution distribution, string launcher, IProcessRunner runner,
        IWslTerminalRunner terminal, SourceIssue? discoveryIssue = null)
    {
        _distribution = distribution;
        _launcher = launcher;
        _runner = runner;
        _terminal = terminal;
        _discoveryIssue = discoveryIssue;
        Descriptor = new(SourceId.Apt, $"WSL · {distribution.Name} · APT", ToolId.Wsl, "wsl.exe", [launcher],
            Distribution: distribution.Name);
    }

    public SourceDescriptor Descriptor { get; }
    public SourceInstanceKey InstanceKey => Descriptor.InstanceKey;
    public bool SupportsWindowsElevation => false;
    public string EnvironmentText => $"{_distribution.State} · WSL2 · "
        + (_refreshedAt is { } at ? $"APT indexes refreshed {at:g}" : "cached APT indexes; refresh to check newest versions")
        + (_terminal.IsActive(_distribution.Name) ? " · terminal transaction active" : "");
    public bool IsRegistered => _discoveryIssue is null && _distribution.IsEligible;

    internal void UpdateDiscovery(WslDistribution distribution, SourceIssue? issue)
    {
        if (distribution.Name != _distribution.Name) throw new InvalidOperationException("Distribution identity changed.");
        _distribution = distribution;
        _discoveryIssue = issue;
        if (issue is not null) { _refreshedAt = null; _refreshIdentity = null; }
    }

    private Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, CancellationToken ct, TimeSpan? timeout = null) =>
        _runner.RunAsync(new ProcessInvocation(_launcher,
            ["--distribution", _distribution.Name, "--exec", "/usr/bin/env", "LC_ALL=C", .. arguments],
            new Dictionary<string, string> { ["WSL_UTF8"] = "1" },
            timeout ?? TimeSpan.FromSeconds(45), DetectTextEncoding: true), cancellationToken: ct);

    private void CheckAvailable()
    {
        if (_discoveryIssue is not null || !_distribution.IsEligible)
            throw new SourceException(SourceIssueKind.Unavailable, _discoveryIssue?.Message ?? "This distribution is not an eligible WSL2 environment.");
        if (_terminal.IsActive(_distribution.Name))
            throw new SourceException(SourceIssueKind.Configuration, "Finish the open WSL terminal transaction, then scan or verify again.");
    }

    public async Task<SourceProbe> ProbeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            CheckAvailable();
            var os = await RunAsync(["/bin/cat", "/etc/os-release"], cancellationToken);
            if (!os.Success) throw CommandIssue("Read Linux distribution identity", os);
            var id = os.StdOut.Split('\n', StringSplitOptions.TrimEntries)
                .FirstOrDefault(line => line.StartsWith("ID=", StringComparison.Ordinal))?[3..].Trim('"', '\'');
            if (id is not ("ubuntu" or "debian"))
                return SourceProbe.Unavailable(new(SourceIssueKind.Configuration,
                    "Only Ubuntu and Debian APT distributions are supported in this release.",
                    "Disable this source or choose a supported distribution."));
            var version = await RunAsync(["/usr/bin/apt-get", "--version"], cancellationToken);
            var aptVersion = version.StdOut.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!version.Success || aptVersion is null || !aptVersion.StartsWith("apt ", StringComparison.Ordinal))
                throw CommandIssue("APT version probe", version);
            var uid = await RunAsync(["/usr/bin/id", "-u"], cancellationToken);
            if (!uid.Success || !uint.TryParse(uid.StdOut.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var user))
                throw CommandIssue("Linux user probe", uid);
            var machine = await RunAsync(["/bin/cat", "/etc/machine-id"], cancellationToken);
            var machineId = machine.Success && Regex.IsMatch(machine.StdOut.Trim(), "^[0-9a-fA-F]{32}$")
                ? machine.StdOut.Trim() : "";
            var identity = $"{id}|{user}|{machineId}";
            _distribution = _distribution with { State = "Running" };
            if (_refreshIdentity is not null && _refreshIdentity != identity)
            { _refreshedAt = null; _refreshIdentity = null; }
            return SourceProbe.Available(new(_launcher, aptVersion, ToolResolutionOrigin.KnownLocation, [],
                ["--distribution", _distribution.Name, "--exec"], identity));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return SourceProbe.Unavailable(new(SourceIssueKind.Configuration, ex.Message, "Check this distribution in WSL and scan again.")); }
    }

    public async Task<SourceScanReport> ScanAsync(ToolContext context, IProgress<SourcePhase>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ValidateContext(context);
        progress?.Report(SourcePhase.Scanning);
        var inventory = await ReadInventoryAsync(cancellationToken);
        var result = await RunAsync(["/usr/bin/apt-get", "--simulate", "upgrade"], cancellationToken, TimeSpan.FromMinutes(2));
        var simulation = AptSimulation.Parse(result);
        var issues = simulation.Issues.ToList();
        var updates = new List<PackageInfo>();
        foreach (var change in simulation.Removals > 0 || simulation.Issues.Any(i => i.Message.Contains("downgrade", StringComparison.OrdinalIgnoreCase))
            ? [] : simulation.Changes)
        {
            var installed = Resolve(inventory, change.Id, change.Architecture);
            if (change.Current is null || installed is null || installed.Version != change.Current || installed.Held)
            {
                issues.Add(new(SourceIssueKind.Parsing, $"APT's proposed update for {change.Id} could not be matched to an eligible installed package."));
                continue;
            }
            updates.Add(new(installed.Id, installed.Id, installed.Version, change.Target,
                Architecture: installed.Architecture));
        }
        if (simulation.KeptBack > 0)
            issues.Add(new(SourceIssueKind.Configuration, $"{simulation.KeptBack} package(s) held, phased or kept back by APT; these are not selected."));
        if (!MetadataFresh(context))
            issues.Add(new(SourceIssueKind.Configuration, "Using existing APT indexes; their freshness has not been confirmed.",
                "Use Refresh APT indexes in Sources."));
        return new(updates.DistinctBy(p => p.Id).ToList(), issues.DistinctBy(i => i.Id).ToList());
    }

    public async Task RefreshIndexesAsync(ToolContext context, CancellationToken cancellationToken)
    {
        await RevalidateContextAsync(context, cancellationToken);
        _refreshedAt = null; _refreshIdentity = null;
        var code = await _terminal.RunAsync(_launcher, _distribution.Name,
            AdministrativeArgs(context, ["/usr/bin/apt-get", "-o", "APT::Update::Error-Mode=any", "update"]), cancellationToken);
        if (code != 0) throw new SourceException(SourceIssueKind.Command, $"APT index refresh exited with code {code}. See the Linux terminal.");
        _refreshedAt = DateTimeOffset.Now;
        _refreshIdentity = context.RuntimeIdentity;
    }

    public async Task<PackageBatchPlan> PrepareBatchAsync(IReadOnlyList<UpdateRequest> requests, ToolContext context,
        CancellationToken cancellationToken)
    {
        await RevalidateContextAsync(context, cancellationToken);
        var inventory = await ReadInventoryAsync(cancellationToken);
        var pending = new List<UpdateRequest>();
        foreach (var request in requests)
        {
            ValidateRequest(request);
            var installed = Resolve(inventory, request.PackageId, request.Architecture);
            if (installed is null || installed.Held)
                throw new SourceException(SourceIssueKind.Configuration, $"{request.PackageId} is no longer an eligible installed package. Scan again.");
            if (!await VersionAtLeastAsync(installed.Version, request.TargetVersion, cancellationToken))
                pending.Add(request);
        }
        if (pending.Count == 0) return new([], "The selected target versions are already installed. PackMan will verify them.");
        var result = await RunAsync(AptArgs(pending, simulate: true), cancellationToken, TimeSpan.FromMinutes(2));
        var simulation = AptSimulation.Parse(result);
        if (simulation.Issues.Count != 0 || simulation.Removals != 0 || simulation.KeptBack > 0 && simulation.Changes.Count == 0)
            throw new SourceException(SourceIssueKind.Configuration, "APT could not produce a complete upgrade-only transaction. Scan again or use your Linux terminal.");
        foreach (var requested in pending)
        {
            if (!simulation.Changes.Any(change => Resolve(inventory, change.Id, change.Architecture)?.Id == requested.PackageId
                && change.Target == requested.TargetVersion && change.Current is not null))
                throw new SourceException(SourceIssueKind.Configuration, $"APT did not plan the requested upgrade for {requested.PackageId}.");
        }
        foreach (var change in simulation.Changes)
        {
            if (change.Current is null) continue; // solver may need an additional dependency
            var installed = Resolve(inventory, change.Id, change.Architecture);
            if (installed is null || installed.Held || installed.Version != change.Current
                || await VersionAtLeastAsync(change.Current, change.Target, cancellationToken))
                throw new SourceException(SourceIssueKind.Configuration, $"APT planned an unexpected or non-upgrade change for {change.Id}.");
        }
        var preview = string.Join("\n", simulation.Changes.Select(change => $"{change.Id}: {change.Current ?? "(new dependency)"} → {change.Target}"));
        return new(pending, preview);
    }

    public async Task<UpdateResult> UpdateBatchAsync(PackageBatchPlan plan, ToolContext context, CancellationToken cancellationToken)
    {
        if (plan.Requests.Count == 0) return new();
        // Re-simulate after the confirmation delay rather than trusting a stale solver plan.
        var fresh = await PrepareBatchAsync(plan.Requests, context, cancellationToken);
        if (fresh.Requests.Count == 0) return new();
        if (fresh.Preview != plan.Preview || !fresh.Requests.SequenceEqual(plan.Requests))
            throw new SourceException(SourceIssueKind.Configuration, "APT's transaction changed after preview. Scan and approve the new plan.");
        var exit = await _terminal.RunAsync(_launcher, _distribution.Name,
            AdministrativeArgs(context, AptArgs(fresh.Requests, simulate: false)), cancellationToken);
        if (exit != 0)
            throw new SourceException(SourceIssueKind.Verification, $"APT exited with code {exit}. Verify the installed state before retrying; see the Linux terminal.");
        return new();
    }

    public Task<UpdateResult> UpdateAsync(UpdateRequest request, ToolContext context,
        IProgress<ProcessOutputEvent>? output = null, CancellationToken cancellationToken = default) =>
        throw new SourceException(SourceIssueKind.Configuration, "WSL updates require the distribution-specific APT transaction preview.");

    public async Task<IReadOnlyDictionary<string, UpdateVerification>> VerifyAsync(IReadOnlyList<UpdateRequest> requests,
        ToolContext context, CancellationToken cancellationToken = default)
    {
        await RevalidateContextAsync(context, cancellationToken, requireSameVersion: false);
        var inventory = await ReadInventoryAsync(cancellationToken);
        var results = new Dictionary<string, UpdateVerification>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            ValidateRequest(request);
            var installed = Resolve(inventory, request.PackageId, request.Architecture);
            if (installed is null)
            { results[request.Identity] = new(false, Evidence: "The package is not installed and configured in this distribution."); continue; }
            var satisfied = await VersionAtLeastAsync(installed.Version, request.TargetVersion, cancellationToken);
            results[request.Identity] = new(satisfied, installed.Version,
                satisfied ? null : new(installed.Id, installed.Id, installed.Version, request.TargetVersion, Architecture: installed.Architecture),
                $"dpkg reports {installed.Version} ({installed.Architecture}) in {_distribution.Name}; requested {request.TargetVersion}.");
        }
        return results;
    }

    private bool MetadataFresh(ToolContext context) => _refreshIdentity == context.RuntimeIdentity
        && _refreshedAt is { } at && DateTimeOffset.Now - at < FreshnessLifetime;

    private void ValidateContext(ToolContext context)
    {
        CheckAvailable();
        if (!string.Equals(context.ExecutablePath, _launcher, StringComparison.OrdinalIgnoreCase)
            || context.RuntimeIdentity is null
            || !(context.PrefixArguments ?? []).SequenceEqual(new[] { "--distribution", _distribution.Name, "--exec" }, StringComparer.Ordinal))
            throw new SourceException(SourceIssueKind.Configuration, "The WSL execution context is no longer valid. Scan again.");
    }

    private async Task RevalidateContextAsync(ToolContext context, CancellationToken ct, bool requireSameVersion = true)
    {
        ValidateContext(context);
        var enumeration = await _runner.RunAsync(new ProcessInvocation(_launcher, ["--list", "--verbose"],
            new Dictionary<string, string> { ["WSL_UTF8"] = "1" }, TimeSpan.FromSeconds(20), DetectTextEncoding: true),
            cancellationToken: ct);
        var report = WslDiscoveryService.Parse(enumeration);
        var registered = report.Distributions.SingleOrDefault(d => d.Name == _distribution.Name && d.IsEligible);
        if (report.Issue is not null || registered is null)
            throw new SourceException(SourceIssueKind.Configuration, "This WSL2 distribution could not be reconfirmed. Rediscover and scan again.");
        _distribution = registered;
        var probe = await ProbeAsync(ct);
        if (!probe.IsAvailable || probe.Context!.RuntimeIdentity != context.RuntimeIdentity
            || (requireSameVersion && probe.Context.Version != context.Version))
            throw new SourceException(SourceIssueKind.Configuration, "The WSL distribution or APT environment changed. Scan again.");
    }

    private static IReadOnlyList<string> AdministrativeArgs(ToolContext context, IReadOnlyList<string> args)
    {
        var uid = context.RuntimeIdentity!.Split('|')[1];
        return uid == "0" ? args : ["/usr/bin/sudo", "--", .. args];
    }

    private static IReadOnlyList<string> AptArgs(IReadOnlyList<UpdateRequest> requests, bool simulate)
    {
        var args = new List<string> { "/usr/bin/apt-get" };
        if (simulate) args.Add("--simulate");
        else args.AddRange(["-o", "APT::Get::Assume-Yes=false"]);
        args.AddRange(["--only-upgrade", "--no-remove", "install"]);
        args.AddRange(requests.Select(request => $"{request.PackageId}={request.TargetVersion}"));
        return args;
    }

    private static void ValidateRequest(UpdateRequest request)
    {
        if (request.Elevated || request.Repository is not null || !AptSimulation.ValidPackage(request.PackageId)
            || !AptSimulation.ValidVersion(request.TargetVersion))
            throw new SourceException(SourceIssueKind.Configuration, "Invalid APT package identity or target version.");
    }

    private async Task<bool> VersionAtLeastAsync(string installed, string target, CancellationToken ct)
    {
        if (!AptSimulation.ValidVersion(installed) || !AptSimulation.ValidVersion(target))
            throw new SourceException(SourceIssueKind.Parsing, "Invalid Debian package version.");
        if (installed == target) return true;
        var result = await RunAsync(["/usr/bin/dpkg", "--compare-versions", installed, "ge", target], ct);
        if (result.ExitCode is not (0 or 1)) throw CommandIssue("dpkg version comparison", result);
        return result.ExitCode == 0;
    }

    private async Task<IReadOnlyList<AptInstalled>> ReadInventoryAsync(CancellationToken ct)
    {
        var result = await RunAsync(["/usr/bin/dpkg-query", "--show", "--showformat=${binary:Package}\\t${Architecture}\\t${db:Status-Status}\\t${db:Status-Want}\\t${db:Status-Eflag}\\t${Version}\\n"], ct);
        if (!result.Success) throw CommandIssue("dpkg installed inventory", result);
        var inventory = new List<AptInstalled>();
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            if (parts.Length != 6)
                throw new SourceException(SourceIssueKind.Parsing, "dpkg returned an unrecognized installed record.");
            if (parts[2] != "installed" || parts[4] != "ok") continue;
            if (!AptSimulation.ValidPackage(parts[0]) || !AptSimulation.ValidArchitecture(parts[1]) || !AptSimulation.ValidVersion(parts[5]))
                throw new SourceException(SourceIssueKind.Parsing, "dpkg returned invalid installed package identity or version.");
            inventory.Add(new(parts[0], parts[1], parts[5], parts[3] == "hold"));
        }
        if (inventory.Count == 0)
            throw new SourceException(SourceIssueKind.Parsing, "No installed dpkg inventory could be confirmed.");
        return inventory;
    }

    private static AptInstalled? Resolve(IReadOnlyList<AptInstalled> inventory, string id, string? architecture)
    {
        var name = id.Split(':')[0];
        var qualifier = id.Contains(':') ? id.Split(':')[1] : architecture;
        var matches = inventory.Where(item => item.Id.Split(':')[0] == name
            && (qualifier is null || item.Architecture == qualifier || item.Architecture == "all" && qualifier == architecture)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static SourceException CommandIssue(string command, ProcessResult result) =>
        new(SourceIssueKind.Command, $"{command} failed (exit {result.ExitCode}): {SourceSupport.ErrorText(result)}");

    private sealed record AptInstalled(string Id, string Architecture, string Version, bool Held);
}

internal sealed record AptChange(string Id, string? Current, string Target, string? Architecture);
internal sealed record AptSimulation(IReadOnlyList<AptChange> Changes, int Removals, int KeptBack, IReadOnlyList<SourceIssue> Issues)
{
    private static readonly Regex PackagePattern = new(@"^[a-z0-9][a-z0-9+.-]*(?::[a-z0-9-]+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex VersionPattern = new(@"^[0-9][0-9A-Za-z.+:~\-]*$", RegexOptions.CultureInvariant);
    private static readonly Regex ArchitecturePattern = new(@"^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant);
    private static readonly Regex Inst = new(@"^Inst (?<id>\S+)(?: \[(?<current>[^\]]+)\])? \((?<target>\S+)(?<rest>[^)]*)\)$");
    private static readonly Regex Summary = new(@"^(?<up>\d+) upgraded, (?<new>\d+) newly installed, (?<remove>\d+) to remove and (?<hold>\d+) not upgraded\.?$");
    private static readonly Regex SummaryV3 = new(@"^Upgrading:\s*(?<up>\d+),\s*Installing:\s*(?<new>\d+),\s*Removing:\s*(?<remove>\d+),\s*Not Upgrading:\s*(?<hold>\d+)\s*$");
    internal static bool ValidPackage(string? value) => value is { Length: > 0 and <= 256 } && PackagePattern.IsMatch(value);
    internal static bool ValidVersion(string? value) => value is { Length: > 0 and <= 256 } && VersionPattern.IsMatch(value);
    internal static bool ValidArchitecture(string? value) => value is { Length: > 0 and <= 64 } && ArchitecturePattern.IsMatch(value);

    internal static AptSimulation Parse(ProcessResult result)
    {
        var changes = new List<AptChange>();
        var configured = new List<string>();
        var issues = new List<SourceIssue>();
        var expected = -1; var removed = 0; var held = 0;
        foreach (var line in result.StdOut.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var summary = Summary.Match(line);
            if (!summary.Success) summary = SummaryV3.Match(line);
            if (summary.Success)
            {
                expected = int.Parse(summary.Groups["up"].Value) + int.Parse(summary.Groups["new"].Value);
                removed = Math.Max(removed, int.Parse(summary.Groups["remove"].Value));
                held = int.Parse(summary.Groups["hold"].Value);
                continue;
            }
            if (line.StartsWith("Remv ", StringComparison.Ordinal)) { removed = Math.Max(removed, 1); continue; }
            if (line.StartsWith("Conf ", StringComparison.Ordinal))
            { configured.Add(line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) ?? ""); continue; }
            if (line.Contains("DOWNGRADED", StringComparison.OrdinalIgnoreCase))
                issues.Add(new(SourceIssueKind.Configuration, "APT reported a downgrade."));
            if (!line.StartsWith("Inst ", StringComparison.Ordinal)) continue;
            var match = Inst.Match(line);
            var id = match.Groups["id"].Value; var current = match.Groups["current"].Value; var target = match.Groups["target"].Value;
            var arch = Regex.Match(match.Groups["rest"].Value, @"\[(?<arch>[a-z0-9-]+)\]\s*$").Groups["arch"].Value;
            if (!match.Success || !ValidPackage(id) || !ValidVersion(target) || (current.Length > 0 && !ValidVersion(current)))
            { issues.Add(new(SourceIssueKind.Parsing, "APT returned an unrecognized planned installation record.")); continue; }
            changes.Add(new(id, current.Length == 0 ? null : current, target, arch.Length == 0 ? null : arch));
        }
        if (!result.Success || !string.IsNullOrWhiteSpace(result.StdErr))
            issues.Add(new(SourceIssueKind.Command, $"APT reported diagnostics or exit code {result.ExitCode}."));
        if (expected < 0 || expected != changes.Count || changes.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != changes.Count)
            issues.Add(new(SourceIssueKind.Parsing, "APT's transaction summary did not match the planned package records."));
        if (removed > 0) issues.Add(new(SourceIssueKind.Configuration, "APT proposed package removals; PackMan will not apply this transaction."));
        if (configured.Any(id => !changes.Any(change => change.Id == id)))
            issues.Add(new(SourceIssueKind.Configuration, "APT proposed configuration outside the listed upgrades. Resolve package-manager state in the Linux terminal."));
        return new(changes, removed, held, issues);
    }
}

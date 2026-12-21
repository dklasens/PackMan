namespace PackMan.Services;

public enum SourceId { Winget, Chocolatey, Scoop, Npm, Pip, Pipx, Dotnet, Apt, Store, Rustup }
public enum ToolId { Winget, Chocolatey, Scoop, Npm, Node, Python, Pip, Pipx, Dotnet, Wsl, Store, Rustup }
public readonly record struct SourceInstanceKey(SourceId Manager, string? Distribution = null)
{
    public bool IsWsl => Distribution is not null;
    public string StorageKey => IsWsl ? $"wsl|{Manager}|{Uri.EscapeDataString(Distribution!)}" : Manager.ToString();
    public string DisplayName => IsWsl ? $"WSL · {Distribution} · {Manager.ToString().ToUpperInvariant()}" : Manager.ToString();
}
public enum ToolResolutionOrigin { Custom, Path, KnownLocation, UserLocation, VersionManager }
public enum SourceIssueKind { Unavailable, Command, Parsing, Network, Configuration, Verification, MissingPrerequisite, ToolStart }
public enum SourcePhase { Probing, Refreshing, Scanning, Verifying }

public sealed record SourceDescriptor(
    SourceId Id,
    string Name,
    ToolId ToolId,
    string ExecutableName,
    IReadOnlyList<string> KnownPaths,
    string? InstallationUrl = null,
    string? Distribution = null,
    // Many computers do not have this tool, so its absence is not reported as a problem.
    bool Optional = false)
{
    public SourceInstanceKey InstanceKey => new(Id, Distribution);
}

public sealed record ResolvedTool(
    string Path,
    ToolResolutionOrigin Origin,
    IReadOnlyList<string> PathEntries,
    IReadOnlyList<string>? PrefixArguments = null);

public sealed record ToolContext(
    string ExecutablePath,
    string Version,
    ToolResolutionOrigin Origin,
    IReadOnlyList<string> PathEntries,
    IReadOnlyList<string>? PrefixArguments = null,
    string? RuntimeIdentity = null)
{
    public IReadOnlyDictionary<string, string> Environment
    {
        get
        {
            var inherited = System.Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var path = string.Join(Path.PathSeparator, PathEntries.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase));
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = string.IsNullOrEmpty(path) ? inherited : $"{path}{Path.PathSeparator}{inherited}",
            };
        }
    }
}

public sealed record SourceIssue(SourceIssueKind Kind, string Message, string? Recovery = null)
{
    public bool CanInstall => Kind is SourceIssueKind.Unavailable or SourceIssueKind.MissingPrerequisite;
    public string Id => $"{Kind}:{Message}";
}

public sealed record SourceProbe(ToolContext? Context, SourceIssue? Issue)
{
    public bool IsAvailable => Context is not null;
    public static SourceProbe Available(ToolContext context) => new(context, null);
    public static SourceProbe Unavailable(SourceIssue issue) => new(null, issue);
}

public sealed record PackageInfo(
    string Id,
    string Name,
    string CurrentVersion,
    string AvailableVersion,
    string? StatusMessage = null,
    string? Repository = null,
    bool HasExactIdentity = true,
    bool RequiresUnknownVersionConsent = false,
    string? Architecture = null);

public sealed record SourceScanReport(
    IReadOnlyList<PackageInfo> Updates,
    IReadOnlyList<SourceIssue> Issues)
{
    public static SourceScanReport Empty { get; } = new([], []);
}

public sealed record UpdateRequest(string PackageId, string Name, string TargetVersion, bool Elevated = false,
    string? Repository = null, bool AllowUnknownVersion = false, bool Interactive = false,
    string? Architecture = null)
{
    public string Identity => Repository is null ? PackageId : $"{Repository}:{PackageId}";
}
public enum RestartState { None, Required, Initiated }
public sealed record UpdateResult(RestartState Restart = RestartState.None, int ExitCode = 0);
public sealed record UpdateVerification(bool IsSatisfied, string? InstalledVersion = null,
    PackageInfo? StillOutdated = null, string? Evidence = null);

public interface IPackageSource
{
    SourceDescriptor Descriptor { get; }
    SourceId Id => Descriptor.Id;
    SourceInstanceKey InstanceKey => Descriptor.InstanceKey;
    string Name => Descriptor.Name;
    bool SupportsWindowsElevation => !InstanceKey.IsWsl;
    bool SupportsCacheClear => false;
    /// <summary>How many updates from this source may be in progress at once.</summary>
    int MaxParallelUpdates => 1;
    /// <summary>
    /// Whether these updates can start Windows Installer. Windows allows one such installation
    /// at a time, so sources that use it never overlap each other.
    /// </summary>
    bool UsesWindowsInstaller(IReadOnlyList<UpdateRequest> requests) => false;
    /// <summary>Lower values start first. Used to keep very large installers from delaying small ones.</summary>
    int UpdateOrder(UpdateRequest request) => 0;
    /// <summary>Whether this update replaces the package manager itself and must run last, by itself.</summary>
    bool RunsAlone(UpdateRequest request) => false;
    /// <summary>Returns the <see cref="UpdateRequest.Identity"/> of each update that needs administrator rights.</summary>
    Task<IReadOnlySet<string>> PlanElevationAsync(IReadOnlyList<UpdateRequest> requests, ToolContext context,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
    Task<SourceProbe> ProbeAsync(CancellationToken cancellationToken = default);
    Task<SourceScanReport> ScanAsync(ToolContext context, IProgress<SourcePhase>? progress = null,
        CancellationToken cancellationToken = default);
    Task<UpdateResult> UpdateAsync(UpdateRequest request, ToolContext context,
        IProgress<ProcessOutputEvent>? output = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, UpdateVerification>> VerifyAsync(
        IReadOnlyList<UpdateRequest> requests, ToolContext context, CancellationToken cancellationToken = default);
    Task<string> ClearCacheAsync(ToolContext context, IProgress<ProcessOutputEvent>? output = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{Name} has no cache to clear.");
}

public sealed record PackageBatchPlan(IReadOnlyList<UpdateRequest> Requests, string Preview);

public interface IInteractiveBatchSource : IPackageSource
{
    Task<PackageBatchPlan> PrepareBatchAsync(IReadOnlyList<UpdateRequest> requests, ToolContext context,
        CancellationToken cancellationToken);
    Task<UpdateResult> UpdateBatchAsync(PackageBatchPlan plan, ToolContext context, CancellationToken cancellationToken);
}

using System.Text.RegularExpressions;

namespace PackMan.Services;

/// <summary>Rust toolchains installed through rustup, and rustup itself.</summary>
public sealed class RustupSource(IToolResolver resolver, IProcessRunner runner) : PackageSourceBase(resolver, runner)
{
    private const string Self = "rustup";
    // "rustup check" exits with 100 when it found updates.
    private const int UpdatesAvailable = 100;

    public override SourceDescriptor Descriptor { get; } = new(
        SourceId.Rustup, "Rustup", ToolId.Rustup, "rustup",
        [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cargo", "bin", "rustup.exe")],
        "https://rustup.rs", Optional: true);

    // Toolchains live in the user profile; administrator rights would only create ownership problems.
    public override bool SupportsWindowsElevation => false;
    public override bool RunsAlone(UpdateRequest request) => request.PackageId == Self;

    public override async Task<SourceScanReport> ScanAsync(ToolContext context, IProgress<SourcePhase>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(SourcePhase.Scanning);
        var (toolchains, issues) = await CheckAsync(context, cancellationToken);
        return new(toolchains.Where(t => t.Available is not null)
            .Select(t => new PackageInfo(t.Name, DisplayName(t.Name), t.Installed, t.Available!)).ToList(), issues);
    }

    public override async Task<UpdateResult> UpdateAsync(UpdateRequest request, ToolContext context,
        IProgress<ProcessOutputEvent>? output = null, CancellationToken cancellationToken = default)
    {
        Validate(request);
        var arguments = request.PackageId == Self
            ? Arguments(context, "self", "update")
            : Arguments(context, "update", request.PackageId, "--no-self-update");
        var result = await Runner.RunAsync(new ProcessInvocation(context.ExecutablePath, arguments, PlainOutput(context),
            TimeSpan.FromMinutes(30), MaxCapturedOutputChars: ProcessRunner.DiagnosticCaptureLimit), output, cancellationToken);
        if (!result.Success) throw SourceSupport.CommandFailure("rustup update", result);
        return new();
    }

    public override async Task<IReadOnlyDictionary<string, UpdateVerification>> VerifyAsync(
        IReadOnlyList<UpdateRequest> requests, ToolContext context, CancellationToken cancellationToken = default)
    {
        var (toolchains, _) = await CheckAsync(context, cancellationToken);
        return requests.ToDictionary(request => request.Identity, request =>
            toolchains.FirstOrDefault(t => t.Name == request.PackageId) switch
            {
                null => new UpdateVerification(false, Evidence: "rustup no longer lists this toolchain."),
                { Available: null } current => new(true, current.Installed, Evidence: $"rustup reports {current.Installed} is up to date."),
                var outdated => new(false, outdated.Installed,
                    new(request.PackageId, request.Name, outdated.Installed, outdated.Available!),
                    $"rustup still offers {outdated.Available}."),
            }, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<(IReadOnlyList<RustupCheckParser.Toolchain> Toolchains, IReadOnlyList<SourceIssue> Issues)> CheckAsync(
        ToolContext context, CancellationToken cancellationToken)
    {
        var result = await Runner.RunAsync(new ProcessInvocation(context.ExecutablePath, Arguments(context, "check"),
            PlainOutput(context), TimeSpan.FromMinutes(1)), cancellationToken: cancellationToken);
        if (!result.Success && result.ExitCode != UpdatesAvailable) throw SourceSupport.CommandFailure("rustup check", result);
        return RustupCheckParser.Parse(result.StdOut);
    }

    private static string DisplayName(string name) => name == Self ? "rustup" : $"Rust {name}";
    private static IReadOnlyDictionary<string, string> PlainOutput(ToolContext context) =>
        new Dictionary<string, string>(context.Environment) { ["RUSTUP_TERM_COLOR"] = "never" };
}

internal static partial class RustupCheckParser
{
    internal sealed record Toolchain(string Name, string Installed, string? Available);

    internal static (IReadOnlyList<Toolchain> Toolchains, IReadOnlyList<SourceIssue> Issues) Parse(string output)
    {
        var toolchains = new List<Toolchain>();
        var issues = new List<SourceIssue>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = AnsiCodes().Replace(raw, "").Trim();
            if (line.Length == 0) continue;
            var match = Record().Match(line);
            if (match.Success && PackageIdValidator.IsValid(match.Groups["name"].Value)
                && match.Groups["to"].Success == match.Groups["update"].Success)
                toolchains.Add(new(match.Groups["name"].Value, Version(match, "from"),
                    match.Groups["to"].Success ? Version(match, "to") : null));
            else issues.Add(new(SourceIssueKind.Parsing, $"rustup check returned a line that could not be read: {line}"));
        }
        return (toolchains, issues);
    }

    // Nightly and beta builds keep the same number for weeks, so their build date is part of the version.
    private static string Version(Match match, string group)
    {
        var version = match.Groups[group].Value;
        var date = match.Groups[group + "Date"].Value;
        return version.Contains('-') && date.Length > 0 ? $"{version}+{date}" : version;
    }

    [GeneratedRegex(@"^(?<name>\S+) - (?:(?<update>update available)|up to date)\s*:\s*(?<from>[^\s()]+)(?: \(\S+ (?<fromDate>[\d-]+)\))?"
        + @"(?: -> (?<to>[^\s()]+)(?: \(\S+ (?<toDate>[\d-]+)\))?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Record();
    [GeneratedRegex(@"\x1b\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiCodes();
}

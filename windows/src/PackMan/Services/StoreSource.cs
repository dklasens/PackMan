using System.Text.Json;
using System.Text.RegularExpressions;

namespace PackMan.Services;

/// <summary>Microsoft Store apps, through the Store's own command line (currently a Microsoft preview).</summary>
public sealed partial class StoreSource(IToolResolver resolver, IProcessRunner runner) : PackageSourceBase(resolver, runner)
{
    // The Store reports that an update exists, but not which version it is.
    internal const string LatestVersion = "Latest";

    public override SourceDescriptor Descriptor { get; } = new(
        SourceId.Store, "Microsoft Store", ToolId.Store, "store",
        [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "store.exe")],
        "https://apps.microsoft.com/detail/9WZDNCRFJBMP", Optional: true);

    // Store updates are carried out by a Windows service, for the signed-in user.
    public override bool SupportsWindowsElevation => false;
    // Product IDs starting with XP are classic installers that the Store downloads and starts.
    public override bool UsesWindowsInstaller(IReadOnlyList<UpdateRequest> requests) =>
        requests.Any(request => request.PackageId.StartsWith("XP", StringComparison.Ordinal));

    protected override string ReadVersion(ProcessResult result) =>
        VersionPattern().Match(result.StdOut) is { Success: true } match ? match.Value : "Available";

    public override async Task<SourceScanReport> ScanAsync(ToolContext context, IProgress<SourcePhase>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(SourcePhase.Scanning);
        var result = await Runner.RunAsync(new ProcessInvocation(context.ExecutablePath,
            Arguments(context, "updates", "--format", "jsonl"), context.Environment, TimeSpan.FromMinutes(3)),
            cancellationToken: cancellationToken);
        var output = StoreOutputParser.Parse(result.StdOut);
        if (!output.Completed) throw Failure("store updates", result, output);

        var updates = new List<PackageInfo>();
        var issues = new List<SourceIssue>();
        var inconclusive = 0;
        foreach (var product in output.Products)
        {
            switch (product.Status)
            {
                case "StoreUpdateAvailable" or "ExternalUpdateAvailable":
                    updates.Add(new(product.Id, product.Name, product.Version, LatestVersion,
                        HasExactIdentity: PackageIdValidator.IsValid(product.Id)));
                    break;
                case "AlreadyUpToDate" or "Skipped":
                    break;
                case "UpdateCheckInconclusive" or "Failed":
                    inconclusive++;
                    break;
                default:
                    issues.Add(new(SourceIssueKind.Parsing,
                        $"{product.Name}: the Store returned an update status PackMan does not recognise ({product.Status})."));
                    break;
            }
        }
        if (inconclusive > 0)
            issues.Add(new(SourceIssueKind.Command, $"The Store could not check {inconclusive} app(s) for updates.",
                "Open Microsoft Store > Downloads to check them."));
        else if (output.Partial)
            issues.Add(new(SourceIssueKind.Command, "The Store returned incomplete results.", "Retry the scan."));
        if (output.Malformed > 0)
            issues.Add(new(SourceIssueKind.Parsing, $"The Store returned {output.Malformed} record(s) that could not be read."));
        return new(updates.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), issues);
    }

    public override async Task<UpdateResult> UpdateAsync(UpdateRequest request, ToolContext context,
        IProgress<ProcessOutputEvent>? output = null, CancellationToken cancellationToken = default)
    {
        Validate(request);
        // Always names one app: "store updates --apply" would update everything on the computer.
        var result = await Runner.RunAsync(new ProcessInvocation(context.ExecutablePath,
            Arguments(context, "update", request.PackageId, "--format", "jsonl", "--apply"), context.Environment,
            TimeSpan.FromMinutes(30), MaxCapturedOutputChars: ProcessRunner.DiagnosticCaptureLimit), output, cancellationToken);
        var parsed = StoreOutputParser.Parse(result.StdOut);
        if (!result.Success || !parsed.Completed) throw Failure("store update", result, parsed);
        return new();
    }

    public override async Task<IReadOnlyDictionary<string, UpdateVerification>> VerifyAsync(
        IReadOnlyList<UpdateRequest> requests, ToolContext context, CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, UpdateVerification>(StringComparer.OrdinalIgnoreCase);
        foreach (var request in requests)
        {
            Validate(request);
            var result = await Runner.RunAsync(new ProcessInvocation(context.ExecutablePath,
                Arguments(context, "update", request.PackageId, "--format", "jsonl"), context.Environment,
                TimeSpan.FromMinutes(1)), cancellationToken: cancellationToken);
            var product = StoreOutputParser.Parse(result.StdOut).Products.FirstOrDefault();
            results[request.Identity] = product?.Status switch
            {
                "AlreadyUpToDate" => new(true, product.Version, Evidence: $"Microsoft Store reports {product.Version} is up to date."),
                "StoreUpdateAvailable" or "ExternalUpdateAvailable" => new(false, product.Version,
                    new(request.PackageId, request.Name, product.Version, LatestVersion),
                    "Microsoft Store still offers this update. It may finish after the app is closed."),
                _ => new(false, product?.Version, Evidence: "Microsoft Store could not confirm the installed version."),
            };
        }
        return results;
    }

    private static SourceException Failure(string command, ProcessResult result, StoreOutput output) =>
        output.Error is { } error ? new(SourceIssueKind.Command, $"{command} failed: {error}")
        : !result.Success ? SourceSupport.CommandFailure(command, result)
        : new(SourceIssueKind.Parsing, $"{command} returned output PackMan could not read. Update Microsoft Store, then retry.");

    [GeneratedRegex(@"v?\d+(?:\.\d+){2,3}")]
    private static partial Regex VersionPattern();
}

internal sealed record StoreProduct(string Id, string Name, string Version, string Status);
internal sealed record StoreOutput(IReadOnlyList<StoreProduct> Products, bool Completed, bool Partial, int Malformed, string? Error);

/// <summary>Reads the Store command line's JSON Lines output (schema version 1).</summary>
internal static class StoreOutputParser
{
    internal static StoreOutput Parse(string output)
    {
        var products = new List<StoreProduct>();
        bool completed = false, partial = false;
        var malformed = 0;
        string? error = null;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
                switch (Text(root, "type"))
                {
                    case "item" or "result":
                        var id = Text(data, "storeId") ?? Text(data, "packageId");
                        if (id is null || Text(data, "status") is not { } status) { malformed++; break; }
                        products.Add(new(id, Text(data, "displayName") ?? id, Text(data, "version") ?? "Unknown", status));
                        break;
                    case "error":
                        error = Text(data, "message") ?? Text(data, "code");
                        break;
                    case "completed":
                        completed = Text(data, "status") == "succeeded";
                        partial = data.TryGetProperty("partial", out var value) && value.ValueKind == JsonValueKind.True;
                        break;
                }
            }
            catch (JsonException) { malformed++; }
        }
        return new(products, completed || partial, partial, malformed, error);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}

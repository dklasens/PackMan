using System.Text;
using PackMan.Models;
using PackMan.Services;
using PackMan.ViewModels;

namespace PackMan.Tests;

public sealed class WslTests
{
    private const string Launcher = @"C:\Windows\System32\wsl.exe";
    private static SourceInstanceKey Key(string distro) => new(SourceId.Apt, distro);

    [Fact]
    public void DiscoveryPreservesNamesAndExcludesManagedAndWsl1()
    {
        var text = "  NAME                STATE       VERSION\r\n"
            + "* Ubuntu              Stopped     2\r\n"
            + "  Debian  Dév         Running     2\r\n"
            + "  Old Ubuntu          Stopped     1\r\n"
            + "  docker-desktop      Running     2\r\n";
        var parsed = WslDiscoveryService.Parse(new(0, text, ""));
        Assert.Null(parsed.Issue);
        Assert.Equal(["Ubuntu", "Debian  Dév"], parsed.Distributions.Where(d => d.IsEligible).Select(d => d.Name));
        Assert.True(parsed.Distributions[0].IsDefault);
        Assert.Equal(text, ProcessRunner.DecodeProcessText(Encoding.Unicode.GetBytes(text)));
        Assert.Equal(text, ProcessRunner.DecodeProcessText(Encoding.UTF8.GetBytes(text)));
    }

    [Theory]
    [InlineData("Wsl/E_ACCESSDENIED", true)]
    [InlineData("Windows Subsystem for Linux has no installed distributions.", false)]
    [InlineData("Wsl/WSL_E_WSL_NOT_INSTALLED", false)]
    [InlineData("Unexpected output", true)]
    public void DiscoveryDistinguishesEmptyFromFailure(string output, bool issue)
    {
        var report = WslDiscoveryService.Parse(new(1, "", output));
        Assert.Equal(issue, report.Issue is not null);
        Assert.Empty(report.Distributions);
    }

    [Fact]
    public void AptParserRecognizesBothSummaryFormatsAndDebianVersions()
    {
        var report = AptSimulation.Parse(new(0,
            "2 upgraded, 0 newly installed, 0 to remove and 1 not upgraded.\n"
            + "Inst curl [7.88.1-1] (1:8.0~rc1-2 Ubuntu:24.04 [amd64])\n"
            + "Inst libfoo:arm64 [1.0] (2.0 Debian:13 [arm64])\n", ""));
        Assert.Empty(report.Issues);
        Assert.Equal(1, report.KeptBack);
        Assert.Equal("1:8.0~rc1-2", report.Changes[0].Target);
        Assert.Equal("arm64", report.Changes[1].Architecture);
        var modern = AptSimulation.Parse(new(0, "Summary:\n  Upgrading: 0, Installing: 0, Removing: 0, Not Upgrading: 0\n", ""));
        Assert.Empty(modern.Issues);
        Assert.Empty(modern.Changes);
    }

    [Theory]
    [InlineData("unexpected")]
    [InlineData("1 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.\nInst broken")]
    [InlineData("0 upgraded, 0 newly installed, 1 to remove and 0 not upgraded.\nRemv curl [1]")]
    [InlineData("The following packages will be DOWNGRADED:\n0 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.")]
    public void AptParserDoesNotTreatUnrecognizedOrUnsafeTransactionsAsClean(string output) =>
        Assert.NotEmpty(AptSimulation.Parse(new(0, output, "")).Issues);

    [Fact]
    public async Task DiscoveryDoesNotStartOrEnableDistributionsAndSettingsAreScoped()
    {
        var fixture = new WslFixture();
        var settings = new MemorySettings();
        var vm = CreateVm(fixture, settings);
        vm.DiscoverWslCommand.Execute(null); await Idle(vm);
        Assert.Equal(2, vm.SourceOptions.Count(o => o.IsWsl));
        Assert.All(vm.SourceOptions.Where(o => o.IsWsl), o => Assert.False(o.IsEnabled));
        Assert.All(fixture.Invocations, invocation => Assert.Equal("--list", invocation.Arguments[0]));
        vm.SourceOptions.Single(o => o.Key == Key("Ubuntu")).IsEnabled = true;
        Assert.Equal(["Ubuntu"], settings.GetEnabledWslDistributions());
        await Scan(vm);
        var package = Assert.Single(vm.Packages);
        Assert.Equal(Key("Ubuntu"), package.InstanceKey);
        Assert.DoesNotContain(fixture.Invocations, i => i.Arguments.Contains("Debian Dev"));
    }

    [Fact]
    public async Task SamePackageAcrossDistrosNeverCollidesOrSharesIgnoreRule()
    {
        var fixture = new WslFixture();
        var settings = EnabledSettings();
        var vm = CreateVm(fixture, settings);
        await Scan(vm);
        Assert.Equal(2, vm.Packages.Count);
        Assert.Equal(2, vm.Packages.Select(p => p.Id).Distinct().Count());
        Assert.Equal(2, vm.DetectedCount);
        var ubuntu = vm.Packages.Single(p => p.InstanceKey == Key("Ubuntu"));
        vm.IgnorePackageCommand.Execute(ubuntu);
        await Scan(vm);
        Assert.Equal(Key("Debian Dev"), Assert.Single(vm.Packages).InstanceKey);
        Assert.Equal(1, vm.IgnoredCount);
        vm.RemoveIgnoredCommand.Execute(vm.IgnoredUpdates.Single());
        await Scan(vm);
        Assert.Equal(2, vm.Packages.Count);
    }

    [Fact]
    public async Task SelectedAptUpdatesAreBatchedPerDistroAndVerifiedSeparately()
    {
        var fixture = new WslFixture();
        fixture.Packages["Ubuntu"]["wget"] = "1.0";
        var settings = EnabledSettings();
        var history = new UpdateHistoryStore(null);
        var vm = CreateVm(fixture, settings, history);
        var previews = new List<string>();
        vm.ConfirmWslTransaction = message => { previews.Add(message); return true; };
        await Scan(vm);
        Assert.Equal(3, vm.Packages.Count);
        Assert.All(vm.Packages, p => Assert.False(p.SupportsWindowsElevation));
        vm.RetryElevatedCommand.Execute(vm.Packages[0]);
        Assert.Empty(fixture.TerminalCalls);
        vm.UpdateSelectedCommand.Execute(null); await Idle(vm);
        Assert.Equal(3, vm.UpdateSummary!.Updated);
        Assert.Empty(vm.Packages);
        Assert.Equal(2, fixture.TerminalCalls.Count);
        Assert.Equal(2, previews.Count);
        var ubuntu = fixture.TerminalCalls.Single(c => c.Distro == "Ubuntu");
        Assert.Contains("curl=2.0", ubuntu.Args);
        Assert.Contains("wget=2.0", ubuntu.Args);
        Assert.Equal("/usr/bin/sudo", ubuntu.Args[0]);
        Assert.Contains("--no-remove", ubuntu.Args);
        Assert.Contains("--only-upgrade", ubuntu.Args);
        Assert.DoesNotContain("-y", ubuntu.Args);
        Assert.All(fixture.Invocations, i => Assert.False(i.Elevated));
        Assert.Equal(2, history.Read().Count(e => e.Distribution == "Ubuntu"));
        Assert.Single(history.Read(), e => e.Distribution == "Debian Dev");
        Assert.All(history.Read(), e => { Assert.Equal("2.0", e.InstalledVersion); Assert.Equal("amd64", e.Architecture); });
    }

    [Fact]
    public async Task DeclinedTerminalDoesNotModifyPackages()
    {
        var fixture = new WslFixture();
        var settings = new MemorySettings(); settings.SetSourceEnabled(Key("Ubuntu"), true);
        var vm = CreateVm(fixture, settings);
        vm.ConfirmWslTransaction = _ => false;
        await Scan(vm);
        vm.UpdateSelectedCommand.Execute(null); await Idle(vm);
        Assert.Empty(fixture.TerminalCalls);
        Assert.Equal(1, vm.UpdateSummary!.Cancelled);
        Assert.Equal("1.0", fixture.Packages["Ubuntu"]["curl"]);
    }

    [Fact]
    public async Task RefreshIsSeparateAndOnlyMarksSuccessfulIndexesFresh()
    {
        var fixture = new WslFixture();
        var settings = new MemorySettings(); settings.SetSourceEnabled(Key("Ubuntu"), true);
        var vm = CreateVm(fixture, settings);
        vm.ConfirmWslTransaction = _ => true;
        await Scan(vm);
        var source = vm.SourceOptions.Single(o => o.Key == Key("Ubuntu"));
        Assert.Contains("freshness", source.IssueText, StringComparison.OrdinalIgnoreCase);
        vm.RefreshWslIndexesCommand.Execute(source); await Idle(vm);
        Assert.Equal("update", Assert.Single(fixture.TerminalCalls).Args.Last());
        Assert.Contains("APT::Update::Error-Mode=any", fixture.TerminalCalls[0].Args);
        Assert.Equal(SourceScanStatus.Succeeded, source.State.Status);
        Assert.Equal("1.0", fixture.Packages["Ubuntu"]["curl"]);
    }

    [Fact]
    public async Task ExternalPlanChangeBlocksTerminalInsteadOfApplyingStalePreview()
    {
        var fixture = new WslFixture();
        var source = fixture.Discovery.CreateSource(new("Ubuntu", "Stopped", 2));
        var context = (await source.ProbeAsync()).Context!;
        var plan = await source.PrepareBatchAsync([new("curl", "curl", "2.0", Architecture: "amd64")], context, default);
        fixture.AddDependency = true;
        await Assert.ThrowsAsync<SourceException>(() => source.UpdateBatchAsync(plan, context, default));
        Assert.Empty(fixture.TerminalCalls);
    }

    [Fact]
    public async Task MissingOrHeldAndUnsupportedDistroAreNotActionable()
    {
        var fixture = new WslFixture();
        var source = fixture.Discovery.CreateSource(new("Ubuntu", "Stopped", 2));
        var context = (await source.ProbeAsync()).Context!;
        fixture.Held = true;
        await Assert.ThrowsAsync<SourceException>(() => source.PrepareBatchAsync([new("curl", "curl", "2.0")], context, default));
        fixture.Held = false;
        fixture.Packages["Ubuntu"].Remove("curl");
        fixture.Packages["Ubuntu"]["bash"] = "1.0";
        var verification = await source.VerifyAsync([new("curl", "curl", "2.0")], context);
        Assert.False(verification["curl"].IsSatisfied);
        fixture.Unsupported = true;
        Assert.False((await source.ProbeAsync()).IsAvailable);
    }

    [Fact]
    public async Task DpkgNativeOrderingIsUsedForVerificationAndNonzeroTerminalNeedsRecovery()
    {
        var fixture = new WslFixture { TerminalExitCode = 100 };
        var settings = new MemorySettings(); settings.SetSourceEnabled(Key("Ubuntu"), true);
        var vm = CreateVm(fixture, settings);
        vm.ConfirmWslTransaction = _ => true;
        await Scan(vm);
        vm.UpdateSelectedCommand.Execute(null); await Idle(vm);
        var row = Assert.Single(vm.Packages);
        Assert.True(row.NeedsVerificationOnly);
        Assert.Equal(HistoryOutcome.Unverified, vm.HistoryEntries.Single().Outcome);
        fixture.Packages["Ubuntu"]["curl"] = "3.0";
        vm.VerifyAgainCommand.Execute(row); await Idle(vm);
        Assert.Empty(vm.Packages);
        Assert.Contains(fixture.Invocations, i => i.Arguments.Contains("--compare-versions") && i.Arguments.Contains("3.0"));
        Assert.Single(fixture.TerminalCalls);
    }

    [Fact]
    public async Task CancellingWaitDoesNotPermitAnotherTransactionWhileTerminalIsActive()
    {
        var fixture = new WslFixture { BlockTerminal = true };
        var settings = new MemorySettings(); settings.SetSourceEnabled(Key("Ubuntu"), true);
        var vm = CreateVm(fixture, settings);
        vm.ConfirmWslTransaction = _ => true;
        await Scan(vm);
        vm.UpdateSelectedCommand.Execute(null);
        await fixture.TerminalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.CancelAndWaitAsync();
        var row = Assert.Single(vm.Packages);
        Assert.True(row.NeedsVerificationOnly);
        Assert.True(fixture.IsActive("Ubuntu"));
        vm.RetryFailedCommand.Execute(null); await Idle(vm);
        Assert.Single(fixture.TerminalCalls);
        Assert.True(row.NeedsVerificationOnly);
        fixture.ActiveDistribution = null;
        fixture.Packages["Ubuntu"]["curl"] = "2.0";
        vm.VerifyAgainCommand.Execute(row); await Idle(vm);
        Assert.Empty(vm.Packages);
    }

    [Fact]
    public async Task APreviouslyEnabledMissingDistributionRemainsAnExplicitSourceIssue()
    {
        var fixture = new WslFixture { UbuntuMissing = true };
        var settings = new MemorySettings(); settings.SetSourceEnabled(Key("Ubuntu"), true);
        var vm = CreateVm(fixture, settings);
        await Scan(vm);
        Assert.Empty(vm.Packages);
        Assert.Equal(ScanSummaryKind.AllUnavailable, vm.ScanSummary);
        Assert.True(vm.SourceOptions.Single(o => o.Key == Key("Ubuntu")).HasIssue);
        Assert.All(fixture.Invocations, i => Assert.Equal("--list", i.Arguments[0]));
    }

    [Fact]
    public async Task AlreadyExternallyUpgradedPackageIsVerifiedWithoutOpeningTerminal()
    {
        var fixture = new WslFixture();
        var settings = new MemorySettings(); settings.SetSourceEnabled(Key("Ubuntu"), true);
        var vm = CreateVm(fixture, settings);
        await Scan(vm);
        fixture.Packages["Ubuntu"]["curl"] = "2.0";
        vm.ConfirmWslTransaction = _ => throw new InvalidOperationException("No terminal transaction is required.");
        vm.UpdateSelectedCommand.Execute(null); await Idle(vm);
        Assert.Empty(fixture.TerminalCalls);
        Assert.Empty(vm.Packages);
        Assert.Equal(1, vm.UpdateSummary!.Verified);
        Assert.Equal(0, vm.UpdateSummary.Updated);
    }

    [Fact]
    public void PersistentSettingsKeepWindowsDefaultsAndWslOptInsSeparate()
    {
        var dir = Directory.CreateTempSubdirectory("PackMan-wsl-settings-");
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            File.WriteAllText(path, """{"Version":6,"DisabledSources":["Npm"],"IgnoredUpdates":["Npm:example"]}""");
            ISettingsService settings = new SettingsService(path);
            Assert.False(settings.IsSourceEnabled(new SourceInstanceKey(SourceId.Npm)));
            Assert.False(settings.IsSourceEnabled(Key("Ubuntu")));
            settings.SetSourceEnabled(Key("Ubuntu"), true);
            var distro = Key("Debian Dev");
            settings.SetSourceEnabled(distro, true);
            settings.SetSourceEnabled(Key("Ubuntu"), false);
            settings = new SettingsService(path);
            Assert.Equal(["Debian Dev"], settings.GetEnabledWslDistributions());
            Assert.Contains("Npm:example", settings.GetIgnoredUpdates());
            Assert.Null(settings.GetCachedContext(distro));
        }
        finally { dir.Delete(true); }
    }

    private static MainViewModel CreateVm(WslFixture fixture, MemorySettings settings, IUpdateHistoryStore? history = null) =>
        new([], settings, new StubSourceInstaller(), history: history, wslDiscovery: fixture.Discovery);

    private static MemorySettings EnabledSettings()
    {
        var settings = new MemorySettings();
        settings.SetSourceEnabled(Key("Ubuntu"), true);
        settings.SetSourceEnabled(Key("Debian Dev"), true);
        return settings;
    }

    private static async Task Scan(MainViewModel vm)
    { vm.ScanOrCancelCommand.Execute(null); await Idle(vm); }

    private static async Task Idle(MainViewModel vm)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (vm.IsBusy) await Task.Delay(10, limit.Token);
    }

    private sealed class WslFixture : IProcessRunner, IWslTerminalRunner
    {
        public Dictionary<string, Dictionary<string, string>> Packages { get; } = new()
        {
            ["Ubuntu"] = new() { ["curl"] = "1.0" },
            ["Debian Dev"] = new() { ["curl"] = "1.0" },
        };
        public List<ProcessInvocation> Invocations { get; } = [];
        public List<(string Distro, IReadOnlyList<string> Args)> TerminalCalls { get; } = [];
        public bool Held { get; set; }
        public bool Unsupported { get; set; }
        public bool AddDependency { get; set; }
        public bool UbuntuMissing { get; set; }
        public bool BlockTerminal { get; set; }
        public string? ActiveDistribution { get; set; }
        public TaskCompletionSource TerminalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int TerminalExitCode { get; set; }
        public WslDiscoveryService Discovery => new(this, this, Launcher, _ => true);
        public bool IsActive(string distribution) => ActiveDistribution == distribution;

        public async Task<int> RunAsync(string launcher, string distribution, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TerminalCalls.Add((distribution, arguments));
            if (BlockTerminal)
            {
                ActiveDistribution = distribution;
                TerminalStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            if (TerminalExitCode == 0)
                foreach (var spec in arguments.Where(a => a.Contains('=') && !a.StartsWith("APT::", StringComparison.Ordinal)))
                {
                    var parts = spec.Split('=');
                    if (Packages[distribution].ContainsKey(parts[0])) Packages[distribution][parts[0]] = parts[1];
                }
            return TerminalExitCode;
        }

        public Task<ProcessResult> RunAsync(ProcessInvocation invocation, IProgress<ProcessOutputEvent>? output = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add(invocation);
            var args = invocation.Arguments.ToArray();
            ProcessResult result;
            if (args[0] == "--list")
                result = new(0, "NAME          STATE     VERSION\n"
                    + (UbuntuMissing ? "" : "* Ubuntu      Stopped   2\n")
                    + "  Debian Dev  Running   2\n  Old         Stopped   1\n  docker-desktop  Running  2\n", "");
            else
            {
                var distro = args[1];
                var command = args[5];
                if (command == "/bin/cat" && args[6] == "/etc/os-release")
                    result = new(0, $"ID={(Unsupported ? "fedora" : distro == "Ubuntu" ? "ubuntu" : "debian")}", "");
                else if (command == "/bin/cat") result = new(0, new string('1', 32), "");
                else if (command == "/usr/bin/id") result = new(0, "1000", "");
                else if (command == "/usr/bin/dpkg-query")
                    result = new(0, string.Join("\n", Packages[distro].Select(p => $"{p.Key}\tamd64\tinstalled\t{(Held ? "hold" : "install")}\tok\t{p.Value}")), "");
                else if (command == "/usr/bin/dpkg")
                    result = new(decimal.Parse(args[7], System.Globalization.CultureInfo.InvariantCulture) >= decimal.Parse(args[9], System.Globalization.CultureInfo.InvariantCulture) ? 0 : 1, "", "");
                else if (command == "/usr/bin/apt-get" && args.Contains("--version")) result = new(0, "apt 2.7.14 (amd64)", "");
                else if (command == "/usr/bin/apt-get" && args.Contains("--simulate"))
                {
                    var upgrade = args.Contains("upgrade");
                    var pending = Packages[distro].Where(p => p.Value == "1.0" && !Held && (upgrade || args.Contains(p.Key + "=2.0"))).ToList();
                    var changes = string.Join("\n", pending.Select(p => $"Inst {p.Key} [{p.Value}] (2.0 example [amd64])"));
                    var add = !upgrade && AddDependency;
                    if (add) changes += "\nInst new-dependency (3.0 example [amd64])";
                    result = new(0, $"{pending.Count} upgraded, {(add ? 1 : 0)} newly installed, 0 to remove and {(Held ? 1 : 0)} not upgraded.\n{changes}", "");
                }
                else throw new InvalidOperationException("Unexpected fixture command: " + string.Join(" ", args));
            }
            return Task.FromResult(result);
        }
    }
}

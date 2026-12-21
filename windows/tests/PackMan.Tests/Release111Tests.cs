using System.Collections.Concurrent;
using System.Windows.Threading;
using PackMan.Models;
using PackMan.Services;
using PackMan.ViewModels;

namespace PackMan.Tests;

public sealed class Release111Tests
{
    private static readonly ToolContext Context = new("C:\\tools\\tool.exe", "1", ToolResolutionOrigin.Custom, []);

    // ---- Elevated helper ----

    [Theory]
    [InlineData("C:\\w\\winget.exe", true, "upgrade", "--id", "X")]
    [InlineData("C:\\w\\winget.exe", false, "settings", "--enable", "X")]
    [InlineData("winget.exe", false, "upgrade", "--id", "X")]
    [InlineData("C:\\c\\choco.exe", true, "upgrade", "git", "--yes")]
    [InlineData("C:\\c\\choco.exe", false, "source", "add")]
    [InlineData("C:\\n\\npm.cmd", true, "install", "-g", "x@1")]
    [InlineData("C:\\n\\npm.cmd", false, "exec", "x")]
    [InlineData("C:\\p\\python.exe", true, "-m", "pip", "install", "x==1")]
    [InlineData("C:\\p\\python.exe", false, "-c", "print(1)")]
    [InlineData("C:\\d\\dotnet.exe", true, "tool", "update", "--global", "x")]
    [InlineData("C:\\d\\dotnet.exe", false, "run")]
    [InlineData("C:\\Windows\\System32\\cmd.exe", false, "/c", "echo hi")]
    [InlineData("powershell.exe", false, "-NoProfile", "-Command", "echo hi")]
    public void HelperOnlyRunsPackageManagerOperations(string file, bool allowed, params string[] arguments) =>
        Assert.Equal(allowed, ElevatedCommandPolicy.Authorize(new(file, arguments)) is not null);

    [Fact]
    public void HelperRunsPackMansOwnScriptsThroughTheSystemPowerShell()
    {
        foreach (var script in new[] { ChocoSource.CacheCleanupArguments, SourceInstaller.ChocolateyInstallArguments })
        {
            var authorized = ElevatedCommandPolicy.Authorize(new("powershell.exe", script));
            Assert.NotNull(authorized);
            Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.System), authorized!.FileName,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task HelperRefusesACommandButStaysAvailable()
    {
        var helper = new InProcessHelper(authorize: invocation => invocation.Arguments.Contains("blocked") ? null : invocation);
        using var broker = new ElevationBroker(helper.Launch);
        var refused = await Assert.ThrowsAsync<SourceException>(() => broker.RunAsync(Echo("blocked"), null, default));
        Assert.Contains("only runs", refused.Message);
        Assert.Equal("fine", (await broker.RunAsync(Echo("fine"), null, default)).StdOut.Trim());
        Assert.Equal(1, helper.Launches);
    }

    [Fact]
    public async Task OneApprovalCoversOverlappingCommandsAndKeepsTheirOutputApart()
    {
        var helper = new InProcessHelper();
        using var broker = new ElevationBroker(helper.Launch);
        broker.BeginRun();
        await broker.PrepareAsync(default);
        var outputs = Enumerable.Range(0, 4).Select(_ => new ConcurrentQueue<string>()).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => broker.RunAsync(
            Command($"echo start{i}& ping -n 3 127.0.0.1 >nul& echo end{i}"),
            new DelegateProgress<ProcessOutputEvent>(item => outputs[i].Enqueue(item.Line)), default)));
        // Each command waits about two seconds, so running them in turn would need about eight.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), $"Took {clock.Elapsed}.");
        for (var i = 0; i < 4; i++)
        {
            Assert.Contains($"end{i}", results[i].StdOut);
            Assert.Equal([$"start{i}", $"end{i}"], outputs[i].Select(line => line.Trim()).Where(line => line.Length > 0));
        }
        Assert.Equal(1, helper.Launches);
        broker.EndRun();
        Assert.Equal(0, await helper.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task CancellingOneElevatedCommandLeavesTheOthersRunning()
    {
        var helper = new InProcessHelper();
        using var broker = new ElevationBroker(helper.Launch);
        using var cancellation = new CancellationTokenSource();
        var cancelled = broker.RunAsync(Command("ping -n 20 127.0.0.1 >nul"), null, cancellation.Token);
        var other = broker.RunAsync(Command("ping -n 2 127.0.0.1 >nul& echo done"), null, default);
        cancellation.CancelAfter(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("done", (await other.WaitAsync(TimeSpan.FromSeconds(10))).StdOut);
    }

    [Fact]
    public async Task DecliningOnceIsNotAskedAgainUntilTheNextRun()
    {
        var prompts = 0;
        using var broker = new ElevationBroker(_ => { prompts++; throw new ElevationDeclinedException(); });
        broker.BeginRun();
        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<ElevationDeclinedException>(() => broker.RunAsync(Echo("x"), null, default));
        Assert.Equal(1, prompts);
        broker.EndRun();
        broker.BeginRun();
        await Assert.ThrowsAsync<ElevationDeclinedException>(() => broker.RunAsync(Echo("x"), null, default));
        Assert.Equal(2, prompts);
    }

    // ---- WinGet ----

    [Fact]
    public async Task WingetPlansElevationForMachinePackagesOnly()
    {
        var runner = new StubRunner();
        runner.Enqueue(new(0, "Name         Id                      Version  Source\n"
            + "----------------------------------------------------\n"
            + "Git          Git.Git                 2.51.0   winget\n"
            + "Long         Vendor.VeryLongPackage… 1.0      winget\n", ""));
        var source = new WingetSource(new StubResolver(), runner, new MemorySettings());
        var plan = await source.PlanElevationAsync([new("Git.Git", "Git", "2.52.0", Repository: "winget"),
            new("Vendor.VeryLongPackageName", "Long", "2", Repository: "winget"),
            new("User.App", "User", "2", Repository: "winget"),
            new("Git.Git", "Store copy", "2", Repository: "msstore")], Context);
        Assert.Equal(["winget:Git.Git", "winget:Vendor.VeryLongPackageName"], plan.Order());
        Assert.Contains("machine", runner.Invocations.Single().Arguments);
    }

    [Fact]
    public void WingetFooterAboutUnknownVersionsIsNotABrokenRecord()
    {
        var parsed = WingetUpgradeParser.Parse("Name             Id                  Version Available Source\n"
            + "-------------------------------------------------------------\n"
            + "HandBrake 1.11.2 HandBrake.HandBrake 1.11.2  1.12.0    winget\n1 upgrades available.\n"
            + "1 package(s) have version numbers that cannot be determined. Use --include-unknown to see all results.\n");
        Assert.Single(parsed.Rows);
        Assert.Equal(0, parsed.RejectedRows);
    }

    [Fact]
    public async Task WingetReportsInstallersThatRefuseAdministratorMode()
    {
        var runner = new StubRunner();
        runner.Enqueue(new(unchecked((int)0x8A150056), "The installer cannot be run from an administrator context.", ""));
        var source = new WingetSource(new StubResolver(), runner, new MemorySettings());
        await Assert.ThrowsAsync<ElevationProhibitedException>(() =>
            source.UpdateAsync(new("Spotify.Spotify", "Spotify", "2", Elevated: true), Context));
    }

    [Fact]
    public void WingetKeepsLargeInstallersLastAndItselfAlone()
    {
        var source = new WingetSource(new StubResolver(), new StubRunner(), new MemorySettings());
        Assert.True(source.UpdateOrder(new("Microsoft.VisualStudio.2022.Community", "VS", "2"))
            > source.UpdateOrder(new("Microsoft.VisualStudioCode", "Code", "2")));
        Assert.True(source.RunsAlone(new("Microsoft.AppInstaller", "App Installer", "2")));
    }

    // ---- Update runs ----

    [Fact]
    public Task WingetUpdatesOverlapUpToTheLimitWithLargeOnesLast() => OnUiThread(async () =>
    {
        var started = new List<string>();
        int active = 0, peak = 0;
        var source = new StubSource(SourceId.Winget, Report("big", "a", "b", "c", "d"), async request =>
        {
            started.Add(request.PackageId);
            peak = Math.Max(peak, ++active);
            await Task.Delay(40);
            active--;
        }) { MaxParallelUpdates = 3, WindowsInstaller = true, Order = r => r.PackageId == "big" ? 1 : 0 };
        var vm = await UpdateAll([source]);
        Assert.Equal(3, peak);
        Assert.Equal(["a", "b", "c", "d", "big"], started);
        Assert.Equal(5, vm.UpdateSummary!.Updated);
        Assert.Equal(5, vm.UpdatesFinished);
        Assert.Empty(vm.Packages);
    });

    [Fact]
    public Task IndependentSourcesRunSideBySideButInstallersDoNot() => OnUiThread(async () =>
    {
        var active = new HashSet<SourceId>();
        bool npmWithWinget = false, installersTogether = false;
        StubSource Source(SourceId id, bool installer) => new(id, Report("p"), async _ =>
        {
            active.Add(id);
            npmWithWinget |= active.Contains(SourceId.Npm) && active.Contains(SourceId.Winget);
            installersTogether |= active.Contains(SourceId.Chocolatey) && active.Contains(SourceId.Winget);
            await Task.Delay(60);
            active.Remove(id);
        }) { WindowsInstaller = installer };
        await UpdateAll([Source(SourceId.Winget, true), Source(SourceId.Chocolatey, true), Source(SourceId.Npm, false)]);
        Assert.True(npmWithWinget);
        Assert.False(installersTogether);
    });

    [Fact]
    public Task NpmWaitsWhileWingetReplacesNode() => OnUiThread(async () =>
    {
        var order = new List<string>();
        var winget = new StubSource(SourceId.Winget, Report("OpenJS.NodeJS.LTS"), async _ =>
        { await Task.Delay(50); order.Add("node"); }) { WindowsInstaller = true };
        var npm = new StubSource(SourceId.Npm, Report("typescript"), _ => { order.Add("npm"); return Task.CompletedTask; });
        await UpdateAll([npm, winget]);
        Assert.Equal(["node", "npm"], order);
    });

    [Fact]
    public Task ApprovalIsRequestedOnceBeforeAnyInstallStarts() => OnUiThread(async () =>
    {
        var broker = new RecordingBroker();
        var requests = new List<UpdateRequest>();
        var source = new StubSource(SourceId.Winget, Report("machine1", "machine2", "user"), request =>
        {
            Assert.Equal(1, broker.Prepared);
            requests.Add(request);
            return Task.CompletedTask;
        }) { MaxParallelUpdates = 3, WindowsInstaller = true, NeedsElevation = r => r.PackageId.StartsWith("machine") };
        await UpdateAll([source], broker);
        Assert.Equal(1, broker.Prepared);
        Assert.Equal(["machine1", "machine2"], requests.Where(r => r.Elevated).Select(r => r.PackageId));
        Assert.Equal("user", requests.Single(r => !r.Elevated).PackageId);
        Assert.Equal(broker.Begun, broker.Ended);
    });

    [Fact]
    public Task DecliningApprovalSkipsAdministratorUpdatesOnly() => OnUiThread(async () =>
    {
        var broker = new RecordingBroker { Error = new ElevationDeclinedException() };
        var ran = new List<string>();
        var source = new StubSource(SourceId.Winget, Report("machine1", "machine2", "user"), request =>
        { ran.Add(request.PackageId); return Task.CompletedTask; })
        { MaxParallelUpdates = 3, NeedsElevation = r => r.PackageId.StartsWith("machine") };
        var vm = await UpdateAll([source], broker);
        Assert.Equal(["user"], ran);
        Assert.Equal(1, broker.Prepared);
        Assert.Equal(1, vm.UpdateSummary!.Updated);
        Assert.Equal(2, vm.UpdateSummary.Cancelled);
        Assert.All(vm.Packages, package => Assert.Equal(UpdateStatus.Cancelled, package.Status));
    });

    [Fact]
    public Task StandardAccountsAreNotAskedForASharedApproval() => OnUiThread(async () =>
    {
        var broker = new RecordingBroker { KeepsCurrentUser = false };
        var elevated = new List<bool>();
        var source = new StubSource(SourceId.Winget, Report("machine"), request =>
        { elevated.Add(request.Elevated); return Task.CompletedTask; }) { NeedsElevation = _ => true };
        await UpdateAll([source], broker);
        Assert.Equal(0, broker.Prepared);
        Assert.Equal([false], elevated);
    });

    [Fact]
    public Task InstallersThatRefuseAdministratorModeAreRetriedWithoutIt() => OnUiThread(async () =>
    {
        var attempts = new List<bool>();
        var source = new StubSource(SourceId.Winget, Report("app"), request =>
        {
            attempts.Add(request.Elevated);
            return request.Elevated ? Task.FromException(new ElevationProhibitedException("no")) : Task.CompletedTask;
        }) { NeedsElevation = _ => true };
        var vm = await UpdateAll([source], new RecordingBroker());
        Assert.Equal([true, false], attempts);
        Assert.Equal(1, vm.UpdateSummary!.Updated);
    });

    [Fact]
    public Task CancellingStopsQueuedUpdatesAndReportsProgressMeanwhile() => OnUiThread(async () =>
    {
        var started = 0;
        var release = new TaskCompletionSource();
        var source = new StubSource(SourceId.Winget, Report("a", "b", "c", "d"), async _ =>
        { started++; await release.Task; throw new OperationCanceledException(); }) { MaxParallelUpdates = 2 };
        var vm = new MainViewModel([source], new MemorySettings(), new StubSourceInstaller());
        vm.ScanOrCancelCommand.Execute(null); await Idle(vm);
        vm.UpdateSelectedCommand.Execute(null);
        while (started < 2) await Task.Delay(5);
        Assert.True(vm.IsUpdating);
        Assert.Contains("0 of 4 done", vm.StatusText);
        Assert.Contains("a, b", vm.StatusText);
        vm.ScanOrCancelCommand.Execute(null);
        release.SetResult();
        await Idle(vm);
        Assert.Equal(2, started);
        Assert.Equal(2, vm.UpdateSummary!.Cancelled);
        Assert.Equal(2, vm.UpdateSummary.NotStarted);
    });

    // ---- Microsoft Store ----

    private const string StoreDone = "{\"schemaVersion\":1,\"command\":\"updates\",\"type\":\"completed\",\"data\":{\"status\":\"succeeded\",\"count\":0,\"partial\":false}}";
    private static string StoreItem(string id, string name, string status) =>
        $"{{\"schemaVersion\":1,\"command\":\"updates\",\"type\":\"item\",\"data\":{{\"storeId\":\"{id}\",\"packageId\":\"Pub.{id}_abc\",\"displayName\":\"{name}\",\"version\":\"1.0\",\"status\":\"{status}\"}}}}\n";

    [Fact]
    public async Task StoreScanSeparatesUpdatesFromUncheckedApps()
    {
        var runner = new StubRunner();
        runner.Enqueue(new(0, StoreItem("9A", "One", "StoreUpdateAvailable") + StoreItem("XPB", "Two", "ExternalUpdateAvailable")
            + StoreItem("9C", "Three", "AlreadyUpToDate") + StoreItem("9D", "Four", "UpdateCheckInconclusive") + StoreDone, ""));
        var report = await new StoreSource(new StubResolver(), runner).ScanAsync(Context);
        Assert.Equal(["9A", "XPB"], report.Updates.Select(u => u.Id));
        Assert.All(report.Updates, update => Assert.Equal("Latest", update.AvailableVersion));
        Assert.Contains("1 app(s)", Assert.Single(report.Issues).Message);
        Assert.DoesNotContain("--apply", runner.Invocations.Single().Arguments);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Everything is fine")]
    [InlineData("{\"type\":\"item\",\"data\":{\"storeId\":\"9A\",\"status\":\"StoreUpdateAvailable\"}}")]
    public async Task IncompleteStoreOutputIsNeverReportedAsUpToDate(string output)
    {
        var runner = new StubRunner(); runner.Enqueue(new(0, output, ""));
        await Assert.ThrowsAsync<SourceException>(() => new StoreSource(new StubResolver(), runner).ScanAsync(Context));
    }

    [Fact]
    public async Task UnknownStoreStatusIsReported()
    {
        var runner = new StubRunner(); runner.Enqueue(new(0, StoreItem("9A", "One", "SomethingNew") + StoreDone, ""));
        var report = await new StoreSource(new StubResolver(), runner).ScanAsync(Context);
        Assert.Empty(report.Updates);
        Assert.Contains("SomethingNew", Assert.Single(report.Issues).Message);
    }

    [Fact]
    public async Task StoreUpdatesOneNamedAppAndSurfacesItsError()
    {
        var runner = new StubRunner();
        runner.Enqueue(new(0, StoreDone, ""));
        runner.Enqueue(new(2, "{\"type\":\"error\",\"data\":{\"code\":\"update_failed\",\"message\":\"App is in use.\"}}\n"
            + "{\"type\":\"completed\",\"data\":{\"status\":\"failed\",\"count\":0,\"partial\":false}}", ""));
        var source = new StoreSource(new StubResolver(), runner);
        await source.UpdateAsync(new("9A", "One", "Latest"), Context);
        Assert.Equal(["update", "9A", "--format", "jsonl", "--apply"], runner.Invocations[0].Arguments);
        var failure = await Assert.ThrowsAsync<SourceException>(() => source.UpdateAsync(new("9A", "One", "Latest"), Context));
        Assert.Contains("App is in use.", failure.Message);
    }

    [Fact]
    public async Task StoreVerificationNeedsAPositiveAnswer()
    {
        var runner = new StubRunner();
        foreach (var status in new[] { "AlreadyUpToDate", "StoreUpdateAvailable", "UpdateCheckInconclusive" })
            runner.Enqueue(new(0, StoreItem("9A", "One", status) + StoreDone, ""));
        var result = await new StoreSource(new StubResolver(), runner).VerifyAsync(
            [new("9A", "One", "Latest"), new("9B", "Two", "Latest"), new("9C", "Three", "Latest")], Context);
        Assert.True(result["9A"].IsSatisfied);
        Assert.NotNull(result["9B"].StillOutdated);
        Assert.False(result["9C"].IsSatisfied);
        Assert.Null(result["9C"].StillOutdated);
    }

    [Fact]
    public Task AppsOfferedByBothSourcesOnlySelectTheWingetEntry() => OnUiThread(async () =>
    {
        var winget = new StubSource(SourceId.Winget, new([new("CrystalDewWorld.CrystalDiskInfo", "CrystalDiskInfo 9.9.5", "9.9.5", "9.9.6"),
            new("9SAME", "Renamed", "1", "2", Repository: "msstore")], []));
        var store = new StubSource(SourceId.Store, new([new("XP8", "CrystalDiskInfo", "9.9.5", "Latest"),
            new("9SAME", "Other name", "1", "Latest"), new("9ONLY", "Store Only", "1", "Latest")], []));
        var vm = new MainViewModel([store, winget], new MemorySettings(), new StubSourceInstaller());
        vm.ScanOrCancelCommand.Execute(null); await Idle(vm);
        Assert.Equal(["9ONLY"], vm.Packages.Where(p => p.SourceId == SourceId.Store && p.IsSelected).Select(p => p.PackageId));
        Assert.All(vm.Packages.Where(p => p.SourceId == SourceId.Winget), p => Assert.True(p.IsSelected));
    });

    // ---- Rustup ----

    private const string RustupOutput = """
        stable-x86_64-pc-windows-gnu - update available: 1.98.0 (88d9e12ae 2026-08-18) -> 1.100.1 (20ddd0171 2026-11-25)
        1.90.0-x86_64-pc-windows-msvc - up to date: 1.90.0 (1159e78c4 2025-09-14)
        nightly-x86_64-pc-windows-msvc - update available: 1.101.0-nightly (aaaaaaaaa 2026-12-01) -> 1.101.0-nightly (bbbbbbbbb 2026-12-20)
        rustup - update available : 1.29.3 -> 1.29.4
        """;

    [Fact]
    public async Task RustupScanAcceptsTheUpdatesAvailableExitCode()
    {
        var runner = new StubRunner(); runner.Enqueue(new(100, RustupOutput, ""));
        var report = await new RustupSource(new StubResolver(), runner).ScanAsync(Context);
        Assert.Empty(report.Issues);
        Assert.Equal([("stable-x86_64-pc-windows-gnu", "1.98.0", "1.100.1"),
            ("nightly-x86_64-pc-windows-msvc", "1.101.0-nightly+2026-12-01", "1.101.0-nightly+2026-12-20"),
            ("rustup", "1.29.3", "1.29.4")], report.Updates.Select(u => (u.Id, u.CurrentVersion, u.AvailableVersion)));
    }

    [Fact]
    public async Task RustupReportsUnreadableLinesAndRealFailures()
    {
        var runner = new StubRunner();
        runner.Enqueue(new(0, "stable - something else entirely", ""));
        runner.Enqueue(new(1, "", "error: could not download"));
        var source = new RustupSource(new StubResolver(), runner);
        Assert.Single((await source.ScanAsync(Context)).Issues);
        await Assert.ThrowsAsync<SourceException>(() => source.ScanAsync(Context));
    }

    [Fact]
    public async Task RustupUpdatesToolchainsSeparatelyFromItself()
    {
        var runner = new StubRunner();
        runner.Enqueue(new(0, "", "")); runner.Enqueue(new(0, "", ""));
        var source = new RustupSource(new StubResolver(), runner);
        await source.UpdateAsync(new("stable-x86_64-pc-windows-gnu", "Rust", "1.100.1", Elevated: false), Context);
        await source.UpdateAsync(new("rustup", "rustup", "1.29.4"), Context);
        Assert.Equal(["update", "stable-x86_64-pc-windows-gnu", "--no-self-update"], runner.Invocations[0].Arguments);
        Assert.Equal(["self", "update"], runner.Invocations[1].Arguments);
        Assert.True(source.RunsAlone(new("rustup", "rustup", "1.29.4")));
    }

    [Fact]
    public async Task RustupVerificationUsesTheInstalledToolchain()
    {
        var runner = new StubRunner(); runner.Enqueue(new(100, RustupOutput, ""));
        var result = await new RustupSource(new StubResolver(), runner).VerifyAsync(
            [new("1.90.0-x86_64-pc-windows-msvc", "a", "1.90.0"), new("rustup", "rustup", "1.29.4"), new("gone", "gone", "1")], Context);
        Assert.True(result["1.90.0-x86_64-pc-windows-msvc"].IsSatisfied);
        Assert.Equal("1.29.3", result["rustup"].StillOutdated!.CurrentVersion);
        Assert.False(result["gone"].IsSatisfied);
    }

    // ---- Optional sources ----

    [Theory]
    [InlineData(SourceIssueKind.Unavailable, ScanSummaryKind.UpToDate)]
    [InlineData(SourceIssueKind.Configuration, ScanSummaryKind.CompletedWithIssues)]
    public Task AMissingOptionalToolIsNotAProblemButABrokenOneIs(SourceIssueKind kind, ScanSummaryKind expected) => OnUiThread(async () =>
    {
        var npm = new StubSource(SourceId.Npm, SourceScanReport.Empty);
        var rustup = new StubSource(SourceId.Rustup, SourceScanReport.Empty,
            probe: () => Task.FromResult(SourceProbe.Unavailable(new(kind, "x")))) { Optional = true };
        var vm = new MainViewModel([npm, rustup], new MemorySettings(), new StubSourceInstaller());
        vm.ScanOrCancelCommand.Execute(null); await Idle(vm);
        Assert.Equal(expected, vm.ScanSummary);
    });

    // ---- Support ----

    private static SourceScanReport Report(params string[] ids) =>
        new(ids.Select(id => new PackageInfo(id, id, "1", "2")).ToList(), []);

    private static async Task<MainViewModel> UpdateAll(IEnumerable<IPackageSource> sources, IElevationBroker? broker = null)
    {
        var vm = new MainViewModel(sources, new MemorySettings(), new StubSourceInstaller(), elevation: broker);
        vm.ScanOrCancelCommand.Execute(null); await Idle(vm);
        vm.UpdateSelectedCommand.Execute(null); await Idle(vm);
        return vm;
    }

    private static async Task Idle(MainViewModel vm)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (vm.IsBusy) await Task.Delay(5, limit.Token);
    }

    // Overlapping updates rely on the UI thread for ordering, so these tests run on a real dispatcher.
    private static Task OnUiThread(Func<Task> test)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await test(); completion.SetResult(); }
                catch (Exception ex) { completion.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static ProcessInvocation Command(string command) =>
        new("cmd.exe", ["/d", "/c", command], Timeout: TimeSpan.FromSeconds(30));
    private static ProcessInvocation Echo(string text) => new("cmd.exe", ["/d", "/c", "echo", text], Timeout: TimeSpan.FromSeconds(30));

    private sealed class InProcessHelper(Func<ProcessInvocation, ProcessInvocation?>? authorize = null)
    {
        public int Launches { get; private set; }
        public Task<int> Completion { get; private set; } = Task.FromResult(-1);
        public ElevationBroker.HelperHandle Launch(string pipeName)
        {
            Launches++;
            Completion = ElevationBroker.RunHelperCoreAsync(pipeName, authorize ?? (invocation => invocation));
            return new(() => Completion.IsCompleted, () => { }, () => { });
        }
    }

    private sealed class RecordingBroker : IElevationBroker
    {
        public Exception? Error { get; init; }
        public bool KeepsCurrentUser { get; init; } = true;
        public int Prepared { get; private set; }
        public int Begun { get; private set; }
        public int Ended { get; private set; }
        public void BeginRun() => Begun++;
        public void EndRun() => Ended++;
        public Task PrepareAsync(CancellationToken cancellationToken)
        {
            Prepared++;
            return Error is null ? Task.CompletedTask : Task.FromException(Error);
        }
        public Task<ProcessResult> RunAsync(ProcessInvocation invocation, IProgress<ProcessOutputEvent>? output,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}

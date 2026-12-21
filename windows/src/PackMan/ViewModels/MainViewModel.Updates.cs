using CommunityToolkit.Mvvm.ComponentModel;
using PackMan.Models;
using PackMan.Services;

namespace PackMan.ViewModels;

// All state here is confined to the UI thread: lanes overlap while awaiting package managers,
// but their continuations never run at the same time.
public partial class MainViewModel
{
    private readonly List<string> _activeUpdates = [];
    [ObservableProperty] private int _updatesFinished;
    [ObservableProperty] private string? _updateStage;

    public bool IsUpdating => Operation == AppOperationKind.Updating;
    public string UpdateProgressText => UpdateStage
        ?? (UpdatesFinished >= OperationTotal ? "Verifying installed versions…"
            : $"Updating • {UpdatesFinished} of {OperationTotal} done" + (CurrentItem is null ? "…" : $" • {CurrentItem}"));

    private sealed class UpdateRun(IReadOnlyList<(PackageUpdate Package, bool Elevated)> selected,
        bool interactive, bool verifyOnly, CancellationToken cancellationToken)
    {
        public IReadOnlyList<(PackageUpdate Package, bool Elevated)> Selected { get; } = selected;
        public bool Interactive { get; } = interactive;
        public bool VerifyOnly { get; } = verifyOnly;
        public CancellationToken Token { get; } = cancellationToken;
        public Dictionary<string, UpdateHistoryEntry> History { get; } = [];
        public HashSet<string> Elevated { get; } = selected.Where(i => i.Elevated).Select(i => i.Package.Id).ToHashSet();
        public HashSet<string> Attempted { get; } = [];
        public HashSet<string> Succeeded { get; } = [];
        public HashSet<string> VerificationOnly { get; } = [];
        public Dictionary<string, string?> InstalledVersions { get; } = [];
        /// <summary>Set when approval was declined or the helper failed; applies to every elevated update.</summary>
        public Exception? ElevationError { get; set; }
        public int Updated, Failed, Cancelled, VerificationFailed;
        public bool OnlyVerifies(PackageUpdate package) => VerifyOnly || package.NeedsVerificationOnly;
    }

    private async Task RunUpdatesAsync(IReadOnlyList<(PackageUpdate Package, bool Elevated)> selected,
        CancellationToken cancellationToken, bool interactive = false, bool verifyOnly = false)
    {
        OperationCompleted = 0;
        UpdatesFinished = 0;
        OperationTotal = selected.Count;
        UpdateStage = verifyOnly ? "Verifying installed versions…" : null;
        _activeUpdates.Clear();
        Operation = AppOperationKind.Updating;
        UpdateSummary = null;
        IsLogVisible = true;
        AppendLog($"{(verifyOnly ? "Verifying" : "Updating")} {selected.Count} selected package(s).");
        var run = new UpdateRun(selected, interactive, verifyOnly, cancellationToken);
        var runId = Guid.NewGuid();
        foreach (var (package, _) in selected)
            run.History[package.Id] = new UpdateHistoryEntry(
                Guid.NewGuid(), runId, DateTimeOffset.Now, null, package.SourceId, package.PackageId,
                package.Name, package.Repository, package.CurrentVersion, package.AvailableVersion,
                null, HistoryOutcome.NotStarted, package.Restart, null, null, package.ToolPath, "",
                package.InstanceKey.Distribution, package.Architecture);
        await SaveHistoryAsync(run.History.Values);
        try
        {
            if (!verifyOnly && !interactive) await PlanElevationAsync(run);
            await RunLanesAsync(run);
        }
        finally { UpdateStage = null; }

        var finishedHistory = new List<UpdateHistoryEntry>();
        foreach (var (package, _) in selected)
        {
            var didStart = run.Attempted.Contains(package.Id);
            var result = run.Succeeded.Contains(package.Id)
                ? (run.VerificationOnly.Contains(package.Id) ? HistoryOutcome.Verified : HistoryOutcome.Updated)
                : !didStart ? HistoryOutcome.NotStarted
                : package.Status == UpdateStatus.Cancelled ? HistoryOutcome.Cancelled
                : package.NeedsVerificationOnly ? HistoryOutcome.Unverified : HistoryOutcome.Failed;
            finishedHistory.Add(run.History[package.Id] with { FinishedAt = DateTimeOffset.Now, Outcome = result,
                InstalledVersion = run.InstalledVersions.GetValueOrDefault(package.Id), Restart = package.Restart,
                Evidence = package.VerificationEvidence, Message = package.StatusMessage, Output = package.CommandOutput });
        }
        await SaveHistoryAsync(finishedHistory);
        var verified = run.VerificationOnly.Count(run.Succeeded.Contains);
        UpdateSummary = new(run.Updated - verified, run.Failed, run.Cancelled, run.VerificationFailed,
            selected.Count - run.Attempted.Count, selected.Count(i => i.Package.Restart != RestartState.None), verified);
        ScanSummary = HasSourceIssues ? ScanSummaryKind.CompletedWithIssues
            : SourceOptions.Any(o => o.IsEnabled && o.State.Status != SourceScanStatus.Succeeded && !o.IsNotInstalled) ? ScanSummaryKind.NeedsScan
            : UpdateCount == 0 ? ScanSummaryKind.UpdatesCompleted : ScanSummaryKind.UpdatesAvailable;
        AppendLog(cancellationToken.IsCancellationRequested ? "Update run cancelled." : "Update run finished.",
            run.Failed + run.VerificationFailed + run.Cancelled > 0 ? LogLevel.Warning : LogLevel.Success);
        RefreshComputed();
    }

    // Decide up front which updates need administrator rights, so Windows asks once at the start
    // instead of once per installer at unpredictable points during the run.
    private async Task PlanElevationAsync(UpdateRun run)
    {
        var groups = run.Selected.Select(item => item.Package)
            .Where(package => package.SupportsWindowsElevation && !package.NeedsVerificationOnly)
            .GroupBy(package => package.InstanceKey).ToList();
        if (groups.Count == 0) return;
        if (_elevation is { KeepsCurrentUser: false })
        {
            AppendLog("This Windows account is not an administrator, so installers ask for approval individually.");
            return;
        }
        UpdateStage = "Checking which updates need administrator approval…";
        try
        {
            await Task.WhenAll(groups.Select(async group =>
            {
                var packages = group.ToList();
                try
                {
                    var identities = await packages[0].SourceRef.PlanElevationAsync(
                        packages.Select(package => package.ToRequest()).ToList(), packages[0].ToolContext, run.Token);
                    foreach (var package in packages.Where(package => identities.Contains(package.ToRequest().Identity)))
                        run.Elevated.Add(package.Id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppendLog($"Could not check which updates need administrator approval; Windows may ask per installer. {ex.Message}",
                        LogLevel.Warning, packages[0].Source);
                }
            }));
            if (run.Elevated.Count == 0) return;
            AppendLog($"{run.Elevated.Count} of {run.Selected.Count} update(s) need administrator approval. Windows will ask once for this run.");
            UpdateStage = "Waiting for administrator approval…";
            if (_elevation is not null) await _elevation.PrepareAsync(run.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            run.ElevationError = ex;
            AppendLog(ex is ElevationDeclinedException
                ? "Administrator approval was declined. Updates that need it are skipped; the others continue."
                : $"Administrator mode is unavailable: {ex.Message}", LogLevel.Warning);
        }
        finally { UpdateStage = null; }
    }

    private async Task RunLanesAsync(UpdateRun run)
    {
        var groups = run.Selected.GroupBy(item => item.Package.InstanceKey)
            .Select(group => group.Select(item => item.Package).ToList()).ToList();
        var terminalGroups = groups.Where(group => group[0].SourceRef is IInteractiveBatchSource).ToList();
        var installerGroups = groups.Except(terminalGroups).Where(group =>
            group.Where(package => !run.OnlyVerifies(package)).Select(package => package.ToRequest()).ToList() is { Count: > 0 } requests
            && group[0].SourceRef.UsesWindowsInstaller(requests)).ToList();
        var installerPackages = installerGroups.SelectMany(group => group).Where(package => !run.OnlyVerifies(package))
            .Select(package => package.PackageId).ToList();

        using var installerGate = new SemaphoreSlim(1, 1);
        var installers = installerGroups.Select(group => RunGroupAsync(run, group, installerGate)).ToList();
        var others = groups.Except(terminalGroups).Except(installerGroups).Select(group => RunGroupAsync(run, group,
            waitFor: group.Any(package => !run.OnlyVerifies(package))
                && UpdateDependencies.MustWaitFor(group[0].SourceId, installerPackages) ? installers : null)).ToList();
        // Linux transactions each need the user in their own terminal, so they stay sequential.
        await Task.WhenAll([.. installers, .. others, RunTerminalGroupsAsync(run, terminalGroups)]);
    }

    private async Task RunTerminalGroupsAsync(UpdateRun run, IReadOnlyList<List<PackageUpdate>> groups)
    {
        foreach (var group in groups)
        {
            if (run.Token.IsCancellationRequested) return;
            await RunGroupAsync(run, group);
        }
    }

    private async Task RunGroupAsync(UpdateRun run, List<PackageUpdate> packages, SemaphoreSlim? gate = null,
        IReadOnlyList<Task>? waitFor = null)
    {
        var source = packages[0].SourceRef;
        if (waitFor is { Count: > 0 })
        {
            AppendLog("Waiting for installers that update the runtime this source uses.", scope: source.Name);
            await Task.WhenAll(waitFor);
        }
        if (gate is not null)
        {
            try { await gate.WaitAsync(run.Token); }
            catch (OperationCanceledException) { return; }
        }
        try
        {
            var verify = new List<(PackageUpdate Package, UpdateRequest Request)>();
            foreach (var package in packages.Where(run.OnlyVerifies).ToList())
            {
                if (run.Token.IsCancellationRequested) break;
                run.Attempted.Add(package.Id);
                run.VerificationOnly.Add(package.Id);
                await SaveHistoryAsync(run.History[package.Id] with { Outcome = HistoryOutcome.Running });
                package.Status = UpdateStatus.Verifying;
                UpdatesFinished++;
                verify.Add((package, package.ToRequest()));
            }
            var pending = packages.Where(package => !run.VerificationOnly.Contains(package.Id)).ToList();
            if (pending.Count > 0 && !run.Token.IsCancellationRequested)
            {
                if (source is IInteractiveBatchSource terminal) verify.AddRange(await RunTerminalBatchAsync(run, terminal, pending));
                else await RunCommandsAsync(run, source, pending, verify);
            }
            if (verify.Count > 0) await VerifyGroupAsync(run, source, verify);
        }
        finally { gate?.Release(); }
    }

    private async Task<IReadOnlyList<(PackageUpdate Package, UpdateRequest Request)>> RunTerminalBatchAsync(
        UpdateRun run, IInteractiveBatchSource source, IReadOnlyList<PackageUpdate> packages)
    {
        BeginActivity(source.Name);
        try
        {
            var outcome = await RunInteractiveBatchAsync(source, packages, run.History, run.Attempted, run.VerificationOnly, run.Token);
            run.Cancelled += outcome.Cancelled;
            run.Failed += outcome.Failed;
            run.VerificationFailed += outcome.Unverified;
            OperationCompleted += outcome.Cancelled + outcome.Failed + outcome.Unverified;
            return outcome.Verify;
        }
        finally
        {
            UpdatesFinished += packages.Count;
            EndActivity(source.Name);
        }
    }

    private async Task RunCommandsAsync(UpdateRun run, IPackageSource source, IReadOnlyList<PackageUpdate> packages,
        List<(PackageUpdate Package, UpdateRequest Request)> verify)
    {
        var ordered = packages.OrderBy(package => source.UpdateOrder(package.ToRequest())).ToList();
        var alone = ordered.Where(package => source.RunsAlone(package.ToRequest())).ToList();
        var shared = ordered.Except(alone).ToList();
        // Elevated and normal commands are separate phases: administrator work follows the approval
        // immediately, and WinGet's installer lock is never contended across integrity levels.
        await RunPhaseAsync(shared.Where(package => run.Elevated.Contains(package.Id)).ToList(), source.MaxParallelUpdates);
        await RunPhaseAsync(shared.Where(package => !run.Elevated.Contains(package.Id)).ToList(), source.MaxParallelUpdates);
        await RunPhaseAsync(alone, 1);

        async Task RunPhaseAsync(IReadOnlyList<PackageUpdate> phase, int parallel)
        {
            var queue = new Queue<PackageUpdate>(phase);
            var workers = run.Interactive ? 1 : Math.Clamp(parallel, 1, Math.Max(1, phase.Count));
            await Task.WhenAll(Enumerable.Range(0, workers).Select(async _ =>
            {
                while (!run.Token.IsCancellationRequested && queue.TryDequeue(out var package))
                    if (await RunPackageAsync(run, package) is { } request) verify.Add((package, request));
            }));
        }
    }

    // Returns the request to verify, or null when the update did not complete.
    private async Task<UpdateRequest?> RunPackageAsync(UpdateRun run, PackageUpdate package)
    {
        var elevated = run.Elevated.Contains(package.Id);
        var request = package.ToRequest(elevated, run.Interactive);
        run.Attempted.Add(package.Id);
        BeginActivity(package.Name);
        try
        {
            await SaveHistoryAsync(run.History[package.Id] with { Outcome = HistoryOutcome.Running });
            package.Status = UpdateStatus.Updating;
            package.Restart = RestartState.None;
            package.VerificationEvidence = null;
            package.StatusMessage = null;
            package.CommandOutput = string.Empty;
            package.CanRetryElevated = false;
            _lastOutput.Remove($"{package.Id}|{ProcessOutputStream.StandardOutput}");
            _lastOutput.Remove($"{package.Id}|{ProcessOutputStream.StandardError}");
            using var progress = new BufferedProgress<ProcessOutputEvent>(output => AppendOutput(package, output));
            run.Token.ThrowIfCancellationRequested();
            if (elevated && run.ElevationError is { } elevationError) throw elevationError;
            var result = await UpdateWithElevationRetryAsync(package, request, progress, run.Token);
            progress.Flush();
            package.Restart = result.Restart;
            await SaveHistoryAsync(run.History[package.Id] with { Outcome = HistoryOutcome.Running, Restart = package.Restart,
                Message = "Installation command completed; awaiting verification.", Output = package.CommandOutput });
            package.Status = UpdateStatus.Verifying;
            return request;
        }
        catch (PackageUpdateCanceledException ex) { Cancel(ex.Message, $"Update cancelled — {ex.Message}"); }
        catch (ElevationDeclinedException ex) { Cancel(ex.Message, ex.Message); }
        catch (OperationCanceledException) { Cancel("Cancellation requested. Verify the installed state before retrying.", null); }
        catch (Exception ex)
        {
            package.Status = UpdateStatus.Failed;
            package.FailureKind = UpdateFailureKind.Update;
            package.StatusMessage = ex.Message;
            // Offering another administrator retry is misleading when this attempt already had those rights.
            package.CanRetryElevated = package.SupportsWindowsElevation && !elevated && ex is SourceException { CanRetryElevated: true };
            package.IsSelected = true;
            run.Failed++;
            OperationCompleted++;
            AppendLog($"Update failed — {ex.Message}", LogLevel.Error, package.Name);
            if (package.CanRetryElevated)
                AppendLog("Retry as administrator is available for this package.", LogLevel.Warning, package.Name);
        }
        finally
        {
            UpdatesFinished++;
            EndActivity(package.Name);
        }
        return null;

        void Cancel(string message, string? log)
        {
            package.Status = UpdateStatus.Cancelled;
            package.FailureKind = UpdateFailureKind.Update;
            package.StatusMessage = message;
            package.IsSelected = true;
            run.Cancelled++;
            OperationCompleted++;
            if (log is not null) AppendLog(log, LogLevel.Warning, package.Name);
        }
    }

    private async Task<UpdateResult> UpdateWithElevationRetryAsync(PackageUpdate package, UpdateRequest request,
        IProgress<ProcessOutputEvent> progress, CancellationToken cancellationToken)
    {
        try
        {
            return await package.SourceRef.UpdateAsync(request, package.ToolContext, progress, cancellationToken);
        }
        catch (ElevationProhibitedException) when (request.Elevated && !cancellationToken.IsCancellationRequested)
        {
            AppendLog("This installer refuses administrator mode. Retrying without it…", LogLevel.Warning, package.Name);
            return await package.SourceRef.UpdateAsync(request with { Elevated = false },
                package.ToolContext, progress, cancellationToken);
        }
        catch (SourceException ex) when (package.SupportsWindowsElevation && !request.Elevated && ex.CanRetryElevated
            && !cancellationToken.IsCancellationRequested)
        {
            AppendLog("Retrying with administrator approval…", LogLevel.Warning, package.Name);
            try
            {
                return await package.SourceRef.UpdateAsync(request with { Elevated = true },
                    package.ToolContext, progress, cancellationToken);
            }
            catch (SourceException elevatedEx) when (elevatedEx.CanRetryElevated)
            {
                // Elevation was already tried: offering another administrator retry is misleading.
                throw new SourceException(elevatedEx.Kind, elevatedEx.Message, canRetryElevated: false);
            }
        }
    }

    private async Task VerifyGroupAsync(UpdateRun run, IPackageSource source,
        IReadOnlyList<(PackageUpdate Package, UpdateRequest Request)> items)
    {
        IReadOnlyDictionary<string, UpdateVerification>? results = null;
        Exception? error = null;
        var verificationCancelled = false;
        try
        {
            results = await source.VerifyAsync(items.Select(item => item.Request).ToList(), items[0].Package.ToolContext, run.Token);
        }
        catch (OperationCanceledException) { verificationCancelled = true; }
        catch (Exception ex) { error = ex; }

        foreach (var (package, request) in items)
        {
            UpdateVerification? result = null;
            if (results?.TryGetValue(request.Identity, out var found) == true) result = found;
            package.VerificationEvidence = result?.Evidence;
            run.InstalledVersions[package.Id] = result?.InstalledVersion;
            if (!string.IsNullOrWhiteSpace(result?.InstalledVersion)) package.CurrentVersion = result.InstalledVersion;
            if (result?.IsSatisfied == true)
            {
                package.Status = run.VerificationOnly.Contains(package.Id) ? UpdateStatus.Verified : UpdateStatus.Updated;
                package.StatusMessage = result.Evidence;
                package.IsSelected = false;
                Packages.Remove(package);
                package.PropertyChanged -= OnPackageChanged;
                run.Succeeded.Add(package.Id);
                run.Updated++;
                AppendLog(result.InstalledVersion is { } installed ? $"Installed version verified: {installed}."
                    : result.Evidence ?? "No longer reported as outdated; installed version not confirmed.", LogLevel.Success, package.Name);
            }
            else if (results is not null)
            {
                if (result?.StillOutdated is { } info)
                {
                    package.CurrentVersion = info.CurrentVersion;
                    package.AvailableVersion = info.AvailableVersion;
                }
                package.Status = UpdateStatus.Failed;
                package.FailureKind = result?.StillOutdated is null ? UpdateFailureKind.Verification : UpdateFailureKind.Update;
                package.StatusMessage = result?.Evidence ?? "The requested installed version could not be confirmed.";
                package.IsSelected = true;
                if (package.FailureKind == UpdateFailureKind.Verification) run.VerificationFailed++; else run.Failed++;
            }
            else
            {
                package.Status = UpdateStatus.Failed;
                package.FailureKind = UpdateFailureKind.Verification;
                var prefix = run.VerificationOnly.Contains(package.Id) ? "" : "The update command completed, but ";
                package.StatusMessage = verificationCancelled
                    ? $"{prefix}Verification was cancelled."
                    : $"{prefix}Verification failed: {error?.Message}";
                package.IsSelected = true;
                run.VerificationFailed++;
            }
            OperationCompleted++;
        }
        if (error is not null)
            AppendLog($"Verification failed — {error.Message}", LogLevel.Error, items[0].Package.Source);
    }

    // The same application can be offered by both WinGet and the Store. Updating it through both
    // at once would race two installers, so only the WinGet entry stays selected by default.
    private void DeselectStoreDuplicates()
    {
        var winget = Packages.Where(package => package.SourceId == SourceId.Winget && package.IsActionable).ToList();
        var names = winget.Select(package => ProductName(package.Name))
            .Concat(winget.Select(package => package.PackageId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var package in Packages.Where(package => package.SourceId == SourceId.Store && package.IsSelected
            && (names.Contains(ProductName(package.Name)) || names.Contains(package.PackageId))).ToList())
        {
            package.IsSelected = false;
            package.StatusMessage = "Also offered by WinGet. Only the WinGet update is selected.";
            AppendLog("Also offered by WinGet; the Microsoft Store entry was left unselected.", scope: package.Name);
        }
    }

    // WinGet often appends the version or architecture: "CrystalDiskInfo 9.9.5", "7-Zip 26.00 (x64)".
    private static string ProductName(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name.Trim(), @"(?:\s+v?\d+(?:\.\d+)+|\s+\((?:x64|x86|arm64|64-bit|32-bit)\))+$", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private void BeginActivity(string name)
    {
        _activeUpdates.Add(name);
        ShowActivity();
    }

    private void EndActivity(string name)
    {
        _activeUpdates.Remove(name);
        ShowActivity();
    }

    private void ShowActivity() => CurrentItem = _activeUpdates.Count == 0 ? null
        : string.Join(", ", _activeUpdates.Take(3)) + (_activeUpdates.Count > 3 ? $" +{_activeUpdates.Count - 3} more" : "");

    private void RefreshUpdateProgress()
    {
        OnPropertyChanged(nameof(UpdateProgressText));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnUpdatesFinishedChanged(int value) => RefreshUpdateProgress();
    partial void OnUpdateStageChanged(string? value) => RefreshUpdateProgress();
    partial void OnCurrentItemChanged(string? value) => RefreshUpdateProgress();
}

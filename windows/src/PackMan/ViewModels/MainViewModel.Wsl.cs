using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PackMan.Models;
using PackMan.Services;

namespace PackMan.ViewModels;

public partial class MainViewModel
{
    public bool ShowWslDiscovery => _wslDiscovery is not null;
    [ObservableProperty] private string _wslDiscoveryStatus = "Discover registered WSL2 distributions. They are disabled until you opt in.";

    internal Func<string, bool> ConfirmWslTransaction { get; set; } = ShowWslTransactionDialog;

    [RelayCommand]
    private void DiscoverWsl()
    {
        if (_wslDiscovery is null || IsBusy) return;
        StartOperation(async ct =>
        {
            Operation = AppOperationKind.DiscoveringWsl;
            var changed = await DiscoverWslCoreAsync(ct);
            if (changed) DeriveScanSummary(log: false);
        });
    }

    private async Task<bool> DiscoverWslCoreAsync(CancellationToken ct)
    {
        if (_wslDiscovery is null) return false;
        WslDiscoveryStatus = "Discovering WSL2 distributions…";
        var report = await _wslDiscovery.DiscoverAsync(ct);
        WslDiscoveryStatus = report.Message;
        var eligible = report.Distributions.Where(d => d.IsEligible).ToDictionary(d => d.Name, StringComparer.Ordinal);
        var enabled = _settings.GetEnabledWslDistributions().ToHashSet(StringComparer.Ordinal);
        var desired = eligible.Keys.Concat(enabled).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var changed = false;
        foreach (var old in SourceOptions.Where(o => o.IsWsl).ToList())
        {
            if (!desired.Contains(old.Key.Distribution!))
            {
                RemovePackages(old.Key);
                old.PropertyChanged -= OnSourceOptionChanged;
                SourceOptions.Remove(old);
                changed = true;
            }
        }
        foreach (var name in desired.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase))
        {
            var discoveryIssue = report.Issue;
            if (!eligible.TryGetValue(name, out var distribution))
            {
                discoveryIssue ??= new(SourceIssueKind.Unavailable, "This enabled WSL2 distribution was not found or is no longer eligible.",
                    "Rediscover WSL or disable this source.");
                distribution = new(name, "Not available", 2);
            }
            var existing = SourceOptions.FirstOrDefault(o => o.Key == new SourceInstanceKey(SourceId.Apt, name));
            if (existing?.Source is WslAptSource oldSource)
            {
                var wasRegistered = oldSource.IsRegistered;
                oldSource.UpdateDiscovery(distribution, discoveryIssue);
                if (discoveryIssue is not null || wasRegistered != oldSource.IsRegistered)
                {
                    InvalidateSource(existing);
                    existing.ToolContext = null;
                    existing.ProbeIssue = discoveryIssue;
                    if (existing.IsEnabled && discoveryIssue is not null)
                        existing.State.Set(SourceScanStatus.Unavailable, issues: [discoveryIssue]);
                    changed = true;
                }
                existing.Refresh();
                continue;
            }
            var source = _wslDiscovery.CreateSource(distribution, discoveryIssue);
            var option = new SourceOptionViewModel(source, enabled.Contains(name), null);
            if (option.IsEnabled && discoveryIssue is not null)
            {
                option.ProbeIssue = discoveryIssue;
                option.State.Set(SourceScanStatus.Unavailable, issues: [discoveryIssue]);
            }
            option.PropertyChanged += OnSourceOptionChanged;
            SourceOptions.Add(option);
            changed |= option.IsEnabled;
        }
        RefreshComputed();
        return changed;
    }

    [RelayCommand]
    private void RefreshWslIndexes(SourceOptionViewModel? option)
    {
        if (option?.Source is not WslAptSource source || !option.CanRefreshWsl || IsBusy) return;
        if (!ConfirmWslTransaction($"Refresh APT indexes in {source.InstanceKey.Distribution}?\n\n"
            + "This may start the selected distribution. A Linux terminal will open and may ask for your sudo password. "
            + "PackMan will not capture the password or request Windows administrator approval. No installed packages are upgraded by refreshing indexes."))
            return;
        StartOperation(async ct =>
        {
            Operation = AppOperationKind.RefreshingWsl;
            CurrentItem = option.Name;
            InvalidateSource(option);
            try
            {
                var probe = await source.ProbeAsync(ct);
                if (!probe.IsAvailable) throw new SourceException(SourceIssueKind.Configuration, probe.Issue?.Message ?? "APT unavailable.");
                option.ToolContext = probe.Context;
                await source.RefreshIndexesAsync(probe.Context!, ct);
                AppendLog("APT index refresh completed. Scanning this distribution…", LogLevel.Success, option.Name);
                ApplyOutcome(await ScanOneAsync(option, ct));
            }
            catch (OperationCanceledException)
            {
                option.State.Set(SourceScanStatus.Cancelled);
                AppendLog("Stopped waiting for APT. Finish the terminal transaction before scanning again.", LogLevel.Warning, option.Name);
            }
            catch (Exception ex)
            {
                option.State.Set(SourceScanStatus.Failed, issues: [new(SourceIssueKind.Command, ex.Message)]);
                AppendLog(ex.Message, LogLevel.Error, option.Name);
            }
            option.Refresh();
            DeriveScanSummary(log: false);
        });
    }

    private async Task<TerminalBatchOutcome> RunInteractiveBatchAsync(IInteractiveBatchSource source,
        IReadOnlyList<PackageUpdate> packages, IReadOnlyDictionary<string, UpdateHistoryEntry> history,
        HashSet<string> attempted, HashSet<string> verificationOnly, CancellationToken ct)
    {
        var requested = packages.Select(p => (Package: p, Request: p.ToRequest())).ToList();
        var context = packages[0].ToolContext;
        bool approved = false;
        try
        {
            var plan = await source.PrepareBatchAsync(requested.Select(item => item.Request).ToList(), context, ct);
            var pending = plan.Requests.Select(r => r.Identity).ToHashSet(StringComparer.Ordinal);
            if (plan.Requests.Count > 0 && !ConfirmWslTransaction($"APT transaction — {source.Name}\n\n{plan.Preview}\n\n"
                + (context.RuntimeIdentity?.Split('|').ElementAtOrDefault(1) == "0"
                    ? "This distribution's configured default Linux user is root. " : "")
                + "Review the dependency changes. A visible Linux terminal will run the transaction and may ask for sudo approval. "
                + "Review APT's final prompt too. PackMan does not store passwords or use Windows UAC. "
                + "Cancelling PackMan only stops waiting; finish or cancel the transaction in its own terminal."))
            {
                foreach (var package in packages)
                {
                    attempted.Add(package.Id);
                    package.Status = UpdateStatus.Cancelled;
                    package.FailureKind = UpdateFailureKind.Update;
                    package.StatusMessage = "APT transaction declined; nothing was installed.";
                }
                return new([], packages.Count, 0, 0);
            }
            ct.ThrowIfCancellationRequested();
            approved = true;
            foreach (var package in packages)
            {
                attempted.Add(package.Id);
                if (!pending.Contains(package.ToRequest().Identity)) verificationOnly.Add(package.Id);
                package.Status = pending.Contains(package.ToRequest().Identity) ? UpdateStatus.Updating : UpdateStatus.Verifying;
                package.StatusMessage = null;
                package.VerificationEvidence = null;
                package.CanRetryElevated = false;
                package.CommandOutput = "APT transaction preview (terminal output is not captured):\n" + plan.Preview;
            }
            await SaveHistoryAsync(packages.Select(p => history[p.Id] with { Outcome = HistoryOutcome.Running,
                Message = "APT terminal transaction approved; awaiting result.", Output = plan.Preview }));
            ct.ThrowIfCancellationRequested();
            if (plan.Requests.Count > 0) AppendLog($"Opening the approved terminal transaction for {source.Name}.", scope: source.Name);
            await source.UpdateBatchAsync(plan, context, ct);
            await SaveHistoryAsync(packages.Select(p => history[p.Id] with { Outcome = HistoryOutcome.Running,
                Message = "APT transaction returned; awaiting dpkg verification.", Output = plan.Preview }));
            foreach (var package in packages) package.Status = UpdateStatus.Verifying;
            return new(requested, 0, 0, 0);
        }
        catch (Exception ex)
        {
            // Once approved, a failed/cancelled terminal may have changed some packages.
            // Keep verification-only recovery instead of automatically reinstalling.
            var uncertain = approved && (ex is OperationCanceledException || ex is not SourceException { Kind: SourceIssueKind.Configuration });
            var cancelled = ex is OperationCanceledException && !uncertain;
            foreach (var package in packages)
            {
                attempted.Add(package.Id);
                package.Status = cancelled ? UpdateStatus.Cancelled : UpdateStatus.Failed;
                package.FailureKind = uncertain ? UpdateFailureKind.Verification : UpdateFailureKind.Update;
                package.StatusMessage = uncertain ? $"{ex.Message} Finish the terminal transaction and verify before retrying." : ex.Message;
                package.IsSelected = true;
                package.CanRetryElevated = false;
            }
            AppendLog(ex.Message, uncertain || cancelled ? LogLevel.Warning : LogLevel.Error, source.Name);
            return new([], cancelled ? packages.Count : 0, !cancelled && !uncertain ? packages.Count : 0, uncertain ? packages.Count : 0);
        }
    }

    private sealed record TerminalBatchOutcome(IReadOnlyList<(PackageUpdate Package, UpdateRequest Request)> Verify,
        int Cancelled, int Failed, int Unverified);

    private static bool ShowWslTransactionDialog(string message)
    {
        var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
            ?? Application.Current?.MainWindow;
        var dialog = new Window
        {
            Title = "Confirm WSL APT transaction", Width = 650, Height = 460, MinWidth = 480, MinHeight = 300,
            Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new DockPanel { Margin = new Thickness(16) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        var confirm = new Button { Content = "Continue in Linux terminal", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0) };
        confirm.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(confirm);
        DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons);
        panel.Children.Add(new TextBox { Text = message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8) });
        dialog.Content = panel;
        return dialog.ShowDialog() == true;
    }
}

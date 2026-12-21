using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace PackMan.Services;

public interface IElevationBroker
{
    Task<ProcessResult> RunAsync(ProcessInvocation invocation,
        IProgress<ProcessOutputEvent>? output, CancellationToken cancellationToken);

    /// <summary>
    /// Whether approval keeps the current Windows account. On a standard account Windows asks for
    /// another person's credentials, and commands would then run as that person instead.
    /// </summary>
    bool KeepsCurrentUser => true;
    /// <summary>Starts an operation in which Windows asks for administrator approval at most once.</summary>
    void BeginRun() { }
    /// <summary>Asks for approval now rather than when the first elevated command starts.</summary>
    Task PrepareAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    /// <summary>Ends the operation and closes the elevated helper.</summary>
    void EndRun() { }
}

public sealed class ElevationBroker : IElevationBroker, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex SafePipeName = new("^[a-zA-Z0-9-]{1,80}$", RegexOptions.Compiled);
    // PackMan closes the pipe when an operation ends, which stops the helper immediately. The
    // idle limit only covers long stretches of a run that need no administrator commands.
    private static readonly TimeSpan HelperIdleTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan HelperConnectTimeout = TimeSpan.FromMinutes(5);
    private const long MaxHelperLogBytes = 256 * 1024;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private readonly Func<string, HelperHandle> _launch;
    private Session? _session;
    private volatile bool _runActive;
    private volatile bool _declined;

    public ElevationBroker() : this(LaunchHelper) { }
    internal ElevationBroker(Func<string, HelperHandle> launch) => _launch = launch;

    public bool KeepsCurrentUser { get; } = ProcessRunner.IsCurrentProcessElevated || IsAdministratorAccount();

    // An administrator's normal token carries the Administrators group as deny-only.
    private static bool IsAdministratorAccount()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return identity.Claims.Any(claim => claim.Value == "S-1-5-32-544");
    }

    public void BeginRun()
    {
        _declined = false;
        _runActive = true;
    }

    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        if (!ProcessRunner.IsCurrentProcessElevated) await GetSessionAsync(cancellationToken);
    }

    public void EndRun()
    {
        _runActive = false;
        _declined = false;
        Interlocked.Exchange(ref _session, null)?.Dispose();
    }

    public async Task<ProcessResult> RunAsync(ProcessInvocation invocation,
        IProgress<ProcessOutputEvent>? output, CancellationToken cancellationToken)
    {
        var session = await GetSessionAsync(cancellationToken);
        return await session.RunAsync(invocation, output, cancellationToken);
    }

    public void Dispose()
    {
        EndRun();
        _sessionLock.Dispose();
    }

    private async Task<Session> GetSessionAsync(CancellationToken cancellationToken)
    {
        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            if (_session is { IsAlive: true } current) return current;
            // One "No" covers the rest of the run; asking again for every package is what
            // this session exists to avoid.
            if (_runActive && _declined) throw new ElevationDeclinedException();
            _session?.Dispose();
            _session = null;
            try { _session = await StartSessionAsync(cancellationToken); }
            catch (ElevationDeclinedException) { _declined = true; throw; }
            return _session;
        }
        finally { _sessionLock.Release(); }
    }

    private static HelperHandle LaunchHelper(string pipeName)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("PackMan executable path is unavailable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        start.ArgumentList.Add("--elevated-helper");
        start.ArgumentList.Add(pipeName);
        try
        {
            var helper = Process.Start(start)
                ?? throw new InvalidOperationException("Could not start the elevated helper.");
            return new(() => helper.HasExited, () => helper.Kill(entireProcessTree: true), helper.Dispose);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is SourceSupport.ErrorCancelled)
        {
            throw new ElevationDeclinedException();
        }
    }

    private async Task<Session> StartSessionAsync(CancellationToken cancellationToken)
    {
        var pipeName = $"packman-{Guid.NewGuid():N}";
        // Starting the helper blocks until the approval prompt is answered; keep the window responsive.
        var helper = await Task.Run(() => _launch(pipeName), CancellationToken.None);

        // The helper owns the pipe server and only exists after UAC approval, so poll until it
        // has created the pipe instead of assuming it is ready.
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            var deadline = DateTime.UtcNow + HelperConnectTimeout;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (helper.HasExited())
                    throw new SourceException(SourceIssueKind.Command,
                        "The elevated helper stopped before accepting a connection. Retry the update.");
                try
                {
                    await client.ConnectAsync(1000, cancellationToken);
                    break;
                }
                catch (TimeoutException)
                {
                    if (DateTime.UtcNow >= deadline)
                        throw new SourceException(SourceIssueKind.Command,
                            "Timed out waiting for the elevated helper to start. Retry the update.");
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    throw new SourceException(SourceIssueKind.Command,
                        $"Windows refused the connection to the elevated helper: {ex.Message} " +
                        "Report this if it persists; the update did not run.");
                }
            }
            return new Session(helper, client);
        }
        catch
        {
            client.Dispose();
            try { if (!helper.HasExited()) helper.Kill(); } catch { }
            try { helper.Release(); } catch { }
            throw;
        }
    }

    public static bool IsHelper(IReadOnlyList<string> args) =>
        args.Count == 2 && args[0] == "--elevated-helper" && SafePipeName.IsMatch(args[1]);

    public static async Task<int> RunHelperAsync(IReadOnlyList<string> args)
    {
        if (!IsHelper(args)) return 2;
        try
        {
            return await RunHelperCoreAsync(args[1]);
        }
        catch (Exception ex)
        {
            LogHelperFailure(ex);
            return 1;
        }
    }

    internal static void LogHelperFailure(Exception ex)
    {
        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "PackMan");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "helper-error.log");
            if (new FileInfo(path) is { Exists: true, Length: > MaxHelperLogBytes })
                File.WriteAllText(path, string.Empty);
            File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {ex}{Environment.NewLine}");
        }
        catch { }
    }

    internal static async Task<int> RunHelperCoreAsync(string pipeName,
        Func<ProcessInvocation, ProcessInvocation?>? authorize = null)
    {
        authorize ??= ElevatedCommandPolicy.Authorize;
        // The helper is the pipe server. The pipe is ACL'd to this Windows account and carries
        // a Low mandatory label: without it the pipe inherits this process's High integrity and
        // MIC no-write-up rejects the unelevated PackMan client at connect time. The client is
        // additionally verified to be a PackMan process from this same executable.
        await using var server = CreateServerPipe(pipeName);
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await server.WaitForConnectionAsync(connectTimeout.Token); }
        catch (OperationCanceledException) { return 0; }
        if (!IsTrustedClient(server)) return 3;

        using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
        using var writeLock = new SemaphoreSlim(1, 1);

        // Keep exactly one read pending for the lifetime of the pipe: overlapping reads on the
        // same stream terminate the helper with "The stream is currently in use". Commands run
        // concurrently and answer with the identifier of their request.
        var readTask = reader.ReadLineAsync();
        var running = new Dictionary<int, (Task Task, CancellationTokenSource Cancellation)>();
        try
        {
            while (true)
            {
                foreach (var finished in running.Where(item => item.Value.Task.IsCompleted).ToList())
                {
                    running.Remove(finished.Key);
                    finished.Value.Cancellation.Dispose();
                }
                if (running.Count == 0)
                {
                    try { await readTask.WaitAsync(HelperIdleTimeout); }
                    catch (TimeoutException) { return 0; }
                }
                else await Task.WhenAny(running.Values.Select(item => item.Task).Append(readTask));
                if (!readTask.IsCompleted) continue;

                var line = await readTask;
                if (line is null) return 0;
                readTask = reader.ReadLineAsync();
                var request = JsonSerializer.Deserialize<BrokerMessage>(line, JsonOptions);
                if (request is null) continue;
                if (request.Type == "cancel")
                {
                    if (running.TryGetValue(request.Id, out var target)) target.Cancellation.Cancel();
                    continue;
                }
                if (request.Type != "run" || request.Invocation is null
                    || (running.TryGetValue(request.Id, out var existing) && !existing.Task.IsCompleted)) continue;
                if (running.Remove(request.Id, out var previous)) previous.Cancellation.Dispose();
                if (authorize(request.Invocation) is not { } invocation)
                {
                    await WriteAsync(server, writeLock, new BrokerMessage("error", request.Id,
                        Error: "The elevated helper only runs PackMan's own package-manager commands."), CancellationToken.None);
                    continue;
                }
                var cancellation = new CancellationTokenSource();
                running[request.Id] = (RunAndRespondAsync(request.Id, invocation, server, writeLock, cancellation.Token), cancellation);
            }
        }
        finally
        {
            // The client is gone or idle: stop anything still running before exiting.
            foreach (var item in running.Values) item.Cancellation.Cancel();
            try { await Task.WhenAll(running.Values.Select(item => item.Task)); } catch { }
            foreach (var item in running.Values) item.Cancellation.Dispose();
        }
    }

    internal static NamedPipeServerStream CreateServerPipe(string pipeName)
    {
        var userSid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("The elevated helper could not determine its user SID.");
        var security = new PipeSecurity();
        security.SetSecurityDescriptorSddlForm($"D:(A;;GA;;;{userSid})");
        var server = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        try
        {
            ApplyIntegrityLabel(server.SafePipeHandle);
            return server;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    internal const int DaclSecurityInformation = 0x00000004;
    internal const int LabelSecurityInformation = 0x00000010;

    private static void ApplyIntegrityLabel(SafePipeHandle handle)
    {
        // Low mandatory label so the unelevated PackMan process can write to this elevated
        // server (MIC no-write-up would otherwise reject the connect). Setting the DACL on the
        // live handle needs a right the managed pipe handle does not have, so the DACL is
        // applied at creation and only the label is set here: LABEL_SECURITY_INFORMATION does
        // not require SeSecurityPrivilege, unlike the managed PipeSecurity SACL path.
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor("S:(ML;;NW;;;LW)", 1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "Could not build the elevated helper pipe security descriptor.");
        try
        {
            if (!SetKernelObjectSecurity(handle, LabelSecurityInformation, descriptor))
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "Could not secure the elevated helper pipe.");
        }
        finally { Marshal.FreeHGlobal(descriptor); }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor, uint stringSDRevision,
        out IntPtr securityDescriptor, out UIntPtr securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(
        SafeHandle handle, int securityInformation, IntPtr securityDescriptor);

    internal static bool IsTrustedClient(NamedPipeServerStream server)
    {
        try
        {
            if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out var clientProcessId)) return false;
            using var client = Process.GetProcessById((int)clientProcessId);
            var clientPath = client.MainModule?.FileName;
            var ownPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(clientPath) || string.IsNullOrWhiteSpace(ownPath)) return false;
            return string.Equals(Path.GetFullPath(clientPath), Path.GetFullPath(ownPath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipeHandle, out uint clientProcessId);

    private static async Task RunAndRespondAsync(int id, ProcessInvocation invocation, Stream stream,
        SemaphoreSlim writeLock, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var progress = new DelegateProgress<ProcessOutputEvent>(item =>
        {
            // A closed pipe must not surface as an unhandled exception on the output thread.
            try
            {
                WriteAsync(stream, writeLock, new BrokerMessage("output", id, Output: item), CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        });
        BrokerMessage response;
        try { response = new("complete", id, Result: await ProcessRunner.RunLocalAsync(invocation, progress, cancellationToken)); }
        catch (OperationCanceledException) { response = new("cancelled", id); }
        catch (SourceException ex) { response = new("error", id, Error: ex.Message, ErrorKind: ex.Kind); }
        catch (TimeoutException ex) { response = new("timeout", id, Error: ex.Message); }
        catch (Exception ex) { response = new("error", id, Error: ex.Message); }
        try { await WriteAsync(stream, writeLock, response, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private static async Task WriteAsync(Stream stream, SemaphoreSlim writeLock,
        BrokerMessage message, CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken);
        try
        {
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, JsonOptions) + "\n");
            await stream.WriteAsync(payload, cancellationToken);
        }
        finally { writeLock.Release(); }
    }

    internal sealed record HelperHandle(Func<bool> HasExited, Action Kill, Action Release);

    private sealed class Session : IDisposable
    {
        private readonly HelperHandle _helper;
        private readonly NamedPipeClientStream _pipe;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<int, PendingCommand> _pending = new();
        private volatile bool _closed;
        private int _lastId;

        public Session(HelperHandle helper, NamedPipeClientStream pipe)
        {
            _helper = helper;
            _pipe = pipe;
            _ = Task.Run(ReadResponsesAsync);
        }

        public bool IsAlive
        {
            get
            {
                try { return !_closed && _pipe.IsConnected && !_helper.HasExited(); }
                catch { return false; }
            }
        }

        public async Task<ProcessResult> RunAsync(ProcessInvocation invocation,
            IProgress<ProcessOutputEvent>? output, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Interlocked.Increment(ref _lastId);
            var command = new PendingCommand(output);
            _pending[id] = command;
            try
            {
                if (_closed) throw Stopped();
                // Never cancel a write part-way: a truncated message would corrupt the shared pipe.
                try { await WriteAsync(_pipe, _writeLock, new BrokerMessage("run", id, invocation), CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { throw Stopped(); }
                using var registration = cancellationToken.Register(() => _ = CancelAsync(id));
                var message = await command.Completion.Task;
                return message.Type switch
                {
                    "complete" when message.Result is not null => message.Result,
                    "cancelled" => throw new OperationCanceledException(cancellationToken),
                    "timeout" => throw new TimeoutException(message.Error),
                    _ => throw new SourceException(message.ErrorKind ?? SourceIssueKind.Command,
                        message.Error ?? "The elevated command failed."),
                };
            }
            finally { _pending.TryRemove(id, out _); }
        }

        private async Task CancelAsync(int id)
        {
            try { await WriteAsync(_pipe, _writeLock, new BrokerMessage("cancel", id), CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }

        private async Task ReadResponsesAsync()
        {
            try
            {
                using var reader = new StreamReader(_pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    var message = JsonSerializer.Deserialize<BrokerMessage>(line, JsonOptions);
                    if (message is null || !_pending.TryGetValue(message.Id, out var command)) continue;
                    if (message.Type != "output") command.Completion.TrySetResult(message);
                    else if (message.Output is not null) command.Output?.Report(message.Output);
                }
            }
            catch { }
            finally
            {
                _closed = true;
                foreach (var command in _pending.Values) command.Completion.TrySetException(Stopped());
            }
        }

        private static SourceException Stopped() => new(SourceIssueKind.Command,
            "The elevated helper stopped unexpectedly. Retry the update.");

        public void Dispose()
        {
            _closed = true;
            try { _pipe.Dispose(); } catch { }
            try { _helper.Release(); } catch { }
        }

        private sealed class PendingCommand(IProgress<ProcessOutputEvent>? output)
        {
            public IProgress<ProcessOutputEvent>? Output { get; } = output;
            public TaskCompletionSource<BrokerMessage> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed record BrokerMessage(
        string Type,
        int Id = 0,
        ProcessInvocation? Invocation = null,
        ProcessOutputEvent? Output = null,
        ProcessResult? Result = null,
        string? Error = null,
        SourceIssueKind? ErrorKind = null);
}

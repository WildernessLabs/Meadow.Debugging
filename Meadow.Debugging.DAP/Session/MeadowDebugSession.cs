/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Wilderness Labs. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/
#nullable enable
using Meadow.CLI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using System.Net;
using Meadow.Debugging.Core.Events;
using Meadow.Debugging.DAP.Deployment;
using Meadow.Debugging.DAP.Protocol;
using Meadow.Debugging.DAP.Utilities;
using Mono.Debugging.Client;
using Meadow.Hcom;

namespace Meadow.Debugging.DAP.Session
{
    /// <summary>
    /// The main Meadow debug session implementation.
    /// Handles DAP protocol commands for debugging Meadow applications.
    /// IDE-agnostic - works with VSCode, VS2022, Rider, or any DAP-compliant client.
    /// </summary>
    public class MeadowDebugSession : DebugSession
    {
        private const int MAX_CHILDREN = 100;
        private const int MAX_CONNECTION_ATTEMPTS = 20;
        private const int CONNECTION_ATTEMPT_INTERVAL = 500;

        private readonly string[] MONO_EXTENSIONS = new string[] {
            ".cs", ".csx",
            ".cake",
            ".fs", ".fsi", ".ml", ".mli", ".fsx", ".fsscript",
            ".hx"
        };

        // Set while the target is suspended (or not running yet); reset BEFORE every resume so a
        // quick stop can never be lost or leave a stale signal behind.
        private readonly ManualResetEventSlim _suspended = new ManualResetEventSlim(true);
        private const int SUSPEND_WAIT_MS = 5000;
        private readonly object _lock = new object();
        private Mono.Debugging.Soft.SoftDebuggerSession? _session;
        private volatile bool _debuggeeKilled = true;
        private ProcessInfo? _activeProcess;
        private Mono.Debugging.Client.StackFrame? _activeFrame;
        private long _nextBreakpointId = 0;
        private SortedDictionary<long, BreakEvent> _breakpoints;
        private List<Catchpoint> _catchpoints;
        private DebuggerSessionOptions _debuggerSessionOptions;

        private System.Diagnostics.Process? _process;
        private Handles<ObjectValue[]> _variableHandles;
        private Handles<Mono.Debugging.Client.StackFrame> _frameHandles;
        private ObjectValue? _exception;
        private Dictionary<int, Protocol.Thread> _seenThreads = new Dictionary<int, Protocol.Thread>();
        private bool _attachMode = false;
        private bool _terminated = false;
        private bool _stderrEOF = true;
        private bool _stdoutEOF = true;

        private CancellationTokenSource? _ctsDeployMeadow;
        private MeadowDeployer? _meadowDeployer;
        private DebuggingServer? _meadowDebuggingServer;
        private string _previousLogMessage = string.Empty;
        private DevicePortWatcher? _deviceWatcher;
        private volatile bool _deviceLost;
        private volatile bool _targetReady;
        private readonly object _cleanupLock = new object();
        private Task? _cleanupTask;

        // Completed when the client sends configurationDone (all breakpoints have been sent).
        private readonly TaskCompletionSource<bool> _configurationDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private const int CONFIGURATION_DONE_TIMEOUT = 10000;

        // Completed when the debugger has been accepted by the app.
        private readonly TaskCompletionSource<bool> _debuggerReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private static readonly TimeSpan V3DebuggerTimeout = TimeSpan.FromSeconds(90);

        private IDebugEventEmitter _eventEmitter;
        private LaunchPropertyKeys _launchPropertyKeys;
        private readonly bool _launchKeysExplicit;

        /// <summary>
        /// Creates a new MeadowDebugSession.
        /// </summary>
        /// <param name="launchPropertyKeys">The property keys for parsing launch configuration. When null they are chosen from the client's initialize 'clientID'.</param>
        public MeadowDebugSession(LaunchPropertyKeys? launchPropertyKeys = null) : base()
        {
            _launchKeysExplicit = launchPropertyKeys != null;
            _launchPropertyKeys = launchPropertyKeys ?? LaunchPropertyKeys.VSCode;

            // Create the event emitter - it needs 'this' as the ProtocolServer,
            // so we must create it after calling base constructor
            _eventEmitter = new Events.DapEventEmitter(this);

            _variableHandles = new Handles<ObjectValue[]>();
            _frameHandles = new Handles<Mono.Debugging.Client.StackFrame>();
            _seenThreads = new Dictionary<int, Protocol.Thread>();

            _debuggerSessionOptions = new DebuggerSessionOptions
            {
                EvaluationOptions = CreateEvaluationOptions(false)
            };

            _session = new Mono.Debugging.Soft.SoftDebuggerSession();
            _session.Breakpoints = new BreakpointStore();

            _breakpoints = new SortedDictionary<long, BreakEvent>();
            _catchpoints = new List<Catchpoint>();

            DebuggerLoggingService.CustomLogger = new CustomLogger();

            _session.ExceptionHandler = ex =>
            {
                // Still treated as handled, but never silently: this is where debugger failures surface.
                DapLogger.Log("[debugger] handled exception: {0}", ex);
                return true;
            };

            _session.LogWriter = (isStdErr, text) =>
            {
            };

            _session.Breakpoints.BreakpointStatusChanged += OnBreakpointChanged;
            _session.Breakpoints.BreakpointModified += OnBreakpointChanged;

            _session.TargetStopped += (sender, e) =>
            {
                DapLogger.Log(TRACE, "[event] TargetStopped");
                Stopped();
                SendEvent(CreateStoppedEvent("step", e.Thread));
                _suspended.Set();
            };

            _session.TargetHitBreakpoint += (sender, e) =>
            {
                DapLogger.Log(TRACE, "[event] TargetHitBreakpoint");
                Stopped();
                SendEvent(CreateStoppedEvent("breakpoint", e.Thread));
                _suspended.Set();
            };

            _session.TargetExceptionThrown += (sender, e) =>
            {
                Stopped();
                var ex = DebuggerActiveException();
                if (ex != null)
                {
                    _exception = ex.Instance;
                    SendEvent(CreateStoppedEvent("exception", e.Thread, ex.Message));
                }
                _suspended.Set();
            };

            _session.TargetUnhandledException += (sender, e) =>
            {
                Stopped();
                var ex = DebuggerActiveException();
                if (ex != null)
                {
                    _exception = ex.Instance;
                    SendEvent(CreateStoppedEvent("exception", e.Thread, ex.Message));
                }
                _suspended.Set();
            };

            _session.TargetStarted += (sender, e) =>
            {
                DapLogger.Log(TRACE, "[event] TargetStarted");
                _suspended.Reset();
                _activeFrame = null;
            };

            _session.TargetReady += (sender, e) =>
            {
                _activeProcess = _session?.GetProcesses().SingleOrDefault();
                _targetReady = true;
                _debuggerReady.TrySetResult(true);
                RestartDetector.Arm();
                ReportAllBreakpointsAgain();
            };

            _session.TargetExited += (sender, e) =>
            {
                DebuggerKill();

                _debuggeeKilled = true;

                Terminate("target exited");

                _suspended.Set();
            };

            _session.TargetInterrupted += (sender, e) =>
            {
                DapLogger.Log(TRACE, "[event] TargetInterrupted");
                _suspended.Set();
            };

            _session.TargetEvent += (sender, e) =>
            {
            };

            _session.TargetThreadStarted += (sender, e) =>
            {
                int tid = (int)e.Thread.Id;
                lock (_seenThreads)
                {
                    _seenThreads[tid] = new Protocol.Thread(tid, e.Thread.Name);
                }
                SendEvent(new ThreadEvent("started", tid));
            };

            _session.TargetThreadStopped += (sender, e) =>
            {
                int tid = (int)e.Thread.Id;
                lock (_seenThreads)
                {
                    _seenThreads.Remove(tid);
                }
                SendEvent(new ThreadEvent("exited", tid));
            };

            _session.OutputWriter = (isStdErr, text) =>
            {
                SendOutput(isStdErr ? "stderr" : "stdout", text);
            };
        }

        public override void Initialize(Response response, dynamic args)
        {
            var clientId = GetString(args, "clientID");
            if (!_launchKeysExplicit)
            {
                _launchPropertyKeys = LaunchPropertyKeys.ForClient(clientId);
            }
            var clientName = GetString(args, "clientName");
            _debuggerName = DebuggerNameFor(clientId, clientName);
            LogClient(clientId, clientName);

            OperatingSystem os = Environment.OSVersion;
            if (os.Platform != PlatformID.MacOSX && os.Platform != PlatformID.Unix && os.Platform != PlatformID.Win32NT)
            {
                SendErrorResponse(response, 3000, "Mono Debug is not supported on this platform ({_platform}).", new { _platform = os.Platform.ToString() }, true, true);
                return;
            }

            SendResponse(response, new Capabilities()
            {
                supportsConfigurationDoneRequest = true,
                supportsFunctionBreakpoints = false,
                supportsConditionalBreakpoints = false,
                supportsEvaluateForHovers = false,
                supportsProgressReporting = true,
                supportsDelayedStackTraceLoading = true,
                exceptionBreakpointFilters = new dynamic[0]
            });

            // Mono Debug is ready to accept breakpoints immediately
            SendEvent(new InitializedEvent());
        }

        /// <summary>
        /// Evaluation options for the debugger. Without <paramref name="allowMethodEvaluation"/> nothing the user
        /// inspects can run code in the app: no method calls, property getters or ToString.
        /// </summary>
        public static EvaluationOptions CreateEvaluationOptions(bool allowMethodEvaluation)
        {
            var options = EvaluationOptions.DefaultOptions;
            options.AllowTargetInvoke = allowMethodEvaluation;
            options.AllowMethodEvaluation = allowMethodEvaluation;
            options.AllowToStringCalls = allowMethodEvaluation;
            return options;
        }

        public override async Task Launch(Response response, dynamic args)
        {
            _attachMode = false;

            var errorMsg = string.Empty;

            try
            {
                // Safely access __exceptionOptions - it may not exist on the dynamic args
                dynamic? exceptionOptions = null;
                try
                {
                    exceptionOptions = args.__exceptionOptions;
                }
                catch (Exception)
                {
                    // Property doesn't exist, which is fine - SetExceptionBreakpoints handles null
                }
                SetExceptionBreakpoints(exceptionOptions);

                var launchOptions = new LaunchData(args, _launchPropertyKeys);
                _debuggerSessionOptions.EvaluationOptions = CreateEvaluationOptions(launchOptions.AllowMethodEvaluation);
                if (!string.IsNullOrWhiteSpace(launchOptions.DebuggerName))
                {
                    _debuggerName = launchOptions.DebuggerName.Trim();
                }

                var valid = launchOptions.Validate();
                if (!valid.success)
                {
                    SendErrorResponse(response, 3002, valid.message);
                    return;
                }

                var host = GetString(args, "address");
                IPAddress address = string.IsNullOrWhiteSpace(host) ? IPAddress.Loopback : DapUtilities.ResolveIPAddress(host)!;
                if (address == null)
                {
                    SendErrorResponse(response, 3013, "Invalid address '{address}'.", new { address = address });
                    return;
                }

                if (_ctsDeployMeadow != null && !_ctsDeployMeadow.IsCancellationRequested)
                    _ctsDeployMeadow.Cancel();

                _ctsDeployMeadow = new CancellationTokenSource();

                string? outputPath = launchOptions.GetBuildProperty("OutputPath");
                if (string.IsNullOrWhiteSpace(outputPath))
                {
                    throw new InvalidOperationException($"MSBuild property 'OutputPath' not found or empty. Check that MSBuildPropertyFile exists at: {launchOptions.MSBuildPropertyFile}");
                }

                var fullOutputPath = DapUtilities.FixPathSeparators(outputPath);

                if (string.IsNullOrWhiteSpace(fullOutputPath))
                {
                    throw new InvalidOperationException("FixPathSeparators returned empty output path");
                }

                if (!Directory.Exists(fullOutputPath))
                {
                    throw new DirectoryNotFoundException($"Output path does not exist: {fullOutputPath}");
                }

                var logger = new DebugSessionLogger(l => Log(l));
                var deploymentCallbacks = new DeploymentCallbackAdapter(_eventEmitter, HandleDeviceMessage);

                var isDebugging = launchOptions.IsDebugging;

                _meadowDeployer = new MeadowDeployer(deploymentCallbacks, logger, launchOptions.Serial!, _ctsDeployMeadow.Token)
                {
                    ProjectPath = launchOptions.ProjectPath,
                    ProjectConfiguration = launchOptions.ProjectConfiguration ?? "Debug"
                };

                IMeadowConnection? meadowConnection;
                try
                {
                    if (launchOptions.SkipDeploy)
                    {
                        meadowConnection = await _meadowDeployer.ConnectForDebuggingAsync();
                    }
                    else
                    {
                        meadowConnection = await _meadowDeployer.DeployAsync(fullOutputPath!, isDebugging);
                    }

                    if (meadowConnection == null)
                    {
                        throw new InvalidOperationException("Failed to establish Meadow connection");
                    }
                }
                catch (Exception deployEx)
                {
                    throw new InvalidOperationException($"Deployment/connection failed: {deployEx.Message}", deployEx);
                }

                if (!isDebugging)
                {
                    // Deploy without debugging: the app must keep running after the adapter goes away.
                    _meadowDeployer.LeaveRuntimeRunning = true;
                }

                if (isDebugging)
                {
                    _attachMode = true;

                    // The port only links the two ends of the tunnel inside this process, so any free port will do.
                    // Fall back when the configured one cannot be bound (taken by another program, or blocked).
                    var debugPort = launchOptions.DebugPort;
                    if (!DapUtilities.IsPortAvailable(debugPort))
                    {
                        var freePort = DapUtilities.FindFreePort(debugPort);
                        Log($"Debug port {debugPort} is not available, using {freePort} instead.");
                        debugPort = freePort;
                    }

                    // Let the client finish sending its breakpoints (configurationDone) before the
                    // debugger connects and the app starts, so startup breakpoints are not missed.
                    // Timeout so clients that never send it still work.
                    await Task.WhenAny(_configurationDone.Task, Task.Delay(CONFIGURATION_DONE_TIMEOUT, _ctsDeployMeadow.Token));

                    // Start the debugging session in a background task.
                    // StartDebuggingSession internally:
                    //   1. Starts a TCP listener on the debug port
                    //   2. Waits for a client (us) to connect
                    //   3. Then tells the device to start debugging
                    // We must connect AFTER the listener starts but BEFORE it times out waiting.
                    var meadowDebuggingServerTask = Task.Run(async () =>
                    {
                        try
                        {
                            return await meadowConnection!.StartDebuggingSession(debugPort, logger, _ctsDeployMeadow.Token, _debuggerName);
                        }
                        catch (Exception ex)
                        {
                            Log($"[Launch] Debug server task error: {ex.GetType().Name}: {ex.Message}");
                            DapLogger.Log("[Launch] debug server task exception: {0}", ex);
                            throw;
                        }
                    }, _ctsDeployMeadow.Token);

                    // Give the TCP listener time to start before we try to connect
                    await Task.Delay(250, _ctsDeployMeadow.Token);

                    try
                    {
                        Connect(address, debugPort);
                    }
                    catch (Exception connectEx)
                    {
                        throw new InvalidOperationException($"Failed to connect to debugger: {connectEx.Message}", connectEx);
                    }

                    // Wait for the debugging session to be fully established
                    try
                    {
                        // Keep the server so Disconnect can stop the listener and release the port.
                        _meadowDebuggingServer = await meadowDebuggingServerTask;
                    }
                    catch (Exception sessionEx)
                    {
                        throw new InvalidOperationException($"Debug session start failed: {sessionEx.Message}", sessionEx);
                    }

                    // 2.x always has the debugger; a 3.x firmware may not.
                    if (MeadowVersion.IsV3OrLater(_meadowDeployer.OsVersion))
                    {
                        await MeadowV3Support.WaitForDebuggerAsync(
                            _debuggerReady.Task, V3DebuggerTimeout, _meadowDeployer.OsVersion, _ctsDeployMeadow.Token);
                    }
                }

                StartDeviceWatcher(launchOptions.Serial!);

                SendResponse(response);
                return;
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                Log($"[Launch] CRITICAL ERROR: {ex.GetType().Name}: {errorMsg}");
                DapLogger.Log("[Launch] exception: {0}", ex);
                if (ex.InnerException != null)
                {
                    Log($"[Launch] Inner exception: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
                }
            }

            SendErrorResponse(response, 3002, $"Launch failed: {errorMsg}");

            await Disconnect(response, (dynamic?)null);

            Terminate("Launch failed.");
        }

        /// <summary>
        /// Cleans a log line before it is shown to the user: stack traces are cut (the full text goes to the
        /// adapter log instead) and cancellation noise is dropped while the session is shutting down.
        /// Returns null when the line should not be shown at all.
        /// </summary>
        public static string? FilterLogMessage(string message, bool shuttingDown)
        {
            var traceIndex = message.IndexOf("StackTrace:", StringComparison.Ordinal);
            if (traceIndex >= 0)
            {
                DapLogger.Log("[log] {0}", message);
                message = message.Substring(0, traceIndex).TrimEnd();
            }

            if (shuttingDown &&
                (message.Contains("Operation Cancelled", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("operation was canceled", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            return string.IsNullOrWhiteSpace(message) ? null : message;
        }

        private bool IsShuttingDown
        {
            get
            {
                lock (_cleanupLock)
                {
                    return _cleanupTask != null;
                }
            }
        }

        private void Log(string message)
        {
            var filtered = FilterLogMessage(message, IsShuttingDown);
            if (filtered == null)
            {
                return;
            }
            message = filtered;

            if (_previousLogMessage != message)
            {
                if (message.StartsWith("stdout") || message.StartsWith("info"))
                {
                    // This appears in blue as it is from "Meadow"
                    // Strip only the leading "stdout:" / "info:" tag; later colons (e.g. timestamps) are content.
                    var colon = message.IndexOf(':');
                    if (colon >= 0)
                    {
                        var output = message.Substring(colon + 1);
                        _eventEmitter.EmitOutput(OutputCategory.Meadow, output + Environment.NewLine);
                    }
                }
                else
                {
                    // This appears in yellow as it's coming from VS
                    _eventEmitter.EmitOutput(OutputCategory.Console, message + Environment.NewLine);
                }

                _previousLogMessage = message;
            }
        }

        public override void ConfigurationDone(Response response, dynamic args)
        {
            _configurationDone.TrySetResult(true);
            SendResponse(response);
        }

        public override void Attach(Response response, dynamic args)
        {
            _attachMode = true;

            // Safely access __exceptionOptions - it may not exist on the dynamic args
            dynamic? exceptionOptions = null;
            try
            {
                exceptionOptions = args.__exceptionOptions;
            }
            catch
            {
                // Property doesn't exist, which is fine - SetExceptionBreakpoints handles null
            }
            SetExceptionBreakpoints(exceptionOptions);

            // validate argument 'address'
            var host = GetString(args, "address");
            if (host == null)
            {
                SendErrorResponse(response, 3007, "Property 'address' is missing or empty.");
                return;
            }

            // validate argument 'port'
            var port = GetInt(args, "port", -1);
            if (port == -1)
            {
                SendErrorResponse(response, 3008, "Property 'port' is missing.");
                return;
            }

            IPAddress? address = DapUtilities.ResolveIPAddress(host);
            if (address == null)
            {
                SendErrorResponse(response, 3013, "Invalid address '{address}'.", new { address = address });
                return;
            }

            Connect(address, port);

            SendResponse(response);
        }

        public override Task Disconnect(Response response, dynamic arguments)
        {
            // Send response immediately to prevent IDE timeout.
            // All cleanup happens in the background, and the host waits for it (bounded)
            // via WaitForCleanupAsync before the process exits.
            SendResponse(response);

            lock (_cleanupLock)
            {
                _cleanupTask ??= Task.Run(CleanupAsync);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Starts the cleanup if it has not started yet (the client went away without a disconnect, or the
        /// host was told to stop) and waits for it, bounded.
        /// </summary>
        public Task ShutdownAsync(TimeSpan timeout)
        {
            lock (_cleanupLock)
            {
                _cleanupTask ??= Task.Run(CleanupAsync);
            }

            return WaitForCleanupAsync(timeout);
        }

        /// <summary>
        /// Waits (bounded) for the background disconnect cleanup so the host does not exit mid-cleanup.
        /// </summary>
        public async Task WaitForCleanupAsync(TimeSpan timeout)
        {
            Task? cleanup;
            lock (_cleanupLock)
            {
                cleanup = _cleanupTask;
            }

            if (cleanup != null)
            {
                await Task.WhenAny(cleanup, Task.Delay(timeout)).ConfigureAwait(false);
            }
        }

        private async Task CleanupAsync()
        {
            try
            {
                // Abort any deploy or connect still in flight.
                try
                {
                    if (_ctsDeployMeadow != null && !_ctsDeployMeadow.IsCancellationRequested)
                    {
                        _ctsDeployMeadow.Cancel();
                    }
                }
                catch (Exception ex)
                {
                    Log($"[Disconnect] Exception cancelling deploy: {ex.GetType().Name}: {ex.Message}");
                }

                _deviceWatcher?.Dispose();
                _deviceWatcher = null;

                if (_deviceLost)
                {
                    if (_meadowDeployer != null)
                    {
                        // The device is gone or has restarted: leave it as it is.
                        _meadowDeployer.LeaveRuntimeRunning = true;
                    }

                    // Nothing on the device will answer the debugger. Close the proxy first, so that the
                    // soft debugger sees its connection end instead of waiting for replies.
                    await StopDebuggingServerAsync().ConfigureAwait(false);
                }

                // Critical: Resume device first while everything is still running
                if (_attachMode)
                {
                    lock (_lock)
                    {
                        if (_session != null)
                        {
                            try
                            {
                                lock (_breakpointLock)
                                {
                                    _breakpoints.Clear();
                                    _requestedLines.Clear();
                                    _lastReported.Clear();
                                }
                                if (!_deviceLost)
                                {
                                    _session.Breakpoints.Clear();
                                    _session.Continue();
                                }
                            }
                            catch (Exception ex)
                            {
                                Log($"[Disconnect] Exception resuming session: {ex.GetType().Name}: {ex.Message}");
                            }

                            try
                            {
                                // Close the soft debugger connection.
                                _session.Dispose();
                            }
                            catch (Exception ex)
                            {
                                Log($"[Disconnect] Exception disposing session: {ex.GetType().Name}: {ex.Message}");
                            }
                            _session = null;
                        }
                    }
                }
                else
                {
                    if (_process != null)
                    {
                        _process.Kill();
                        _process = null;
                    }
                    else
                    {
                        PauseDebugger();
                        DebuggerKill();

                        int waitCount = 0;
                        while (!_debuggeeKilled && waitCount < 100)
                        {
                            await Task.Delay(10).ConfigureAwait(false);
                            waitCount++;
                        }
                    }
                }

                // Now that device is resumed, stop the debugging server
                await StopDebuggingServerAsync().ConfigureAwait(false);

                // Dispose deployer (disables the runtime and releases the serial port)
                if (_meadowDeployer != null)
                {
                    try
                    {
                        _meadowDeployer.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log($"[Disconnect] Exception disposing deployer: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"[Disconnect] Error during cleanup: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private async Task StopDebuggingServerAsync()
        {
            var server = _meadowDebuggingServer;
            _meadowDebuggingServer = null;
            if (server == null)
            {
                return;
            }

            try
            {
                await server.StopListening().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"[Disconnect] Exception stopping listener: {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                server.Dispose();
            }
            catch (Exception ex)
            {
                Log($"[Disconnect] Exception disposing server: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public override void Continue(Response response, dynamic args)
        {
            WaitForSuspend();
            SendResponse(response, new ContinueResponseBody());
            Resume(() => _session!.Continue());
        }

        public override void Next(Response response, dynamic args)
        {
            WaitForSuspend();
            ActivateThread(args);
            SendResponse(response);
            Resume(() => _session!.NextLine());
        }

        public override void StepIn(Response response, dynamic args)
        {
            WaitForSuspend();
            ActivateThread(args);
            SendResponse(response);
            Resume(() => _session!.StepLine());
        }

        public override void StepOut(Response response, dynamic args)
        {
            WaitForSuspend();
            ActivateThread(args);
            SendResponse(response);
            Resume(() => _session!.Finish());
        }

        public override void Pause(Response response, dynamic args)
        {
            if (MeadowV3Support.SupportsPause(_meadowDeployer?.OsVersion))
            {
                SendResponse(response);
                PauseDebugger();
                return;
            }

            // Measured on a Meadow F7 (OS 2.3.0.2): vm.Suspend() never completes, and because the soft debugger
            // runs it on the session's single operation thread, the whole session then stops delivering events
            // (even breakpoint hits) until disconnect. Refuse the request instead of wedging the session.
            SendErrorResponse(response, 3016, "Pause is not supported by the Meadow runtime. Set a breakpoint instead.", null, true);
        }

        public override void SetExceptionBreakpoints(Response response, dynamic args)
        {
            SetExceptionBreakpoints(args.exceptionOptions);
            SendResponse(response);
        }

        public override void SetBreakpoints(Response response, dynamic args)
        {
            string? path = null;
            if (args.source != null)
            {
                string? p = (string?)args.source.path;
                if (p != null && p.Trim().Length > 0)
                {
                    path = p;
                }
            }
            if (path == null)
            {
                SendErrorResponse(response, 3010, "setBreakpoints: property 'source' is empty or misformed", null, false, true);
                return;
            }
            path = ConvertClientPathToDebugger(path);

            if (path == null || !HasMonoExtension(path))
            {
                // we only support breakpoints in files mono can handle
                SendResponse(response, new SetBreakpointsResponseBody());
                return;
            }

            int[] clientLines = GetBreakpointLines(args);
            HashSet<int> lin = new HashSet<int>();
            for (int i = 0; i < clientLines.Length; i++)
            {
                lin.Add(ConvertClientLineToDebugger(clientLines[i]));
            }

            // Existing breakpoints are matched by the line the client asked for, not the line they were bound to:
            // Mono.Debugging moves a breakpoint to the nearest statement, and comparing the moved line would
            // remove and re-insert it on every request (each insert costs the runtime a couple of seconds).
            var result = new Dictionary<int, (int Id, Mono.Debugging.Client.Breakpoint Breakpoint)>();

            lock (_breakpointLock)
            {
                var existing = new List<(int Id, int RequestedLine, Mono.Debugging.Client.Breakpoint Breakpoint)>();
                foreach (var be in _breakpoints)
                {
                    var bp = be.Value as Mono.Debugging.Client.Breakpoint;
                    if (bp != null && SamePath(bp.FileName, path))
                    {
                        existing.Add(((int)be.Key, _requestedLines.TryGetValue(be.Key, out var requested) ? requested : bp.Line, bp));
                    }
                }

                foreach (var (id, requestedLine, bp) in existing)
                {
                    if (lin.Contains(requestedLine))
                    {
                        result[requestedLine] = (id, bp);
                    }
                    else
                    {
                        _breakpoints.Remove(id);
                        _requestedLines.Remove(id);
                        _lastReported.Remove(id);
                        _session?.Breakpoints.Remove(bp);
                    }
                }

                foreach (var l in lin)
                {
                    if (result.ContainsKey(l))
                    {
                        continue;
                    }

                    WarnAboutBreakpointWhileRunning();

                    var id = _nextBreakpointId++;
                    var bp = _session?.Breakpoints.Add(path, l);
                    if (bp != null)
                    {
                        _breakpoints.Add(id, bp);
                        _requestedLines[id] = l;
                        result[l] = ((int)id, bp);
                    }
                }
            }

            var breakpoints = new List<Protocol.Breakpoint>();
            foreach (var clientLine in clientLines)
            {
                if (result.TryGetValue(ConvertClientLineToDebugger(clientLine), out var entry))
                {
                    var described = DescribeBreakpoint(entry.Id, entry.Breakpoint);
                    RememberReported(entry.Id, described);
                    breakpoints.Add(described);
                }
                else
                {
                    breakpoints.Add(new Protocol.Breakpoint(false, clientLine));
                }
            }

            SendResponse(response, new SetBreakpointsResponseBody(breakpoints));
        }

        /// <summary>
        /// Breakpoint stores turn file names into full paths, so a path as the client sent it can differ from the stored one
        /// (slashes, drive letter, and case on Windows).
        /// </summary>
        internal static bool SamePath(string? stored, string? requested)
        {
            if (stored == null || requested == null)
            {
                return stored == requested;
            }

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            try
            {
                return string.Equals(Path.GetFullPath(stored), Path.GetFullPath(requested), comparison);
            }
            catch (ArgumentException)
            {
                return string.Equals(stored, requested, comparison);
            }
        }

        private readonly object _breakpointLock = new object();
        private readonly Dictionary<long, int> _requestedLines = new Dictionary<long, int>();
        private readonly Dictionary<long, (bool Verified, int Line, string? Message)> _lastReported = new Dictionary<long, (bool, int, string?)>();

        /// <summary>
        /// The breakpoint as the client should see it: verified only once it is bound in the running target,
        /// on the line it was really bound to, with the reason when it could not be bound.
        /// </summary>
        private Protocol.Breakpoint DescribeBreakpoint(int id, Mono.Debugging.Client.Breakpoint bp)
        {
            var status = _session?.GetBreakEventStatus(bp) ?? BreakEventStatus.NotBound;
            var verified = status == BreakEventStatus.Bound;
            string? message = null;
            if (!verified)
            {
                message = UnboundMessage(status, _targetReady, _session?.GetBreakEventStatusMessage(bp));
            }

            return new Protocol.Breakpoint(id, verified, ConvertDebuggerLineToClient(bp.Line), message);
        }

        /// <summary>
        /// Why a breakpoint is not bound. Before the app has started "not yet" is accurate. Afterwards a line
        /// that is still unbound is either in code that has not loaded or has no code at all (blank line,
        /// comment, declaration), and the debugger cannot tell which, so say both.
        /// </summary>
        public static string? UnboundMessage(BreakEventStatus status, bool targetReady, string? debuggerMessage)
        {
            if (status == BreakEventStatus.NotBound && targetReady)
            {
                return "Not bound. Lines with no executable code (blank lines, comments, declarations) never bind; otherwise it binds when its code is loaded.";
            }

            return debuggerMessage;
        }

        private void RememberReported(int id, Protocol.Breakpoint described)
        {
            lock (_breakpointLock)
            {
                _lastReported[id] = (described.verified, described.line, described.message);
            }
        }

        /// <summary>
        /// A breakpoint was bound, failed to bind or was moved by the debugger: tell the client, after the
        /// request that created it has been answered.
        /// </summary>
        private void OnBreakpointChanged(object? sender, BreakpointEventArgs args)
        {
            var changed = args.Breakpoint;
            RunAfterQueuedRequests(() => ReportIfChanged(changed));
        }

        /// <summary>The wording for unbound breakpoints changes once the app is ready, so tell the client again.</summary>
        private void ReportAllBreakpointsAgain()
        {
            RunAfterQueuedRequests(() =>
            {
                List<Mono.Debugging.Client.Breakpoint> all;
                lock (_breakpointLock)
                {
                    all = _breakpoints.Values.OfType<Mono.Debugging.Client.Breakpoint>().ToList();
                }

                foreach (var bp in all)
                {
                    ReportIfChanged(bp);
                }
            });
        }

        private void ReportIfChanged(Mono.Debugging.Client.Breakpoint changed)
        {
            {
                long id = -1;
                lock (_breakpointLock)
                {
                    foreach (var entry in _breakpoints)
                    {
                        if (ReferenceEquals(entry.Value, changed))
                        {
                            id = entry.Key;
                            break;
                        }
                    }
                }

                if (id < 0)
                {
                    return; // removed in the meantime
                }

                var described = DescribeBreakpoint((int)id, changed);

                lock (_breakpointLock)
                {
                    if (_lastReported.TryGetValue(id, out var last) &&
                        last.Verified == described.verified && last.Line == described.line && last.Message == described.message)
                    {
                        return; // nothing the client does not already know
                    }

                    _lastReported[id] = (described.verified, described.line, described.message);
                }

                DapLogger.Log(TRACE, "[breakpoint] {0} verified={1} line={2} {3}", id, described.verified, described.line, described.message ?? "");
                SendEvent(new BreakpointEvent("changed", described));
            }
        }

        private bool _warnedAboutRunningBreakpoint;

        /// <summary>
        /// Measured on a Meadow F7: inserting a breakpoint while the app is running stalls the runtime for
        /// about two seconds, which can break timing sensitive code (a task cancelled inside an LED animation,
        /// for example). It cannot be avoided from here, so tell the user once per session.
        /// </summary>
        private void WarnAboutBreakpointWhileRunning()
        {
            if (_suspended.IsSet || _warnedAboutRunningBreakpoint)
            {
                return;
            }

            _warnedAboutRunningBreakpoint = true;
            SendOutput("console", "Note: adding a breakpoint while the app is running briefly stalls the Meadow runtime (about two seconds) and can disturb timing sensitive code. Setting breakpoints while stopped avoids this.\n");
        }

        public override void StackTrace(Response response, dynamic args)
        {
            // DAP: startFrame defaults to 0; levels of 0 or absent means all remaining frames.
            int startFrame = Math.Max(0, GetInt(args, "startFrame", 0));
            int maxLevels = GetInt(args, "levels", 0);
            int threadReference = GetInt(args, "threadId", 0);

            if (!WaitForSuspend())
            {
                SendErrorResponse(response, 3015, "notStopped", null, false);
                return;
            }

            ThreadInfo? thread = DebuggerActiveThread();
            if (thread != null && thread.Id != threadReference)
            {
                // Only the thread that stopped can be inspected. Measured on a Meadow F7: asking for the
                // frames of another thread blocks inside the soft debugger and wedges the whole session
                // (no further stops are delivered), because the runtime does not really suspend it.
                SendResponse(response, new StackTraceResponseBody(new List<Protocol.StackFrame>(), 0));
                return;
            }

            var stackFrames = new List<Protocol.StackFrame>();
            int totalFrames = 0;

            var bt = thread?.Backtrace;
            if (bt != null && bt.FrameCount >= 0)
            {
                totalFrames = bt.FrameCount;

                var endFrame = maxLevels > 0 ? Math.Min(totalFrames, startFrame + maxLevels) : totalFrames;
                for (var i = startFrame; i < endFrame; i++)
                {
                    var frame = bt.GetFrame(i);

                    string? path = frame.SourceLocation.FileName;

                    var hint = "subtle";
                    Protocol.Source? source = null;
                    if (!string.IsNullOrEmpty(path))
                    {
                        string sourceName = Path.GetFileName(path);
                        if (!string.IsNullOrEmpty(sourceName))
                        {
                            if (File.Exists(path))
                            {
                                source = new Protocol.Source(sourceName, ConvertDebuggerPathToClient(path), 0, "normal");
                                hint = "normal";
                            }
                            else
                            {
                                source = new Protocol.Source(sourceName, null, 1000, "deemphasize");
                            }
                        }
                    }

                    var frameHandle = _frameHandles.Create(frame);
                    string? name = frame.SourceLocation.MethodName;
                    int line = frame.SourceLocation.Line;
                    stackFrames.Add(new Protocol.StackFrame(frameHandle, name ?? "<unknown>", source, ConvertDebuggerLineToClient(line), 0, hint));
                }
            }

            SendResponse(response, new StackTraceResponseBody(stackFrames, totalFrames));
        }

        public override void Source(Response response, dynamic arguments)
        {
            SendErrorResponse(response, 1020, "No source available");
        }

        public override void Scopes(Response response, dynamic args)
        {
            int frameId = GetInt(args, "frameId", 0);
            var frame = _frameHandles.Get(frameId, null);

            var scopes = new List<Protocol.Scope>();

            if (frame != null)
            {
                if (frame.Index == 0 && _exception != null)
                {
                    scopes.Add(new Protocol.Scope("Exception", _variableHandles.Create(new ObjectValue[] { _exception })));
                }

                var locals = new[] { frame.GetThisReference() }.Concat(frame.GetParameters()).Concat(frame.GetLocalVariables()).Where(x => x != null).ToArray();
                if (locals.Length > 0)
                {
                    scopes.Add(new Protocol.Scope("Local", _variableHandles.Create(locals!)));
                }
            }

            SendResponse(response, new ScopesResponseBody(scopes));
        }

        public override void Variables(Response response, dynamic args)
        {
            int reference = GetInt(args, "variablesReference", -1);
            if (reference == -1)
            {
                SendErrorResponse(response, 3009, "variables: property 'variablesReference' is missing", null, false, true);
                return;
            }

            if (!WaitForSuspend())
            {
                SendErrorResponse(response, 3015, "notStopped", null, false);
                return;
            }
            var variables = new List<Protocol.Variable>();

            ObjectValue[]? children;
            if (_variableHandles.TryGet(reference, out children))
            {
                if (children != null && children.Length > 0)
                {
                    bool more = false;
                    if (children.Length > MAX_CHILDREN)
                    {
                        children = children.Take(MAX_CHILDREN).ToArray();
                        more = true;
                    }

                    if (children.Length < 20)
                    {
                        // Wait for all values at once.
                        WaitHandle.WaitAll(children.Select(x => x.WaitHandle).ToArray());
                        foreach (var v in children)
                        {
                            variables.Add(CreateVariable(v));
                        }
                    }
                    else
                    {
                        foreach (var v in children)
                        {
                            v.WaitHandle.WaitOne();
                            variables.Add(CreateVariable(v));
                        }
                    }

                    if (more)
                    {
                        variables.Add(new Protocol.Variable("...", null, null));
                    }
                }
            }

            SendResponse(response, new VariablesResponseBody(variables));
        }

        public override void Threads(Response response, dynamic args)
        {
            var threads = new List<Protocol.Thread>();
            var process = _activeProcess;
            if (process != null)
            {
                Dictionary<int, Protocol.Thread> d;
                lock (_seenThreads)
                {
                    d = new Dictionary<int, Protocol.Thread>(_seenThreads);
                }
                foreach (var t in process.GetThreads())
                {
                    int tid = (int)t.Id;
                    d[tid] = new Protocol.Thread(tid, t.Name);
                }
                threads = d.Values.ToList();
            }
            SendResponse(response, new ThreadsResponseBody(threads));
        }

        public override void Evaluate(Response response, dynamic args)
        {
            string? error = null;

            var expression = GetString(args, "expression");
            if (expression == null)
            {
                error = "expression missing";
            }
            else
            {
                int frameId = GetInt(args, "frameId", -1);
                var frame = _frameHandles.Get(frameId, null);
                if (frame != null)
                {
                    if (frame.ValidateExpression(expression))
                    {
                        var val = frame.GetExpressionValue(expression, _debuggerSessionOptions.EvaluationOptions);
                        val.WaitHandle.WaitOne();

                        var flags = val.Flags;
                        if (flags.HasFlag(ObjectValueFlags.Error) || flags.HasFlag(ObjectValueFlags.NotSupported))
                        {
                            error = val.DisplayValue;
                            if (error != null && error.IndexOf("reference not available in the current evaluation context") > 0)
                            {
                                error = "not available";
                            }
                        }
                        else if (flags.HasFlag(ObjectValueFlags.Unknown))
                        {
                            error = "invalid expression";
                        }
                        else if (flags.HasFlag(ObjectValueFlags.Object) && flags.HasFlag(ObjectValueFlags.Namespace))
                        {
                            error = "not available";
                        }
                        else
                        {
                            int handle = 0;
                            if (val.HasChildren)
                            {
                                handle = _variableHandles.Create(val.GetAllChildren());
                            }
                            SendResponse(response, new EvaluateResponseBody(val.DisplayValue, handle));
                            return;
                        }
                    }
                    else
                    {
                        error = "invalid expression";
                    }
                }
                else
                {
                    error = "no active stackframe";
                }
            }
            SendErrorResponse(response, 3014, "Evaluate request failed ({_reason}).", new { _reason = error });
        }

        //---- private ------------------------------------------

        private void SetExceptionBreakpoints(dynamic? exceptionOptions)
        {
            if (exceptionOptions != null)
            {
                try
                {
                    // clear all existing catchpoints
                    foreach (var cp in _catchpoints)
                    {
                        _session?.Breakpoints.Remove(cp);
                    }
                    _catchpoints.Clear();

                    var exceptions = exceptionOptions.ToObject<dynamic[]>();
                    for (int i = 0; i < exceptions.Length; i++)
                    {
                        var exception = exceptions[i];

                        string? exName = null;
                        string exBreakMode = exception.breakMode;

                        if (exception.path != null)
                        {
                            var paths = exception.path.ToObject<dynamic[]>();
                            var path = paths[0];
                            if (path.names != null)
                            {
                                var names = path.names.ToObject<dynamic[]>();
                                if (names.Length > 0)
                                {
                                    exName = names[0];
                                }
                            }
                        }

                        if (exName != null && exBreakMode == "always")
                        {
                            var cp = _session?.Breakpoints.AddCatchpoint(exName);
                            if (cp != null)
                            {
                                _catchpoints.Add(cp);
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // Exception setting exception breakpoints, but don't crash
                }
            }
        }

        private string _debuggerName = "DAP";

        /// <summary>
        /// The IDE name shown in debugger messages: the client's own 'clientName' when it sends one,
        /// otherwise a friendly name for a known 'clientID', otherwise "DAP".
        /// </summary>
        public static string DebuggerNameFor(string? clientId, string? clientName)
        {
            if (!string.IsNullOrWhiteSpace(clientName))
            {
                return clientName.Trim();
            }

            var id = (clientId ?? "").Trim().ToLowerInvariant();
            if (id.Contains("rider")) return "Rider";
            if (id.Contains("vscode") || id.Contains("code")) return "VS Code";
            if (id.Contains("visualstudio") || id == "vs") return "Visual Studio";
            return "DAP";
        }

        private void LogClient(string? clientId, string? clientName)
        {
            DapLogger.Log("client: id='{0}' name='{1}' launch keys='{2}'", clientId ?? "", clientName ?? "", _launchPropertyKeys.Name);
        }

        private void SendOutput(string category, string data)
        {
            if (!String.IsNullOrEmpty(data))
            {
                if (data[data.Length - 1] != '\n')
                {
                    data += '\n';
                }

                if (category.Contains("stdout") || category.Contains("stderr"))
                {
                    // This appears in the "Meadow" tab
                    _eventEmitter.EmitOutput(OutputCategory.Meadow, data);
                }
                else
                {
                    // This appears in the "Console" tab
                    _eventEmitter.EmitOutput(OutputCategory.Console, data);
                }
            }
        }

        /// <summary>
        /// Watches for an unplugged device. Started only once the debug session is up: a Meadow drops its
        /// USB port for a few seconds whenever it restarts the runtime (deploy, debug start), which must
        /// not look like device loss. A real unplug is permanent, hence the long tolerance.
        /// </summary>
        private void StartDeviceWatcher(string port)
        {
            _deviceWatcher?.Dispose();
            _deviceWatcher = new DevicePortWatcher(port, () => OnDeviceLost(port), TimeSpan.FromSeconds(1), requiredMisses: 8);
            _deviceWatcher.Start();
        }

        /// <summary>Armed when the debugger on the device answers.</summary>
        public DeviceRestartDetector RestartDetector { get; } = new DeviceRestartDetector();

        /// <summary>Watches the device's messages for a restart during a debug session.</summary>
        public void HandleDeviceMessage(string source, string message)
        {
            if (!RestartDetector.IsRestart(source, message) || IsShuttingDown)
            {
                return;
            }

            // This is called on the serial listener's thread, which must not wait for the cleanup.
            Task.Run(OnDeviceRestarted);
        }

        /// <summary>The message shown when the device restarts during a debug session.</summary>
        public static string DescribeRestart(string? osVersion)
        {
            var message = "The Meadow restarted during the debug session (for example after a crash or a reset), " +
                          "so the debugger is no longer attached. Ending the debug session.";

            if (!string.IsNullOrWhiteSpace(osVersion) && MeadowVersion.IsV3OrLater(osVersion))
            {
                message += " If you did not expect this, save any files listed by 'meadow file list crash' " +
                           "before you deploy again, as deploying removes them.";
            }

            return message;
        }

        private void OnDeviceRestarted()
        {
            _deviceLost = true;
            Log(DescribeRestart(_meadowDeployer?.OsVersion));

            // Tell the client first: closing the debugger connection also raises TargetExited.
            Terminate("device restarted");

            lock (_cleanupLock)
            {
                _cleanupTask ??= Task.Run(CleanupAsync);
            }
        }

        private void OnDeviceLost(string port)
        {
            _deviceLost = true;
            Log($"Meadow device on {port} was disconnected, ending the debug session.");

            lock (_cleanupLock)
            {
                _cleanupTask ??= Task.Run(CleanupAsync);
            }

            Terminate("device lost");
        }

        /// <summary>
        /// A terminated event tells the client the session ended without its asking. After a disconnect request
        /// Visual Studio ignores it with a warning, so it is not sent.
        /// </summary>
        public static bool ShouldSendTerminated(bool disconnectRequested) => !disconnectRequested;

        private void Terminate(string reason)
        {
            if (!_terminated)
            {
                // wait until we've seen the end of stdout and stderr
                for (int i = 0; i < 100 && (_stdoutEOF == false || _stderrEOF == false); i++)
                {
                    System.Threading.Thread.Sleep(100);
                }

                if (ShouldSendTerminated(DisconnectRequested))
                {
                    SendEvent(new TerminatedEvent());
                }

                _terminated = true;
                _process = null;
            }
        }

        private StoppedEvent CreateStoppedEvent(string reason, ThreadInfo ti, string? text = null)
        {
            return new StoppedEvent((int)ti.Id, reason, text);
        }

        /// <summary>
        /// Makes the thread named by the request's threadId the active one, so stepping acts on it.
        /// </summary>
        private void ActivateThread(dynamic args)
        {
            int threadId = GetInt(args, "threadId", 0);
            if (threadId == 0)
            {
                return;
            }

            var active = DebuggerActiveThread();
            if (active == null || active.Id != threadId)
            {
                FindThread(threadId)?.SetActive();
            }
        }

        private ThreadInfo? FindThread(int threadReference)
        {
            if (_activeProcess != null)
            {
                foreach (var t in _activeProcess.GetThreads())
                {
                    if (t.Id == threadReference)
                    {
                        return t;
                    }
                }
            }
            return null;
        }

        private void Stopped()
        {
            _exception = null;
            _variableHandles.Reset();
            _frameHandles.Reset();
        }

        private Protocol.Variable CreateVariable(ObjectValue v)
        {
            var dv = v.DisplayValue;
            if (dv == null)
            {
                dv = "<error getting value>";
            }

            if (dv.Length > 1 && dv[0] == '{' && dv[dv.Length - 1] == '}')
            {
                dv = dv.Substring(1, dv.Length - 2);
            }
            return new Protocol.Variable(v.Name, dv, v.TypeName, v.HasChildren ? _variableHandles.Create(v.GetAllChildren()) : 0);
        }

        /// <summary>
        /// Reads the requested lines from 'breakpoints' (current DAP), falling back to the deprecated 'lines'.
        /// </summary>
        private static int[] GetBreakpointLines(dynamic args)
        {
            try
            {
                Newtonsoft.Json.Linq.JToken? bps = args.breakpoints;
                if (bps is Newtonsoft.Json.Linq.JArray bpArray)
                {
                    return bpArray.Select(b => (int)b["line"]!).ToArray();
                }

                Newtonsoft.Json.Linq.JToken? lines = args.lines;
                if (lines is Newtonsoft.Json.Linq.JArray lineArray)
                {
                    return lineArray.Select(l => (int)l).ToArray();
                }
            }
            catch (Exception)
            {
                // fall through to empty
            }
            return Array.Empty<int>();
        }

        private bool HasMonoExtension(string path)
        {
            foreach (var e in MONO_EXTENSIONS)
            {
                if (path.EndsWith(e))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool GetBool(dynamic container, string propertyName, bool dflt = false)
        {
            try
            {
                return (bool)container[propertyName];
            }
            catch (Exception)
            {
                // ignore and return default value
            }
            return dflt;
        }

        private static int GetInt(dynamic container, string propertyName, int dflt = 0)
        {
            try
            {
                return (int)container[propertyName];
            }
            catch (Exception)
            {
                // ignore and return default value
            }
            return dflt;
        }

        private static string? GetString(dynamic args, string property, string? dflt = null)
        {
            try
            {
                var s = (string?)args[property];
                if (s == null)
                {
                    return dflt;
                }
                s = s.Trim();
                if (s.Length == 0)
                {
                    return dflt;
                }
                return s;
            }
            catch
            {
                return dflt;
            }
        }

        //-----------------------

        /// <summary>
        /// Waits (bounded) until the target is suspended. Returns false if it is still running.
        /// </summary>
        private bool WaitForSuspend()
        {
            return _suspended.Wait(SUSPEND_WAIT_MS);
        }

        /// <summary>
        /// Resumes the target. The suspended flag is cleared before the call so that a fast stop is not lost.
        /// </summary>
        private void Resume(Action action)
        {
            lock (_lock)
            {
                if (_session != null && !_session.IsRunning && !_session.HasExited)
                {
                    _suspended.Reset();
                    try
                    {
                        action();
                    }
                    catch
                    {
                        _suspended.Set();
                        throw;
                    }
                }
            }
        }

        private ThreadInfo? DebuggerActiveThread()
        {
            lock (_lock)
            {
                return _session?.ActiveThread;
            }
        }

        private Backtrace? DebuggerActiveBacktrace()
        {
            var thr = DebuggerActiveThread();
            return thr?.Backtrace;
        }

        private Mono.Debugging.Client.StackFrame? DebuggerActiveFrame()
        {
            if (_activeFrame != null)
                return _activeFrame;

            var bt = DebuggerActiveBacktrace();
            if (bt != null)
                return _activeFrame = bt.GetFrame(0);

            return null;
        }

        private ExceptionInfo? DebuggerActiveException()
        {
            var bt = DebuggerActiveBacktrace();
            return bt?.GetFrame(0).GetException();
        }

        private void Connect(IPAddress address, int port)
        {
            lock (_lock)
            {
                _debuggeeKilled = false;
                _suspended.Reset();

                var args0 = new Mono.Debugging.Soft.SoftDebuggerConnectArgs(string.Empty, address, port)
                {
                    MaxConnectionAttempts = MAX_CONNECTION_ATTEMPTS,
                    TimeBetweenConnectionAttempts = CONNECTION_ATTEMPT_INTERVAL
                };

                _session?.Run(new Mono.Debugging.Soft.SoftDebuggerStartInfo(args0), _debuggerSessionOptions);
            }
        }

        private void PauseDebugger()
        {
            lock (_lock)
            {
                DapLogger.Log(TRACE, "[pause] session={0} isRunning={1} hasExited={2}", _session != null, _session?.IsRunning, _session?.HasExited);
                if (_session != null && _session.IsRunning)
                {
                    _session.Stop();
                    DapLogger.Log(TRACE, "[pause] Stop() returned");
                }
            }
        }

        private void DebuggerKill()
        {
            lock (_lock)
            {
                if (_session != null)
                {
                    _suspended.Set();

                    if (!_session.HasExited)
                        _session.Exit();

                    _session.Dispose();
                    _session = null;
                }
            }
        }
    }
}
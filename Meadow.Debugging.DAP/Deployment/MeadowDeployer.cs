#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Meadow.CLI;
using Meadow.CLI.Commands.DeviceManagement;
using Meadow.Debugging.Core.Deployment;
using Meadow.Hcom;
using Meadow.Package;
using Meadow.Software;
using Microsoft.Extensions.Logging;

namespace Meadow.Debugging.DAP.Deployment
{
    /// <summary>
    /// Deploys applications to Meadow devices.
    /// Implements IDeploymentOrchestrator for use by any IDE (VSCode, Visual Studio, Rider).
    /// </summary>
    public class MeadowDeployer : IDeploymentOrchestrator
    {
        private readonly IDeploymentCallbacks _callbacks;
        private readonly ILogger _logger;
        private readonly CancellationToken _cancellationToken;
        private readonly SettingsManager _settingsManager;
        private readonly MeadowConnectionManager _connectionManager;

        private IMeadowConnection? _meadowConnection;
        private bool _disposed;

        public string PortName { get; }

        /// <summary>
        /// The OS version the device reported, empty until it has been asked.
        /// </summary>
        public string OsVersion { get; private set; } = string.Empty;

        /// <summary>
        /// The project file or folder, and the configuration. Needed to publish for Meadow OS 3.x.
        /// </summary>
        public string? ProjectPath { get; set; }
        public string ProjectConfiguration { get; set; } = "Debug";

        /// <summary>
        /// When set, disposing leaves the runtime as it is instead of disabling it. Used when the device has
        /// disappeared (nothing to talk to) and when the app was deployed without debugging and must keep running.
        /// </summary>
        public bool LeaveRuntimeRunning { get; set; }

        /// <summary>
        /// Create a new MeadowDeployer.
        /// </summary>
        /// <param name="callbacks">Callbacks for deployment events</param>
        /// <param name="logger">Logger instance</param>
        /// <param name="portName">Serial port name</param>
        /// <param name="cancellationToken">Cancellation token</param>
        public MeadowDeployer(
            IDeploymentCallbacks callbacks,
            ILogger logger,
            string portName,
            CancellationToken cancellationToken)
        {
            _callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            PortName = portName ?? throw new ArgumentNullException(nameof(portName));
            _cancellationToken = cancellationToken;

            _settingsManager = new SettingsManager();
            _connectionManager = new MeadowConnectionManager(_settingsManager);
        }

        /// <summary>
        /// Connects to the Meadow device without deploying.
        /// Used when deployment was already handled externally (e.g., by VS2022 deploy provider).
        /// </summary>
        public async Task<IMeadowConnection?> ConnectForDebuggingAsync()
        {
            if (_meadowConnection != null)
            {
                _meadowConnection.DeviceMessageReceived -= OnDeviceMessageReceived;
                _meadowConnection = null;
            }

            _logger.LogInformation("Connecting to Meadow (debug-only, skip deploy)...");

            _meadowConnection = _connectionManager.GetConnection(PortName);
            if (_meadowConnection == null)
            {
                _callbacks.OnError("No Meadow Connection available.");
                _logger.LogError("No Meadow Connection available.");
                return null;
            }

            _meadowConnection.DeviceMessageReceived += OnDeviceMessageReceived;

            await AttachAsync(_meadowConnection);

            try
            {
                var info = await _meadowConnection.GetDeviceInfo(_cancellationToken);
                OsVersion = info?.OsVersion ?? string.Empty;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                // Only used to explain a debugger that never answers.
                _logger.LogWarning($"Unable to read the device's OS version: {ex.Message}");
            }

            // The app already on the device has to be started in debug mode, exactly as after a deploy. A normal
            // stop leaves the runtime disabled, so nothing would run and no breakpoint could ever be hit; an app
            // that is already running was started without the debugger, so it is restarted.
            try
            {
                if (await _meadowConnection.IsRuntimeEnabled(_cancellationToken))
                {
                    _logger.LogInformation("Restarting the app so the debugger can attach...");
                    await _meadowConnection.RuntimeDisable(_cancellationToken);
                    await Task.Delay(1500, _cancellationToken);
                }

                await _meadowConnection.RuntimeEnable(_cancellationToken);
            }
            catch (Exception ex)
            {
                _callbacks.OnError($"Unable to start the app on the device: {ex.Message}", ex);
                throw;
            }

            return _meadowConnection;
        }

        public async Task<IMeadowConnection?> DeployAsync(string folder, bool isDebugging)
        {
            // Clean up previous connection
            if (_meadowConnection != null)
            {
                _meadowConnection.FileWriteProgress -= OnFileWriteProgress;
                _meadowConnection.DeviceMessageReceived -= OnDeviceMessageReceived;
                _meadowConnection = null;
            }

            _logger.LogInformation("Connecting to Meadow...");

            _meadowConnection = _connectionManager.GetConnection(PortName);

            if (_meadowConnection == null)
            {
                _callbacks.OnError("No Meadow Connection available.");
                _logger.LogError("No Meadow Connection available.");
                return null;
            }

            _meadowConnection.FileWriteProgress += OnFileWriteProgress;
            _meadowConnection.DeviceMessageReceived += OnDeviceMessageReceived;

            try
            {
                _logger.LogInformation("Checking runtime state...");
                await AttachAsync(_meadowConnection);

                if (await _meadowConnection.IsRuntimeEnabled(_cancellationToken))
                {
                    _logger.LogInformation("Disabling runtime...");
                    await _meadowConnection.RuntimeDisable(_cancellationToken);
                }

                var deviceInfo = await _meadowConnection.GetDeviceInfo(_cancellationToken);
                string osVersion = deviceInfo?.OsVersion ?? string.Empty;

                _logger.LogInformation($"Found Meadow with OS v{osVersion}");
                OsVersion = osVersion;

                var targetFramework = MeadowV3Support.ReadTargetFramework(Path.Combine(folder, "App.dll"));
                var isV3 = MeadowV3Support.UseV3Deployment(osVersion, targetFramework);

                var fileManager = new FileManager(null!);
                await fileManager.Refresh();

                if (isV3)
                {
                    var publishFolder = await PublishAsync(fileManager, folder, osVersion);

                    await AppManagerV3.DeployApplication(
                        _meadowConnection,
                        publishFolder,
                        isDebugging,
                        false,
                        _logger,
                        _cancellationToken);
                }
                else
                {
                    var packageManager = new PackageManager(fileManager);

                    await packageManager.TrimApplication(
                        new FileInfo(Path.Combine(folder, "App.dll")),
                        osVersion,
                        isDebugging,
                        cancellationToken: _cancellationToken);

                    await AppManager.DeployApplication(
                        packageManager,
                        _meadowConnection,
                        osVersion,
                        folder,
                        isDebugging,
                        false,
                        _logger,
                        _cancellationToken);
                }

                // Required delay before runtime enable
                await Task.Delay(1500, _cancellationToken);

                await _meadowConnection.RuntimeEnable(_cancellationToken);

                return _meadowConnection;
            }
            catch (Exception ex)
            {
                _callbacks.OnError($"Deployment failed: {ex.Message}", ex);
                throw;
            }
            finally
            {
                if (_meadowConnection != null)
                {
                    _meadowConnection.FileWriteProgress -= OnFileWriteProgress;
                }
            }
        }

        /// <summary>
        /// Meadow OS 3.x apps are trimmed by 'dotnet publish' against the firmware's assemblies.
        /// </summary>
        private async Task<string> PublishAsync(FileManager fileManager, string outputFolder, string osVersion)
        {
            var projectFile = MeadowV3Support.ResolveProjectFile(ProjectPath ?? string.Empty);
            var publishFolder = MeadowV3Support.GetPublishDirectory(outputFolder);
            var buildManager = new BuildManager(fileManager);

            _logger.LogInformation($"Publishing {Path.GetFileName(projectFile)} for Meadow OS v{osVersion}...");

            bool published;
            try
            {
                published = await Task.Run(
                    () => buildManager.PublishApplication(
                        projectFile,
                        osVersion,
                        ProjectConfiguration,
                        cancellationToken: _cancellationToken,
                        publishDir: publishFolder),
                    _cancellationToken);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                throw new InvalidOperationException(MeadowV3Support.DescribePublishException(ex, osVersion), ex);
            }

            _cancellationToken.ThrowIfCancellationRequested();

            if (!published)
            {
                throw new InvalidOperationException(MeadowV3Support.DescribePublishFailure(buildManager.BuildErrorText));
            }

            return publishFolder;
        }

        /// <summary>
        /// Opens the port and probes the device so it answers. WaitForMeadowAttach on its own only waits
        /// passively for the device to speak, which never happens when the running app is quiet.
        /// This mirrors what the Meadow CLI does before every device command.
        /// </summary>
        private async Task AttachAsync(IMeadowConnection connection)
        {
            await connection.Attach(_cancellationToken);
            await connection.WaitForMeadowAttach(_cancellationToken);
        }

        private void OnFileWriteProgress(object? sender, (string fileName, long completed, long total) e)
        {
            _callbacks.OnFileProgress(e.fileName, e.completed, e.total);
        }

        private void OnDeviceMessageReceived(object? sender, (string message, string? source) e)
        {
            _callbacks.OnDeviceMessage(e.source ?? "unknown", e.message);
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    if (_meadowConnection != null)
                    {
                        _meadowConnection.FileWriteProgress -= OnFileWriteProgress;
                        _meadowConnection.DeviceMessageReceived -= OnDeviceMessageReceived;
                        if (!LeaveRuntimeRunning)
                        {
                            try
                            {
                                // Own short timeout: the session token may already be cancelled. The wait is
                                // bounded because HCom can block forever on a port that has gone away.
                                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                                var connection = _meadowConnection;
                                var disable = Task.Run(() => connection.RuntimeDisable(cts.Token));
                                disable.Wait(TimeSpan.FromSeconds(6));
                            }
                            catch
                            {
                                // Ignore errors during cleanup
                            }
                        }

                        try
                        {
                            // Release the serial port so the next session or the CLI can open it.
                            _meadowConnection.Detach();
                            _meadowConnection.Dispose();
                        }
                        catch
                        {
                            // Ignore errors during cleanup
                        }
                        _meadowConnection = null;
                    }
                }
                _disposed = true;
            }
        }
    }
}

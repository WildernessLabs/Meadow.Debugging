#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meadow.CLI;
using Mono.Cecil;

namespace Meadow.Debugging.DAP.Deployment
{
    /// <summary>
    /// The decisions needed to deploy to and debug Meadow OS 3.x (and its 2.999 previews), kept apart from the
    /// device code so they can be tested without a board.
    /// </summary>
    public static class MeadowV3Support
    {
        private static readonly string[] ProjectExtensions = { ".csproj", ".fsproj", ".vbproj" };

        /// <summary>
        /// The framework an assembly was built for (".NETStandard,Version=v2.1"), or null when it cannot be read.
        /// </summary>
        public static string? ReadTargetFramework(string assemblyPath)
        {
            if (!File.Exists(assemblyPath))
            {
                return null;
            }

            try
            {
                using var assembly = AssemblyDefinition.ReadAssembly(assemblyPath);

                var attribute = assembly.CustomAttributes.FirstOrDefault(a =>
                    a.AttributeType.FullName == "System.Runtime.Versioning.TargetFrameworkAttribute");

                return attribute?.ConstructorArguments.FirstOrDefault().Value as string;
            }
            catch (BadImageFormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// True when the device needs the 3.x deployment. Throws when the app was built for the other generation.
        /// </summary>
        public static bool UseV3Deployment(string osVersion, string? targetFramework)
        {
            var isV3 = MeadowVersion.IsV3OrLater(osVersion);
            var framework = targetFramework ?? string.Empty;

            if (isV3 && framework.StartsWith(".NETStandard,", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"This device runs Meadow OS {osVersion}, which needs an app that targets net10.0, but this app targets " +
                    "netstandard2.1. Change the project's TargetFramework and Meadow packages, or connect a Meadow OS 2.x device.");
            }

            if (!isV3 && IsNet10OrLater(framework))
            {
                throw new InvalidOperationException(
                    $"This device runs Meadow OS {osVersion}, which needs an app that targets netstandard2.1, but this app " +
                    "targets net10.0 or later. Update the device to Meadow OS 3.x, or change the project's TargetFramework.");
            }

            return isV3;
        }

        private static bool IsNet10OrLater(string framework)
        {
            const string prefix = ".NETCoreApp,Version=v";

            return framework.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && Version.TryParse(framework.Substring(prefix.Length), out var version)
                && version.Major >= 10;
        }

        /// <summary>
        /// The project to publish. Clients send either the project file or the folder that holds it.
        /// </summary>
        public static string ResolveProjectFile(string projectPath)
        {
            if (File.Exists(projectPath))
            {
                if (ProjectExtensions.Contains(Path.GetExtension(projectPath), StringComparer.OrdinalIgnoreCase))
                {
                    return Path.GetFullPath(projectPath);
                }

                throw new InvalidOperationException($"'{projectPath}' is not a project file.");
            }

            if (!Directory.Exists(projectPath))
            {
                throw new FileNotFoundException($"Project not found: {projectPath}");
            }

            var projects = Directory.GetFiles(projectPath)
                .Where(f => ProjectExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (projects.Count == 1)
            {
                return Path.GetFullPath(projects[0]);
            }

            throw new InvalidOperationException(projects.Count == 0
                ? $"No project file found in '{projectPath}'."
                : $"'{projectPath}' holds more than one project file, so the app to deploy is ambiguous.");
        }

        /// <summary>
        /// Where to publish: a "publish" folder in the build output, as the Meadow CLI does.
        /// </summary>
        public static string GetPublishDirectory(string outputFolder)
        {
            var full = Path.GetFullPath(outputFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // The trailing separator is required by MSBuild's PublishDir.
            return Path.Combine(full, "publish") + Path.DirectorySeparatorChar;
        }

        /// <summary>
        /// A readable explanation of a failed publish from the build output.
        /// </summary>
        public static string DescribePublishFailure(IReadOnlyCollection<string> buildOutput)
        {
            const int maxLines = 20;

            var errors = buildOutput.Where(l => l.Contains(": error", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
            var lines = errors.Count > 0 ? errors.Take(maxLines) : buildOutput.TakeLast(maxLines);

            var message = "Publishing the app failed." + Environment.NewLine + string.Join(Environment.NewLine, lines);

            // NETSDK1045: the installed SDK cannot target the project's framework.
            if (buildOutput.Any(l => l.Contains("NETSDK1045", StringComparison.OrdinalIgnoreCase)))
            {
                message += Environment.NewLine + "Meadow OS 3.x apps need the .NET 10 SDK or later.";
            }

            return message;
        }

        /// <summary>
        /// Adds what to do about a missing firmware package, whose assemblies publishing needs.
        /// </summary>
        public static string DescribePublishException(Exception exception, string osVersion)
        {
            if (exception.Message.Contains("firmware package", StringComparison.OrdinalIgnoreCase))
            {
                return $"{exception.Message}. Download it with 'meadow firmware download -v {osVersion}' and try again.";
            }

            return $"Publishing the app failed: {exception.Message}";
        }

        /// <summary>
        /// Pause works on 3.x. On 2.x it can hang the session, so it stays refused there and when the version
        /// is not known.
        /// </summary>
        public static bool SupportsPause(string? osVersion) => MeadowVersion.IsV3OrLater(osVersion ?? string.Empty);

        /// <summary>
        /// Waits for the debugger to be accepted. Firmware without the managed debugger never answers, so
        /// without a limit the session would look as if it had started and no breakpoint would ever be hit.
        /// </summary>
        public static async Task WaitForDebuggerAsync(Task ready, TimeSpan timeout, string osVersion, CancellationToken cancellationToken)
        {
            var first = await Task.WhenAny(ready, Task.Delay(timeout, cancellationToken));

            if (first == ready)
            {
                await ready;
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            throw new TimeoutException(
                $"The app did not accept the debugger within {timeout.TotalSeconds:0} seconds. The firmware on this device " +
                $"(Meadow OS {osVersion}) may not include the managed debugger. Run without debugging, or update Meadow OS.");
        }
    }
}

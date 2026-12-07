#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Meadow.Debugging.DAP.Deployment;
using Xunit;

namespace Meadow.Debugging.Tests
{
    public sealed class MeadowV3SupportTests : IDisposable
    {
        private const string NetStandard = ".NETStandard,Version=v2.1";
        private const string Net10 = ".NETCoreApp,Version=v10.0";

        private readonly string _folder = Directory.CreateTempSubdirectory("meadow-v3-").FullName;

        public void Dispose() => Directory.Delete(_folder, true);

        private string Touch(string name)
        {
            var path = Path.Combine(_folder, name);
            File.WriteAllText(path, "");
            return path;
        }

        [Theory]
        [InlineData("2.5.2.1", NetStandard, false)]
        [InlineData("2.999.57.140", Net10, true)]
        [InlineData("3.0.0.0", Net10, true)]
        [InlineData("2.5.2.1", null, false)]
        [InlineData("3.0.0.0", null, true)]
        [InlineData("", NetStandard, false)]
        public void The_device_version_chooses_the_deployment(string osVersion, string? framework, bool expected)
        {
            Assert.Equal(expected, MeadowV3Support.UseV3Deployment(osVersion, framework));
        }

        [Theory]
        [InlineData("2.999.57.140", NetStandard, "needs an app that targets net10.0")]
        [InlineData("2.5.2.1", Net10, "needs an app that targets netstandard2.1")]
        public void An_app_for_the_other_generation_is_refused(string osVersion, string framework, string expected)
        {
            var error = Assert.Throws<InvalidOperationException>(() => MeadowV3Support.UseV3Deployment(osVersion, framework));
            Assert.Contains(expected, error.Message);
        }

        [Fact]
        public void The_target_framework_is_read_from_the_assembly()
        {
            var framework = MeadowV3Support.ReadTargetFramework(typeof(MeadowV3SupportTests).Assembly.Location);
            Assert.StartsWith(".NETCoreApp,Version=v", framework);
        }

        [Fact]
        public void An_unreadable_assembly_has_no_target_framework()
        {
            Assert.Null(MeadowV3Support.ReadTargetFramework(Path.Combine(_folder, "missing.dll")));
            Assert.Null(MeadowV3Support.ReadTargetFramework(Touch("empty.dll")));
        }

        [Fact]
        public void A_project_file_or_its_folder_is_accepted()
        {
            var project = Touch("App.csproj");

            Assert.Equal(project, MeadowV3Support.ResolveProjectFile(project));
            Assert.Equal(project, MeadowV3Support.ResolveProjectFile(_folder));
        }

        [Fact]
        public void A_folder_without_exactly_one_project_is_refused()
        {
            Assert.Throws<InvalidOperationException>(() => MeadowV3Support.ResolveProjectFile(_folder));

            Touch("One.csproj");
            Touch("Two.csproj");

            Assert.Throws<InvalidOperationException>(() => MeadowV3Support.ResolveProjectFile(_folder));
            Assert.Throws<InvalidOperationException>(() => MeadowV3Support.ResolveProjectFile(Touch("notes.txt")));
            Assert.Throws<FileNotFoundException>(() => MeadowV3Support.ResolveProjectFile(Path.Combine(_folder, "nope")));
        }

        [Fact]
        public void The_publish_folder_is_inside_the_output_folder()
        {
            var expected = Path.Combine(_folder, "publish") + Path.DirectorySeparatorChar;

            Assert.Equal(expected, MeadowV3Support.GetPublishDirectory(_folder));
            Assert.Equal(expected, MeadowV3Support.GetPublishDirectory(_folder + Path.DirectorySeparatorChar));
        }

        [Fact]
        public void A_failed_publish_reports_the_errors_and_the_sdk_needed()
        {
            var message = MeadowV3Support.DescribePublishFailure(new[]
            {
                "Determining projects to restore...",
                "Sdk.targets(1,1): error NETSDK1045: The current .NET SDK does not support targeting .NET 10.0.",
            });

            Assert.Contains("error NETSDK1045", message);
            Assert.Contains(".NET 10 SDK", message);
            Assert.DoesNotContain("Determining projects", message);
        }

        [Fact]
        public void A_missing_firmware_package_says_how_to_get_it()
        {
            var message = MeadowV3Support.DescribePublishException(
                new Exception("No firmware package found for Meadow F7 with version 3.0.0.0"), "3.0.0.0");

            Assert.Contains("meadow firmware download -v 3.0.0.0", message);
        }

        [Theory]
        [InlineData("2.999.59.7", true)]
        [InlineData("3.0.0.0", true)]
        [InlineData("2.5.2.1", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Pause_is_only_allowed_on_3x(string? osVersion, bool expected)
        {
            Assert.Equal(expected, MeadowV3Support.SupportsPause(osVersion));
        }

        [Fact]
        public async Task A_debugger_that_answers_is_accepted()
        {
            await MeadowV3Support.WaitForDebuggerAsync(Task.CompletedTask, TimeSpan.FromSeconds(5), "3.0.0.0", CancellationToken.None);
        }

        [Fact]
        public async Task A_debugger_that_never_answers_is_explained()
        {
            var never = new TaskCompletionSource<bool>().Task;

            var error = await Assert.ThrowsAsync<TimeoutException>(() =>
                MeadowV3Support.WaitForDebuggerAsync(never, TimeSpan.FromMilliseconds(20), "3.0.0.0", CancellationToken.None));

            Assert.Contains("may not include the managed debugger", error.Message);
        }

        [Fact]
        public async Task Waiting_for_the_debugger_can_be_cancelled()
        {
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            var never = new TaskCompletionSource<bool>().Task;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                MeadowV3Support.WaitForDebuggerAsync(never, TimeSpan.FromSeconds(5), "3.0.0.0", cancel.Token));
        }
    }
}

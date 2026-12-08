#nullable enable
using Meadow.Debugging.DAP.Session;
using Meadow.Debugging.DAP.Utilities;
using Xunit;

namespace Meadow.Debugging.Tests
{
    public class DeviceRestartTests
    {
        private const string Started = "Meadow successfully started MONO\n";

        [Fact]
        public void Runtime_starts_before_the_debugger_connected_are_not_restarts()
        {
            var detector = new DeviceRestartDetector();
            Assert.False(detector.IsRestart("info", Started));
            Assert.False(detector.IsRestart("info", Started));
        }

        [Fact]
        public void A_runtime_start_after_the_debugger_connected_is_reported_once()
        {
            var detector = new DeviceRestartDetector();
            detector.Arm();
            Assert.True(detector.IsRestart("info", Started));
            Assert.False(detector.IsRestart("info", Started));
        }

        [Theory]
        [InlineData("stdout", Started)]
        [InlineData("stderr", Started)]
        [InlineData("info", "Runtime enabled - restarting Meadow")]
        [InlineData("info", "")]
        public void App_output_and_other_messages_are_not_restarts(string source, string message)
        {
            var detector = new DeviceRestartDetector();
            detector.Arm();
            Assert.False(detector.IsRestart(source, message));
        }

        [Fact]
        public void A_restart_ends_the_session_and_says_why()
        {
            var session = new MeadowDebugSession();
            using var client = new DapClient(session);
            client.Call("initialize", new { adapterID = "meadow" });
            session.RestartDetector.Arm();

            session.HandleDeviceMessage("info", Started);

            var output = (string)client.Event("output")["body"]!["output"]!;
            Assert.Contains("restarted during the debug session", output);
            client.Event("terminated");
        }

        [Theory]
        [InlineData("2.999.59.8", true)]
        [InlineData("3.0.0.0", true)]
        [InlineData("2.5.2.1", false)]
        [InlineData("", false)]
        public void The_crash_file_advice_is_only_for_3x(string osVersion, bool advises)
        {
            Assert.Equal(advises, MeadowDebugSession.DescribeRestart(osVersion).Contains("meadow file list crash"));
        }
    }
}

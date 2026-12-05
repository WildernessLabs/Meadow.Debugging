#nullable enable
using Meadow.Debugging.DAP.Utilities;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meadow.Debugging.Tests
{
    public class LaunchDataTests
    {
        private static LaunchData Parse(object args)
            => new LaunchData(JObject.FromObject(args), LaunchPropertyKeys.VSCode);

        [Fact]
        public void NoDebug_defaults_to_false()
        {
            Assert.False(Parse(new { serial = "COM3" }).NoDebug);
        }

        [Fact]
        public void NoDebug_is_read_from_the_launch_request()
        {
            Assert.True(Parse(new { serial = "COM3", noDebug = true }).NoDebug);
        }

        [Theory]
        [InlineData(55555, false, true)]
        [InlineData(0, false, false)]
        [InlineData(1024, false, false)]
        [InlineData(55555, true, false)]
        public void IsDebugging_needs_a_debug_port_and_no_noDebug(int port, bool noDebug, bool expected)
        {
            var data = Parse(new { serial = "COM1", debugPort = port, noDebug });
            Assert.Equal(expected, data.IsDebugging);
        }

        [Fact]
        public void DebugPort_defaults_to_55555()
        {
            Assert.Equal(55555, Parse(new { serial = "COM3" }).DebugPort);
        }

        [Fact]
        public void Validate_rejects_a_missing_serial_port()
        {
            var valid = Parse(new { projectPath = "/p", msbuildPropertyFile = "/nope" }).Validate();
            Assert.False(valid.success);
        }
    }
}

namespace Meadow.Debugging.Tests
{
    public class LaunchPropertyKeysTests
    {
        [Theory]
        [InlineData("vscode", "vscode")]
        [InlineData("VisualStudio", "visualstudio")]
        [InlineData("vs", "visualstudio")]
        [InlineData("Rider", "rider")]
        [InlineData("JetBrains Rider", "rider")]
        [InlineData("something-new", "vscode")]
        [InlineData(null, "vscode")]
        public void ForClient_maps_the_client_id(string? clientId, string expected)
        {
            Assert.Equal(expected, Meadow.Debugging.DAP.Utilities.LaunchPropertyKeys.ForClient(clientId).Name);
        }
    }
}


namespace Meadow.Debugging.Tests
{
    public class PortTests
    {
        [Fact]
        public void IsPortAvailable_is_false_for_a_port_that_is_in_use()
        {
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

            Assert.False(Meadow.Debugging.DAP.Utilities.DapUtilities.IsPortAvailable(port));
        }

        [Fact]
        public void FindFreePort_returns_a_port_that_can_be_bound()
        {
            var port = Meadow.Debugging.DAP.Utilities.DapUtilities.FindFreePort(0);
            Assert.True(port > 0);
            Assert.True(Meadow.Debugging.DAP.Utilities.DapUtilities.IsPortAvailable(port));
        }
    }
}


namespace Meadow.Debugging.Tests
{
    public class LogFilterTests
    {
        private static string? Filter(string message, bool shuttingDown)
            => Meadow.Debugging.DAP.Session.MeadowDebugSession.FilterLogMessage(message, shuttingDown);

        [Fact]
        public void Stack_traces_are_cut_from_user_visible_messages()
        {
            var result = Filter("Something failed.\nStackTrace:\n   at Foo.Bar()", false);
            Assert.Equal("Something failed.", result);
        }

        [Fact]
        public void Cancellation_noise_is_dropped_while_shutting_down()
        {
            Assert.Null(Filter("Operation Cancelled", true));
            Assert.Null(Filter("Error receiving data from Visual Studio.\nError: The operation was canceled.\nStackTrace:\n   at X", true));
        }

        [Fact]
        public void Cancellation_messages_are_kept_when_not_shutting_down()
        {
            Assert.Equal("Operation Cancelled", Filter("Operation Cancelled", false));
        }

        [Fact]
        public void Normal_messages_pass_through_and_blank_ones_are_dropped()
        {
            Assert.Equal("Found Meadow with OS v2.3.0.2", Filter("Found Meadow with OS v2.3.0.2", true));
            Assert.Null(Filter("   ", false));
        }
    }
}


namespace Meadow.Debugging.Tests
{
    public class DebuggerNameTests
    {
        private static string Name(string? id, string? name)
            => Meadow.Debugging.DAP.Session.MeadowDebugSession.DebuggerNameFor(id, name);

        [Fact]
        public void Client_name_wins_when_present() => Assert.Equal("Visual Studio Code", Name("vscode", "Visual Studio Code"));

        [Fact]
        public void Known_client_ids_get_friendly_names()
        {
            Assert.Equal("VS Code", Name("vscode", null));
            Assert.Equal("Visual Studio", Name("visualstudio", " "));
            Assert.Equal("Rider", Name("Rider", null));
        }

        [Fact]
        public void Unknown_clients_fall_back_to_DAP()
        {
            Assert.Equal("DAP", Name(null, null));
            Assert.Equal("DAP", Name("something", ""));
        }
    }
}


namespace Meadow.Debugging.Tests
{
    public class DapLoggerTests
    {
        [Fact]
        public void Logging_after_close_keeps_what_was_already_written()
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dap-logger-" + System.Guid.NewGuid() + ".log");
            try
            {
                Meadow.Debugging.DAP.Utilities.DapLogger.LogFilePath = path;
                Meadow.Debugging.DAP.Utilities.DapLogger.Log("first line");
                Meadow.Debugging.DAP.Utilities.DapLogger.Close();
                Meadow.Debugging.DAP.Utilities.DapLogger.Log("line after close");
                Meadow.Debugging.DAP.Utilities.DapLogger.Close();

                var text = System.IO.File.ReadAllText(path);
                Assert.Contains("first line", text);
                Assert.Contains("line after close", text);
            }
            finally
            {
                Meadow.Debugging.DAP.Utilities.DapLogger.LogFilePath = null;
                try { System.IO.File.Delete(path); } catch { }
            }
        }
    }
}


namespace Meadow.Debugging.Tests
{
    public class UnboundMessageTests
    {
        [Fact]
        public void Before_the_app_starts_it_says_not_yet()
        {
            var m = Meadow.Debugging.DAP.Session.MeadowDebugSession.UnboundMessage(Mono.Debugging.Client.BreakEventStatus.NotBound, false, "not yet");
            Assert.Equal("not yet", m);
        }

        [Fact]
        public void After_the_app_starts_it_explains_lines_without_code()
        {
            var m = Meadow.Debugging.DAP.Session.MeadowDebugSession.UnboundMessage(Mono.Debugging.Client.BreakEventStatus.NotBound, true, "not yet");
            Assert.Contains("no executable code", m);
        }
    }
}


namespace Meadow.Debugging.Tests
{
    public class TerminatedEventTests
    {
        [Fact]
        public void Terminated_is_not_sent_once_the_client_asked_to_disconnect()
        {
            Assert.False(Meadow.Debugging.DAP.Session.MeadowDebugSession.ShouldSendTerminated(true));
        }

        [Fact]
        public void Terminated_is_sent_when_the_session_ends_on_its_own()
        {
            Assert.True(Meadow.Debugging.DAP.Session.MeadowDebugSession.ShouldSendTerminated(false));
        }
    }

    public class EvaluationOptionsTests
    {
        [Fact]
        public void Code_running_evaluation_is_off_by_default()
        {
            var o = Meadow.Debugging.DAP.Session.MeadowDebugSession.CreateEvaluationOptions(false);
            Assert.False(o.AllowTargetInvoke);
            Assert.False(o.AllowMethodEvaluation);
            Assert.False(o.AllowToStringCalls);
        }

        [Fact]
        public void Code_running_evaluation_can_be_turned_on()
        {
            var o = Meadow.Debugging.DAP.Session.MeadowDebugSession.CreateEvaluationOptions(true);
            Assert.True(o.AllowTargetInvoke);
            Assert.True(o.AllowMethodEvaluation);
            Assert.True(o.AllowToStringCalls);
        }
    }
}


namespace Meadow.Debugging.Tests
{
    public class SessionLogPathTests
    {
        [Fact]
        public void Keeps_only_the_newest_logs_and_creates_the_folder()
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dap-logs-" + System.Guid.NewGuid());
            try
            {
                for (var i = 0; i < 5; i++)
                {
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dir, $"meadow-adapter-2020-01-0{i + 1}.log"), "x");
                }
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "other.txt"), "keep me");

                var path = Meadow.Debugging.DAP.Utilities.DapLogger.CreateSessionLogPath(dir, keep: 3);

                var logs = System.IO.Directory.GetFiles(dir, "meadow-adapter-*.log");
                Assert.Equal(2, logs.Length);
                Assert.True(System.IO.File.Exists(System.IO.Path.Combine(dir, "other.txt")));
                Assert.StartsWith(dir, path);
                Assert.EndsWith(".log", path);
            }
            finally
            {
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }

        [Fact]
        public void Expands_environment_variables_in_the_folder()
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dap-logs-env-" + System.Guid.NewGuid());
            System.Environment.SetEnvironmentVariable("DAP_TEST_LOG_DIR", dir);
            try
            {
                var path = Meadow.Debugging.DAP.Utilities.DapLogger.CreateSessionLogPath("%DAP_TEST_LOG_DIR%");
                Assert.StartsWith(dir, path);
                Assert.True(System.IO.Directory.Exists(dir));
            }
            finally
            {
                System.Environment.SetEnvironmentVariable("DAP_TEST_LOG_DIR", null);
                try { System.IO.Directory.Delete(dir, true); } catch { }
            }
        }
    }
}

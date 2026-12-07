#nullable enable
using System.Linq;
using Xunit;

namespace Meadow.Debugging.Tests
{
    public class SessionProtocolTests
    {
        [Fact]
        public void Initialize_advertises_configurationDone_and_sends_initialized()
        {
            using var client = new DapClient();
            var response = client.Call("initialize", new { adapterID = "meadow" });

            Assert.True((bool)response["success"]!);
            Assert.True((bool)response["body"]!["supportsConfigurationDoneRequest"]!);
            client.Event("initialized");
        }

        [Fact]
        public void SetFunctionBreakpoints_gets_a_response()
        {
            using var client = new DapClient();
            var response = client.Call("setFunctionBreakpoints", new { breakpoints = new object[0] });
            Assert.True((bool)response["success"]!);
        }

        [Fact]
        public void ConfigurationDone_gets_a_response()
        {
            using var client = new DapClient();
            Assert.True((bool)client.Call("configurationDone")["success"]!);
        }

        [Fact]
        public void SetBreakpoints_reads_the_breakpoints_array()
        {
            using var client = new DapClient();
            client.Call("initialize", new { pathFormat = "path" });
            var response = client.Call("setBreakpoints", new
            {
                source = new { path = "/tmp/Foo.cs" },
                breakpoints = new[] { new { line = 5 }, new { line = 9 } }
            });

            var lines = response["body"]!["breakpoints"]!.Select(b => (int)b["line"]!).ToArray();
            Assert.Equal(new[] { 5, 9 }, lines);
        }

        [Fact]
        public void SetBreakpoints_reports_unbound_breakpoints_as_unverified_with_an_id()
        {
            using var client = new DapClient();
            client.Call("initialize", new { pathFormat = "path" });
            var response = client.Call("setBreakpoints", new
            {
                source = new { path = "/tmp/Foo.cs" },
                breakpoints = new[] { new { line = 5 }, new { line = 9 } }
            });

            var bps = response["body"]!["breakpoints"]!.ToArray();
            Assert.All(bps, b => Assert.False((bool)b["verified"]!));
            Assert.Equal(2, bps.Select(b => (int?)b["id"]).Distinct().Count());
        }

        [Fact]
        public void SetBreakpoints_keeps_the_same_ids_when_the_same_lines_are_sent_again()
        {
            using var client = new DapClient();
            client.Call("initialize", new { pathFormat = "path" });
            object args = new { source = new { path = "/tmp/Foo.cs" }, breakpoints = new[] { new { line = 5 } } };
            var first = (int?)client.Call("setBreakpoints", args)["body"]!["breakpoints"]![0]!["id"];
            var second = (int?)client.Call("setBreakpoints", args)["body"]!["breakpoints"]![0]!["id"];
            Assert.Equal(first, second);
        }

        [Fact]
        public void SetBreakpoints_keeps_the_same_ids_when_the_path_is_spelled_differently()
        {
            using var client = new DapClient();
            client.Call("initialize", new { pathFormat = "path" });
            object first = new { source = new { path = "/tmp/Foo.cs" }, breakpoints = new[] { new { line = 5 } } };
            object second = new { source = new { path = "/tmp/../tmp/Foo.cs" }, breakpoints = new[] { new { line = 5 } } };
            var a = (int?)client.Call("setBreakpoints", first)["body"]!["breakpoints"]![0]!["id"];
            var b = (int?)client.Call("setBreakpoints", second)["body"]!["breakpoints"]![0]!["id"];
            Assert.Equal(a, b);
        }

        [Fact]
        public void Initialize_advertises_delayed_stack_trace_loading()
        {
            using var client = new DapClient();
            var response = client.Call("initialize", new { adapterID = "meadow" });
            Assert.True((bool)response["body"]!["supportsDelayedStackTraceLoading"]!);
        }

        [Fact]
        public void SetBreakpoints_still_accepts_deprecated_lines()
        {
            using var client = new DapClient();
            var response = client.Call("setBreakpoints", new { source = new { path = "/tmp/Foo.cs" }, lines = new[] { 7 } });
            Assert.Equal(7, (int)response["body"]!["breakpoints"]![0]!["line"]!);
        }

        [Fact]
        public void SetBreakpoints_accepts_windows_paths_when_pathFormat_is_omitted()
        {
            using var client = new DapClient();
            client.Call("initialize", new { adapterID = "meadow" });
            var response = client.Call("setBreakpoints", new
            {
                source = new { path = @"C:\src\App\MeadowApp.cs" },
                breakpoints = new[] { new { line = 12 } }
            });
            Assert.Single(response["body"]!["breakpoints"]!);
        }

        [Fact]
        public void Failed_launch_sends_exactly_one_error_response()
        {
            using var client = new DapClient();
            var seq = client.Send("launch", new { });
            var response = client.Response(seq);
            Assert.False((bool)response["success"]!);

            // Give any duplicate response time to arrive, then check there is none.
            System.Threading.Thread.Sleep(300);
            var responses = client.Seen.Count(m => (string?)m["type"] == "response" && (int?)m["request_seq"] == seq);
            Assert.Equal(1, responses);
        }

        [Theory]
        [InlineData(false, null, false)]
        [InlineData(false, true, true)]
        [InlineData(true, null, true)]
        [InlineData(true, false, true)]
        public void Progress_support_can_be_declared_in_initialize_or_launch(bool atInitialize, bool? atLaunch, bool expected)
        {
            using var client = new DapClient();
            client.Call("initialize", new { supportsProgressReporting = atInitialize });
            client.Call("launch", atLaunch == null ? new { } : (object)new { supportsProgressReporting = atLaunch.Value });

            Assert.Equal(expected, client.Session.ClientSupportsProgressReporting);
        }

        [Fact]
        public void Requests_are_serviced_while_launch_is_running_or_failing()
        {
            using var client = new DapClient();
            client.Send("launch", new { });
            Assert.True((bool)client.Call("threads")["success"]!);
        }

        [Fact]
        public void Disconnect_ends_the_session_without_waiting_for_the_client_to_close()
        {
            using var client = new DapClient();
            client.Call("disconnect");
            Assert.True(client.SessionTask.Wait(3000), "Session should stop after disconnect");
        }

        [Fact]
        public void Continue_reports_all_threads_continued()
        {
            using var client = new DapClient();
            var response = client.Call("continue", new { threadId = 1 });
            Assert.True((bool)response["success"]!);
            Assert.True((bool)response["body"]!["allThreadsContinued"]!);
        }

        [Fact]
        public void StackTrace_and_variables_answer_without_a_target()
        {
            using var client = new DapClient();
            var stack = client.Call("stackTrace", new { threadId = 1 });
            Assert.True((bool)stack["success"]!);
            Assert.Empty(stack["body"]!["stackFrames"]!);

            var vars = client.Call("variables", new { variablesReference = 1000 });
            Assert.True((bool)vars["success"]!);
        }

        [Fact]
        public void Messages_do_not_contain_null_fields()
        {
            using var client = new DapClient();
            client.Call("initialize", new { adapterID = "meadow" });
            var initialized = client.Event("initialized");
            Assert.False(initialized.ContainsKey("body"));
        }

        [Fact]
        public void Pause_is_refused_with_a_clear_error_instead_of_wedging_the_session()
        {
            using var client = new DapClient();
            var response = client.Call("pause", new { threadId = 1 });
            Assert.False((bool)response["success"]!);
            Assert.Contains("not supported", (string)response["message"]!);
        }
    }
}

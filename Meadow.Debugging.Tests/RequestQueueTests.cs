#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Meadow.Debugging.DAP.Protocol;
using Meadow.Debugging.DAP.Session;
using Xunit;

namespace Meadow.Debugging.Tests
{
    /// <summary>
    /// A session whose 'threads' handler never returns, like a debugger call stuck on the device.
    /// </summary>
    public class HangingSession : DebugSession
    {
        public readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);

        protected override int RequestTimeoutMs => 300;

        public override void Threads(Response response, dynamic arguments)
        {
            Release.Wait();
            SendResponse(response);
        }

        public override void Initialize(Response response, dynamic args) => SendResponse(response);
        public override Task Launch(Response response, dynamic arguments) { SendResponse(response); return Task.CompletedTask; }
        public override void Attach(Response response, dynamic arguments) => SendResponse(response);
        public override Task Disconnect(Response response, dynamic arguments) { SendResponse(response); return Task.CompletedTask; }
        public override void SetBreakpoints(Response response, dynamic arguments) => SendResponse(response);
        public override void Continue(Response response, dynamic arguments) => SendResponse(response);
        public override void Next(Response response, dynamic arguments) => SendResponse(response);
        public override void StepIn(Response response, dynamic arguments) => SendResponse(response);
        public override void StepOut(Response response, dynamic arguments) => SendResponse(response);
        public override void Pause(Response response, dynamic arguments) => SendResponse(response);
        public override void StackTrace(Response response, dynamic arguments) => SendResponse(response);
        public override void Scopes(Response response, dynamic arguments) => SendResponse(response);
        public override void Variables(Response response, dynamic arguments) => SendResponse(response);
        public override void Source(Response response, dynamic arguments) => SendResponse(response);
        public override void Evaluate(Response response, dynamic arguments) => SendResponse(response);
    }

    public class RequestQueueTests
    {
        [Fact]
        public void A_stuck_request_does_not_block_disconnect()
        {
            var session = new HangingSession();
            using var client = new DapClient(session);

            client.Send("threads");
            var disconnect = client.Call("disconnect");

            Assert.True((bool)disconnect["success"]!);
            Assert.True(client.SessionTask.Wait(3000), "session should stop even though a request is stuck");
            session.Release.Set();
        }

        [Fact]
        public void A_stuck_request_is_answered_with_a_timeout_error()
        {
            var session = new HangingSession();
            using var client = new DapClient(session);

            var response = client.Call("threads");

            Assert.False((bool)response["success"]!);
            Assert.Contains("timed out", (string)response["message"]!);
            session.Release.Set();
        }

        [Fact]
        public void Later_requests_are_served_after_a_stuck_one_times_out()
        {
            var session = new HangingSession();
            using var client = new DapClient(session);

            client.Send("threads");
            var next = client.Call("stackTrace", new { threadId = 1 });

            Assert.True((bool)next["success"]!);
            session.Release.Set();
        }
    }
}

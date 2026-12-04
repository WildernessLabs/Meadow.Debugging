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

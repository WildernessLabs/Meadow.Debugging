#nullable enable
using System;
using System.Threading;
using Meadow.Debugging.DAP.Utilities;
using Xunit;

namespace Meadow.Debugging.Tests
{
    public class DevicePortWatcherTests
    {
        private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(20);

        [Fact]
        public void Fires_once_after_consecutive_misses()
        {
            var present = true;
            var lost = new ManualResetEventSlim(false);
            var count = 0;
            using var watcher = new DevicePortWatcher("COM3", () => { count++; lost.Set(); }, Tick, 2, _ => present);

            Assert.True(watcher.Start());
            present = false;

            Assert.True(lost.Wait(2000), "device loss should be reported");
            Thread.Sleep(150);
            Assert.Equal(1, count);
        }

        [Fact]
        public void Ignores_a_single_missed_sample()
        {
            var calls = 0;
            var lost = new ManualResetEventSlim(false);
            // exists at start, one miss, then back for good
            using var watcher = new DevicePortWatcher("COM3", () => lost.Set(), Tick, 2, _ => ++calls != 2);

            Assert.True(watcher.Start());
            Assert.False(lost.Wait(400));
        }

        [Fact]
        public void Does_not_start_when_the_port_is_not_local_or_missing()
        {
            var lost = new ManualResetEventSlim(false);
            using var watcher = new DevicePortWatcher("socket://localhost:1234", () => lost.Set(), Tick, 1, _ => false);

            Assert.False(watcher.Start());
            Assert.False(lost.Wait(200));
        }

        [Theory]
        [InlineData("COM3")]
        [InlineData("com12")]
        [InlineData(@"\\.\COM12")]
        public void A_windows_port_that_resolves_to_a_device_exists(string port)
        {
            Assert.True(DevicePortWatcher.WindowsPortExists(port, _ => 0));
        }

        [Fact]
        public void A_windows_port_with_no_device_behind_it_is_gone()
        {
            string? asked = null;
            Assert.False(DevicePortWatcher.WindowsPortExists(@"\\.\COM3", name => { asked = name; return 2; }));
            Assert.Equal("COM3", asked);
        }

        [Fact]
        public void Another_failure_does_not_count_as_a_lost_port()
        {
            Assert.True(DevicePortWatcher.WindowsPortExists("COM3", _ => 5));
        }

        [Theory]
        [InlineData("socket://localhost:1234")]
        [InlineData("NUL")]
        [InlineData("COM")]
        public void Names_that_are_not_serial_ports_are_not_watched(string name)
        {
            Assert.False(DevicePortWatcher.WindowsPortExists(name, _ => 0));
        }

        [Fact]
        public void PortExists_is_false_for_a_port_that_is_not_there()
        {
            Assert.False(DevicePortWatcher.PortExists("COM987"));
        }

        [Fact]
        public void PortExists_checks_unix_device_files()
        {
            Assert.False(DevicePortWatcher.PortExists("/dev/definitely-not-a-meadow"));
            Assert.False(DevicePortWatcher.PortExists(""));
        }
    }
}

#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace Meadow.Debugging.DAP.Utilities
{
    /// <summary>
    /// Detects that the device's serial port has gone away (USB unplugged, or a reset that
    /// re-enumerates the port). HCom does not raise a reliable event for this, and the soft
    /// debugger only talks to a local TCP proxy, so without a watcher the IDE would sit in a
    /// "running" state forever.
    /// </summary>
    public sealed class DevicePortWatcher : IDisposable
    {
        private readonly string _portName;
        private readonly Func<string, bool> _portExists;
        private readonly Action _onLost;
        private readonly int _requiredMisses;
        private readonly Timer _timer;
        private int _misses;
        private int _fired;

        public DevicePortWatcher(string portName, Action onLost, TimeSpan interval, int requiredMisses = 2, Func<string, bool>? portExists = null)
        {
            _portName = portName;
            _onLost = onLost;
            _requiredMisses = Math.Max(1, requiredMisses);
            _portExists = portExists ?? PortExists;
            _timer = new Timer(Poll, null, Timeout.Infinite, Timeout.Infinite);
            _interval = interval;
        }

        private readonly TimeSpan _interval;

        /// <summary>
        /// Starts watching. Does nothing when the port is not a local serial port that exists right now
        /// (for example socket or local routes), so those are never reported as lost.
        /// </summary>
        public bool Start()
        {
            if (!_portExists(_portName))
            {
                return false;
            }

            _timer.Change(_interval, _interval);
            return true;
        }

        private void Poll(object? state)
        {
            bool exists;
            try
            {
                exists = _portExists(_portName);
            }
            catch (Exception)
            {
                return; // cannot tell, assume still there
            }

            if (exists)
            {
                _misses = 0;
                return;
            }

            // Require consecutive misses so a transient listing glitch is not treated as device loss.
            if (++_misses >= _requiredMisses && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                _onLost();
            }
        }

        /// <summary>
        /// Cheap existence check for a serial port name (no device enumeration).
        /// </summary>
        public static bool PortExists(string portName)
        {
            if (string.IsNullOrWhiteSpace(portName))
            {
                return false;
            }

            if (portName.StartsWith("/"))
            {
                return File.Exists(portName);
            }

            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
                return key != null && key.GetValueNames()
                    .Select(n => key.GetValue(n)?.ToString())
                    .Any(v => string.Equals(v, portName, StringComparison.OrdinalIgnoreCase));
            }

            return false;
        }

        public void Dispose()
        {
            _timer.Dispose();
        }
    }
}

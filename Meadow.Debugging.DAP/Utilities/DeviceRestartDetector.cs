#nullable enable
using System;
using System.Threading;

namespace Meadow.Debugging.DAP.Utilities
{
    /// <summary>
    /// Detects that the device restarted its runtime during a debug session (a crash or a reset). The
    /// debugger on the device is gone then, but nothing else reports it: the soft debugger talks to a local
    /// TCP proxy that stays open, and the serial port is back before <see cref="DevicePortWatcher"/> counts
    /// it as lost. The OS announces every runtime start. It does so before the new runtime can answer a
    /// debugger, so an announcement after the debugger connected means that connection is dead.
    /// </summary>
    public sealed class DeviceRestartDetector
    {
        public const string RuntimeStartedMessage = "Meadow successfully started MONO";

        /// <summary>The source HCom gives messages from the OS, as opposed to the app's own output.</summary>
        public const string OsMessageSource = "info";

        private volatile bool _armed;
        private int _detected;

        /// <summary>Call once the debugger on the device has answered.</summary>
        public void Arm() => _armed = true;

        /// <summary>True the first time a message shows that the runtime restarted.</summary>
        public bool IsRestart(string source, string message)
        {
            return _armed
                && source == OsMessageSource
                && message != null
                && message.Contains(RuntimeStartedMessage, StringComparison.Ordinal)
                && Interlocked.Exchange(ref _detected, 1) == 0;
        }
    }
}

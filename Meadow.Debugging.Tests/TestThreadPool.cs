using System.Runtime.CompilerServices;
using System.Threading;

namespace Meadow.Debugging.Tests
{
    internal static class TestThreadPool
    {
        // Some tests park a thread-pool thread on purpose (a stuck request) while others wait for a timeout to fire.
        // On a runner with two cores the pool starts with two threads and adds more slowly, so those timeouts were
        // late enough to fail A_stuck_request_is_answered_with_a_timeout_error about one run in two.
        [ModuleInitializer]
        internal static void Init() => ThreadPool.SetMinThreads(32, 32);
    }
}

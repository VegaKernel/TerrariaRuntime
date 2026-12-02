// Client-only compatibility declarations for the generated dedicated-server source.
global using System;

namespace System.Windows.Threading
{
    public sealed class Dispatcher
    {
        public static Dispatcher CurrentDispatcher =>
            throw new PlatformNotSupportedException("Window dispatchers are not supported in the dedicated source candidate.");

        public void BeginInvoke(Action action) =>
            throw new PlatformNotSupportedException("Window dispatchers are not supported in the dedicated source candidate.");
    }
}

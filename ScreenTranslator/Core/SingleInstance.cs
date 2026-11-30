#nullable disable
using System;
using System.Threading;

namespace ScreenTranslator
{
    /// <summary>
    /// Only one ScreenTranslator may run per Windows session. Starting it again (Start menu, installer's
    /// "launch app" checkbox, autostart plus a manual start) does not create a second copy that fights for the
    /// shortcut: it asks the running copy to open Settings and exits.
    /// </summary>
    internal static class SingleInstance
    {
        private const string MutexName = @"Local\ScreenTranslator.SingleInstance";
        private const string SignalName = @"Local\ScreenTranslator.ShowSettings";

        private static Mutex mutex;
        private static EventWaitHandle signal;
        private static volatile bool stopping;

        /// <summary>True when this is the first copy.</summary>
        public static bool TryAcquire()
        {
            mutex = new Mutex(true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                mutex = null;
                return false;
            }

            signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);
            return true;
        }

        /// <summary>Called by a second copy: tells the first one to show its Settings window.</summary>
        public static void NotifyRunningInstance()
        {
            try
            {
                using (EventWaitHandle handle = EventWaitHandle.OpenExisting(SignalName))
                    handle.Set();
            }
            catch
            {
                // The first copy may still be starting up; nothing more to do.
            }
        }

        /// <summary>Called by the first copy: runs <paramref name="onSignal"/> whenever a second copy was started.</summary>
        public static void StartListening(Action onSignal)
        {
            if (signal == null)
                return;

            var thread = new Thread(() =>
            {
                try
                {
                    while (!stopping)
                    {
                        if (signal.WaitOne(500) && !stopping)
                            onSignal();
                    }
                }
                catch
                {
                    // handle disposed during shutdown
                }
            })
            {
                IsBackground = true,
                Name = "ScreenTranslator single instance listener"
            };

            thread.Start();
        }

        public static void Release()
        {
            stopping = true;

            try { mutex?.ReleaseMutex(); } catch { }
            mutex?.Dispose();
            mutex = null;

            signal?.Dispose();
            signal = null;
        }
    }
}

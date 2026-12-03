using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace ELD.LcdYouTube
{
    internal sealed class StaCaptureWake : IDisposable
    {
        const uint HighResolution = 0x2;
        const uint ModifyAndSynchronize = 0x00100002;

        readonly SynchronizationContext context;
        readonly Action tick;
        readonly EventWaitHandle waitHandle;
        readonly RegisteredWaitHandle registration;
        readonly Timer fallback;
        int disposed, queued, period;

        internal StaCaptureWake(SynchronizationContext context, Action tick)
        {
            this.context = context;
            this.tick = tick;
            var timer = CreateWaitableTimerEx(IntPtr.Zero, null, HighResolution, ModifyAndSynchronize);
            if (timer.IsInvalid)
            {
                timer.Dispose();
                fallback = new Timer(_ => Signal());
                return;
            }
            waitHandle = new AutoResetEvent(false);
            var original = waitHandle.SafeWaitHandle;
            waitHandle.SafeWaitHandle = timer;
            original.Dispose();
            registration = ThreadPool.RegisterWaitForSingleObject(waitHandle, (_, __) => Signal(),
                null, Timeout.Infinite, executeOnlyOnce: false);
        }

        internal void WakeEvery(int milliseconds)
        {
            if (period == milliseconds) return;
            period = milliseconds;
            if (waitHandle == null) fallback.Change(milliseconds, milliseconds);
            else
            {
                long relativeDue = -TimeSpan.TicksPerMillisecond * milliseconds;
                if (!SetWaitableTimer(waitHandle.SafeWaitHandle, ref relativeDue, milliseconds,
                    IntPtr.Zero, IntPtr.Zero, false))
                    throw new InvalidOperationException("Could not schedule the renderer capture wake.");
            }
        }

        internal void Signal()
        {
            if (Volatile.Read(ref disposed) != 0 || Interlocked.Exchange(ref queued, 1) != 0) return;
            try { context.Post(Invoke, null); }
            catch (InvalidOperationException) { Interlocked.Exchange(ref queued, 0); }
        }

        void Invoke(object unused)
        {
            Interlocked.Exchange(ref queued, 0);
            if (Volatile.Read(ref disposed) == 0) tick();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref disposed, 1);
            registration?.Unregister(null);
            waitHandle?.Dispose();
            fallback?.Dispose();
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWaitableTimerExW")]
        static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);

        [DllImport("kernel32.dll")]
        static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
            IntPtr completion, IntPtr arguments, bool resume);
    }
}

using System;
using System.Runtime.InteropServices;
using Core.Gfx;

namespace GameViewer.App.Forest
{
    // Shared GL sync objects; no client polling or normal-path glFinish.
    // One synchronous callback owns each transaction. The producer may overwrite
    // its resolve texture only after a consumer wait has been queued.
    internal sealed class SharedActorFence
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr FenceFn(uint condition, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void WaitFn(IntPtr sync, uint flags, ulong timeout);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void DeleteFn(IntPtr sync);
        [DllImport("opengl32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr wglGetProcAddress(string name);
        [DllImport("opengl32.dll", ExactSpelling = true)]
        private static extern IntPtr wglGetCurrentContext();
        [DllImport("opengl32.dll", EntryPoint = "glFlush")]
        private static extern void Flush();
        [DllImport("opengl32.dll", EntryPoint = "glFinish")]
        private static extern void Finish();

        [ThreadStatic] private static SharedActorFence current;
        [ThreadStatic] private static IntPtr apiContext;
        [ThreadStatic] private static FenceFn fence;
        [ThreadStatic] private static WaitFn wait;
        [ThreadStatic] private static DeleteFn delete;
        internal static long Submitted { get; private set; }
        internal static long Completed { get; private set; }
        internal static long RecoveryFinishes { get; private set; }
        internal static long Unavailable { get; private set; }

        private IntPtr producer, consumer;
        private WaitFn producerWait;
        private DeleteFn producerDelete;
        private bool acquired, consumerDone;
        private Action restoreConsumer;
        private static T Proc<T>(string name) where T : Delegate
        {
            var p = wglGetProcAddress(name);
            long n = p.ToInt64();
            return n == 0 || n == 1 || n == 2 || n == 3 || n == -1
                ? null : Marshal.GetDelegateForFunctionPointer<T>(p);
        }
        private static bool Load()
        {
            IntPtr ctx = wglGetCurrentContext();
            if (ctx == IntPtr.Zero) return false;
            if (ctx != apiContext)
            {
                apiContext = ctx;
                fence = Proc<FenceFn>("glFenceSync");
                wait = Proc<WaitFn>("glWaitSync");
                delete = Proc<DeleteFn>("glDeleteSync");
            }
            return fence != null && wait != null && delete != null;
        }
        internal static SharedActorFence TryBegin()
        {
            if (current != null || Gl.GetError() != 0 || !Load()) { ++Unavailable; return null; }
            IntPtr sync = fence(0x9117u, 0); // GL_SYNC_GPU_COMMANDS_COMPLETE
            if (sync == IntPtr.Zero || Gl.GetError() != 0)
            {
                if (sync != IntPtr.Zero) delete(sync);
                ++Unavailable; return null;
            }
            Flush(); // producer must submit its fence before the consumer waits
            ++Submitted;
            return current = new SharedActorFence { producer = sync, producerWait = wait, producerDelete = delete };
        }
        internal static bool TryAcquire(Action makeConsumerCurrent)
        {
            var t = current;
            if (t == null || t.acquired || Gl.GetError() != 0 || !Load()) return false;
            wait(t.producer, 0, ulong.MaxValue); // GL_TIMEOUT_IGNORED
            if (Gl.GetError() != 0) return false;
            t.restoreConsumer = makeConsumerCurrent; t.acquired = true;
            return true;
        }
        internal static void CompleteConsumer()
        {
            var t = current;
            if (t == null || !t.acquired || t.consumerDone) return;
            t.consumer = fence(0x9117u, 0);
            if (t.consumer == IntPtr.Zero || Gl.GetError() != 0)
            {
                // Rare driver failure: still guarantee safe producer reuse.
                Finish(); ++RecoveryFinishes;
                if (t.consumer != IntPtr.Zero) delete(t.consumer);
                t.consumer = IntPtr.Zero;
            }
            else Flush();
            t.consumerDone = true;
        }
        internal void EndProducer(Action makeProducerCurrent)
        {
            try
            {
                if (acquired && !consumerDone)
                {
                    restoreConsumer(); Finish(); ++RecoveryFinishes;
                }
                makeProducerCurrent();
                if (consumer != IntPtr.Zero)
                {
                    producerWait(consumer, 0, ulong.MaxValue);
                    if (Gl.GetError() != 0)
                    {
                        restoreConsumer(); Finish(); ++RecoveryFinishes;
                        makeProducerCurrent();
                    }
                    producerDelete(consumer);
                }
                if (acquired) ++Completed;
            }
            finally
            {
                try { makeProducerCurrent(); producerDelete(producer); }
                finally { current = null; }
            }
        }
    }
}

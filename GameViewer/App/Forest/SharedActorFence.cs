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
        private sealed class Api
        {
            internal long Generation;
            internal FenceFn Fence;
            internal WaitFn Wait;
            internal DeleteFn Delete;
        }
        // Native handles can be reused after disposal. Associate entry points
        // with the managed context AND its creation generation.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GlContext, Api> apis = new();
        internal static long Submitted { get; private set; }
        internal static long Completed { get; private set; }
        internal static long Acquired { get; private set; }
        internal static long Unconsumed { get; private set; }
        internal static long RecoveryFinishes { get; private set; }
        internal static long Unavailable { get; private set; }
        internal static long AcquireFailures { get; private set; }

        private IntPtr producer, consumer;
        private GlContext producerContext, consumerContext;
        private long producerGeneration, consumerGeneration;
        private Api consumerApi;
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
        private static Api Load(GlContext context, bool verifiedCurrent = false)
        {
            if (context == null || (!verifiedCurrent && !context.IsCurrent)) return null;
            var api = apis.GetValue(context, _ => new Api());
            if (api.Generation != context.ContextGeneration)
            {
                api.Fence = Proc<FenceFn>("glFenceSync");
                api.Wait = Proc<WaitFn>("glWaitSync");
                api.Delete = Proc<DeleteFn>("glDeleteSync");
                api.Generation = context.ContextGeneration;
            }
            return api.Fence != null && api.Wait != null && api.Delete != null ? api : null;
        }
        internal static SharedActorFence TryBegin(GlContext context)
        {
            if (current != null || Gl.GetError() != 0) { ++Unavailable; return null; }
            var api = Load(context);
            if (api == null) { ++Unavailable; return null; }
            IntPtr sync = api.Fence(0x9117u, 0); // GL_SYNC_GPU_COMMANDS_COMPLETE
            uint error = Gl.GetError();
            if (sync == IntPtr.Zero || error != 0)
            {
                if (sync != IntPtr.Zero) api.Delete(sync);
                ++Unavailable; return null;
            }
            Flush(); // producer must submit its fence before the consumer waits
            if (Gl.GetError() != 0) { api.Delete(sync); ++Unavailable; return null; }
            ++Submitted;
            return current = new SharedActorFence
            {
                producer = sync, producerWait = api.Wait, producerDelete = api.Delete,
                producerContext = context, producerGeneration = context.ContextGeneration
            };
        }
        internal static bool TryAcquire(GlContext context, Action makeConsumerCurrent)
        {
            var t = current;
            if (t == null || t.acquired || context == null || !context.IsCurrent ||
                t.producerContext.ContextGeneration != t.producerGeneration ||
                !context.SharesObjectsWith(t.producerContext) || Gl.GetError() != 0)
            { ++AcquireFailures; return false; }
            var api = Load(context, verifiedCurrent: true);
            if (api == null) { ++AcquireFailures; return false; }
            api.Wait(t.producer, 0, ulong.MaxValue); // GL_TIMEOUT_IGNORED
            if (Gl.GetError() != 0) { ++AcquireFailures; return false; }
            t.consumerApi = api; t.restoreConsumer = makeConsumerCurrent;
            t.consumerContext = context; t.consumerGeneration = context.ContextGeneration;
            t.acquired = true;
            ++Acquired;
            return true;
        }
        internal static void CompleteConsumer()
        {
            var t = current;
            if (t == null || !t.acquired || t.consumerDone) return;
            if (t.consumerContext.ContextGeneration != t.consumerGeneration)
                throw new InvalidOperationException("Consumer GL context generation changed during fence transfer");
            if (!t.consumerContext.IsCurrent)
            {
                t.restoreConsumer();
                if (!t.consumerContext.IsCurrent) throw new InvalidOperationException("Consumer GL context is unavailable");
            }
            t.consumer = t.consumerApi.Fence(0x9117u, 0);
            uint error = Gl.GetError();
            if (t.consumer == IntPtr.Zero || error != 0)
            {
                // Rare driver failure: still guarantee safe producer reuse.
                RecoveryFinish();
                if (t.consumer != IntPtr.Zero) t.consumerApi.Delete(t.consumer);
                t.consumer = IntPtr.Zero;
            }
            else
            {
                Flush();
                if (Gl.GetError() != 0)
                {
                    RecoveryFinish();
                    t.consumerApi.Delete(t.consumer);
                    t.consumer = IntPtr.Zero;
                }
            }
            t.consumerDone = true;
        }
        private static void RecoveryFinish()
        {
            ++RecoveryFinishes;
            Finish();
            if (Gl.GetError() != 0)
                throw new InvalidOperationException("Shared actor recovery finish failed");
        }
        private void RestoreConsumerAndFinish()
        {
            if (consumerContext == null || consumerContext.ContextGeneration != consumerGeneration)
                throw new InvalidOperationException("Consumer GL generation lost during recovery");
            restoreConsumer();
            if (!consumerContext.IsCurrent)
                throw new InvalidOperationException("Consumer GL context not restored");
            RecoveryFinish();
        }
        internal void EndProducer(Action makeProducerCurrent)
        {
            try
            {
                if (acquired && !consumerDone)
                {
                    RestoreConsumerAndFinish();
                }
                bool producerCurrent = producerContext.IsCurrent;
                if (!producerCurrent) { makeProducerCurrent(); producerCurrent = producerContext.IsCurrent; }
                if (!producerCurrent || producerContext.ContextGeneration != producerGeneration)
                    throw new InvalidOperationException("Producer GL context changed during fence transfer");
                if (consumer != IntPtr.Zero)
                {
                    producerWait(consumer, 0, ulong.MaxValue);
                    if (Gl.GetError() != 0)
                    {
                        RestoreConsumerAndFinish();
                        makeProducerCurrent();
                        if (!producerContext.IsCurrent || producerContext.ContextGeneration != producerGeneration)
                            throw new InvalidOperationException("Producer GL context not restored after recovery");
                    }
                    producerDelete(consumer);
                    consumer = IntPtr.Zero;
                }
                if (acquired) ++Completed; else ++Unconsumed;
            }
            finally
            {
                try
                {
                    if (!producerContext.IsCurrent) makeProducerCurrent();
                    if (producerContext.IsCurrent && producerContext.ContextGeneration == producerGeneration)
                    {
                        if (consumer != IntPtr.Zero) producerDelete(consumer);
                        producerDelete(producer);
                    }
                }
                finally { current = null; }
            }
        }
    }
}

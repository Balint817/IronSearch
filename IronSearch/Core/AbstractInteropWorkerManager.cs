using Il2CppInterop.Runtime;

namespace IronSearch.Core
{
    public abstract class AbstractInteropWorkerManager<T, TState>
    {
        private static int _globalIdCounter = 0;
        private readonly int _id = _globalIdCounter++;

        private readonly Thread[] _threads;
        protected readonly int _workerCount;

        private volatile bool _disposed;

        private int _stop;
        private int _nextIndex;

        private T[]? _data;
        private int _count;

        private int _generation;
        private Exception? _workerError;

        // Workers sleep on this monitor until Execute bumps the generation.
        private readonly object _wake = new();
        private readonly CountdownEvent _doneEvent;

        /// <summary>
        /// The first exception that escaped a worker during the last <see cref="Execute"/>, if any.
        /// </summary>
        protected Exception? WorkerError => Volatile.Read(ref _workerError);

        protected AbstractInteropWorkerManager(int workerCount)
        {
            _workerCount = workerCount;
            _threads = new Thread[workerCount];
            _doneEvent = new CountdownEvent(workerCount);

            for (int i = 0; i < workerCount; i++)
            {
                int workerIndex = i;

                _threads[i] = new Thread(() => WorkerLoop(workerIndex))
                {
                    IsBackground = true,
                    Name = $"InteropWorker_{_id}_{i}"
                };

                _threads[i].Start();
            }
        }

        protected abstract TState? ProcessItem(T item, TState? state);
        protected virtual TState? OnWorkerStart() => default;
        protected virtual TState? OnWorkerIteration(TState? state) => state;
        protected virtual void OnWorkerEnd(TState? state) { }

        private void RecordError(Exception ex)
        {
            Interlocked.CompareExchange(ref _workerError, ex, null);
            Volatile.Write(ref _stop, 1);
        }

        private void WorkerLoop(int workerIndex)
        {
            nint threadPtr = 0;
            TState? state = default;
            int lastSeenGeneration = 0;

            try
            {
                threadPtr = IL2CPP.il2cpp_thread_attach(IL2CPP.il2cpp_domain_get());
                try
                {
                    state = OnWorkerStart();
                }
                catch (Exception ex)
                {
                    RecordError(ex);
                }

                while (true)
                {
                    T[] data;
                    int count;

                    lock (_wake)
                    {
                        while (_generation == lastSeenGeneration && !_disposed)
                        {
                            Monitor.Wait(_wake);
                        }

                        if (_disposed)
                        {
                            return;
                        }

                        lastSeenGeneration = _generation;
                        data = _data!;
                        count = _count;
                    }

                    // An exception must never skip the Signal below, or Execute would wait forever.
                    try
                    {
                        while (Volatile.Read(ref _stop) == 0)
                        {
                            int index = Interlocked.Increment(ref _nextIndex) - 1;

                            if (index >= count)
                            {
                                break;
                            }

                            state = ProcessItem(data[index], state);
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordError(ex);
                    }

                    try
                    {
                        // still runs after a failure, so that per-run state is handed over and reset
                        state = OnWorkerIteration(state);
                    }
                    catch (Exception ex)
                    {
                        RecordError(ex);
                    }

                    _doneEvent.Signal();
                }
            }
            finally
            {
                OnWorkerEnd(state);

                if (threadPtr != 0)
                {
                    IL2CPP.il2cpp_thread_detach(threadPtr);
                }
            }
        }

        public void Execute(T[] data, int count)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(AbstractInteropWorkerManager<T, TState>));
            }

            _workerError = null;
            _doneEvent.Reset(_workerCount);

            lock (_wake)
            {
                _data = data;
                _count = count;

                _stop = 0;
                _nextIndex = 0;

                _generation++;
                Monitor.PulseAll(_wake);
            }

            _doneEvent.Wait();
        }

        public void Stop()
        {
            Volatile.Write(ref _stop, 1);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            lock (_wake)
            {
                _disposed = true;
                Monitor.PulseAll(_wake);
            }

            foreach (var t in _threads)
            {
                if (!t.Join(2000))
                {
                    try { t.Interrupt(); } catch { }
                }
            }

            _doneEvent.Dispose();
        }
    }
}
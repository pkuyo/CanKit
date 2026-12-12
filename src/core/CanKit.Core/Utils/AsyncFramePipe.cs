using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using CanKit.Core.Definitions;
using CanKit.Core.Diagnostics;
using System.Threading.Channels;
using CanKit.Abstractions.API.Common;
using CanKit.Abstractions.API.Common.Definitions;

namespace CanKit.Core.Utils;

public sealed class AsyncFramePipe<T>
{
    private readonly Channel<T> _channel;
    private readonly Action<T>? _onDropped;
    private int _completionStarted;

    private volatile TaskCompletionSource<Exception?> _exceptionPulse =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AsyncFramePipe(int? capacity = null, Action<T>? onDropped = null)
    {
        _onDropped = onDropped;
        if (capacity.HasValue)
        {
            var opt = new BoundedChannelOptions(capacity.Value)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            };

            _channel = onDropped is null
                ? Channel.CreateBounded<T>(opt)
                : Channel.CreateBounded<T>(opt, DropItem);
        }
        else
        {
            _channel = Channel.CreateUnbounded<T>();
        }
    }

    public void Publish(T frame)
    {
        if (!_channel.Writer.TryWrite(frame))
        {
            // The pipe is completed: nobody will read the frame, so release it.
            DropItem(frame);
        }
    }

    /// <summary>
    /// Completes the pipe. Pending and future reads end: <see cref="ReadAllAsync"/> finishes
    /// once the queue is empty, <see cref="ReceiveBatchAsync"/> returns what it has collected.
    /// Frames published afterwards are handed to the drop callback. Items still queued stay
    /// readable until <see cref="Clear()"/> releases them. Idempotent.
    /// </summary>
    public void Complete() => Complete(null);

    /// <summary>
    /// Completes the pipe with an optional terminal error. Pending and future asynchronous
    /// reads observe that error after queued items are drained, even if a fault pulse races completion.
    /// </summary>
    public void Complete(Exception? error)
    {
        if (Interlocked.CompareExchange(ref _completionStarted, 1, 0) == 0)
            _ = _channel.Writer.TryComplete(error);
    }

    /// <summary>
    /// Discards every queued item. Each one is handed to the drop callback so that pooled
    /// frame memory is released. Callback failures are logged without interrupting cleanup.
    /// </summary>
    public void Clear() => Clear(null);

    /// <summary>
    /// Discards every queued item, passing each one to <paramref name="onItem"/> (e.g. to release
    /// its memory) instead of the drop callback. Callback failures are logged without interrupting cleanup.
    /// </summary>
    public void Clear(Action<T>? onItem)
    {
        while (_channel.Reader.TryRead(out var item))
        {
            DropItem(item, onItem);
        }
    }

    private void DropItem(T item) => DropItem(item, null);

    private void DropItem(T item, Action<T>? onItem)
    {
        try
        {
            (onItem ?? _onDropped)?.Invoke(item);
        }
        catch (Exception ex)
        {
            // A failing custom owner must not prevent other releases or shutdown cancellation.
            try { CanKitLogger.LogWarning("AsyncFramePipe drop callback failed.", ex); }
            catch { /* A custom logger must not interrupt cleanup either. */ }
        }
    }

    public async Task<IReadOnlyList<T>> ReceiveBatchAsync(
        int count, int timeoutMs, CancellationToken cancellationToken)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        var list = new List<T>((int)Math.Max(1, Math.Min(count, 256)));

        if (timeoutMs == 0)
        {
            while ((count == 0 || list.Count < count) && _channel.Reader.TryRead(out var item))
                list.Add(item);
            // Do not wait, but report a terminal failure once buffered frames are gone.
            var completion = _channel.Reader.Completion;
            if (list.Count == 0 && completion.IsCompleted)
                await completion.ConfigureAwait(false);
            return list;
        }

        CancellationToken token = cancellationToken;
        CancellationTokenSource? linkedCts = null;
        try
        {
            if (timeoutMs > 0)
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                linkedCts.CancelAfter(timeoutMs);
                token = linkedCts.Token;
            }

            while (count == 0 || list.Count < count)
            {
                var faultSnap = _exceptionPulse;
                var waitTask = _channel.Reader.WaitToReadAsync(token).AsTask();
                var completed = await Task.WhenAny(waitTask, faultSnap.Task).ConfigureAwait(false);
                if (completed == faultSnap.Task && Volatile.Read(ref _completionStarted) == 0)
                {
                    var ex = await faultSnap.Task.ConfigureAwait(false);
                    throw ex ?? new InvalidOperationException("Exception signalled.");
                }

                bool canRead;
                try
                {
                    canRead = await waitTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return list;
                }
                catch (Exception) when (list.Count > 0 && Volatile.Read(ref _completionStarted) != 0)
                {
                    // Transfer ownership of frames already collected. The next read observes
                    // the terminal error rather than losing this partial batch.
                    return list;
                }

                if (!canRead) break;
                // Waiting for availability does not take a frame. A fault pulse can win
                // without leaving behind a reader that consumes the next publication.
                if (_channel.Reader.TryRead(out var item))
                    list.Add(item);
            }
        }
        catch
        {
            foreach (var item in list) DropItem(item);
            throw;
        }
        finally
        {
            linkedCts?.Dispose();
        }

        return list;
    }

    public async IAsyncEnumerable<T> ReadAllAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            var faultSnap = _exceptionPulse;
            var waitTask = _channel.Reader.WaitToReadAsync(cancellationToken).AsTask();

            var completed = await Task.WhenAny(waitTask, faultSnap.Task).ConfigureAwait(false);
            if (completed == faultSnap.Task && Volatile.Read(ref _completionStarted) == 0)
            {
                var ex = await faultSnap.Task.ConfigureAwait(false);
                throw ex ?? new InvalidOperationException("Fault signalled.");
            }

            if (!await waitTask.ConfigureAwait(false))
                break;

            while (_channel.Reader.TryRead(out var item))
                yield return item;
        }

        try
        {
            await _channel.Reader.Completion.ConfigureAwait(false);
        }
        catch (ChannelClosedException cce)
        {
            if (cce.InnerException is not null) throw cce.InnerException;
            throw;
        }
    }


    public void ExceptionOccured(Exception ex)
    {
        // Once completing, let the channel deliver its persistent result to readers.
        if (Volatile.Read(ref _completionStarted) != 0) return;
        var old = Interlocked.Exchange(
            ref _exceptionPulse,
            new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously));
        _ = old.TrySetResult(ex);
    }
}

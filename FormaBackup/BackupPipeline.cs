using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace FormaBackup.Backup;

/// <summary>Bounded, cancellation-aware enumeration/download coordination.</summary>
internal static class BackupPipeline
{
    internal static async Task RunAsync<T>(
        IEnumerable<T> items,
        Func<T, CancellationToken, Task> enumerate,
        Func<T, CancellationToken, Task> consume,
        int concurrency = 3)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(enumerate);
        ArgumentNullException.ThrowIfNull(consume);
        if (concurrency < 1) throw new ArgumentOutOfRangeException(nameof(concurrency));
        // Enumerating an arbitrary source can throw. Do it before starting any
        // tasks so no producer can outlive the semaphore/cancellation scope.
        var pending = items.ToArray();

        using var cancellation = new CancellationTokenSource();
        using var semaphore = new SemaphoreSlim(concurrency, concurrency);
        var channel = Channel.CreateBounded<T>(new BoundedChannelOptions(concurrency)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        async Task ProduceOne(T item)
        {
            await semaphore.WaitAsync(cancellation.Token);
            try
            {
                await enumerate(item, cancellation.Token);
                await channel.Writer.WriteAsync(item, cancellation.Token);
            }
            catch
            {
                cancellation.Cancel();
                throw;
            }
            finally { semaphore.Release(); }
        }

        async Task Produce()
        {
            Exception? failure = null;
            try { await Task.WhenAll(pending.Select(ProduceOne)); }
            catch (Exception exception)
            {
                failure = exception;
                cancellation.Cancel();
                throw;
            }
            finally { channel.Writer.TryComplete(failure); }
        }

        async Task Consume()
        {
            try
            {
                await foreach (var item in channel.Reader.ReadAllAsync(cancellation.Token))
                    await consume(item, cancellation.Token);
            }
            catch
            {
                cancellation.Cancel();
                throw;
            }
        }

        var producer = Produce();
        var consumer = Consume();
        try { await Task.WhenAll(producer, consumer); }
        catch
        {
            // Cancellation of the peer task must not hide the original failure.
            var failure = new[] { consumer, producer }
                .Where(task => task.IsFaulted)
                .SelectMany(task => task.Exception!.Flatten().InnerExceptions)
                .FirstOrDefault(exception => exception is not OperationCanceledException);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }
    }
}

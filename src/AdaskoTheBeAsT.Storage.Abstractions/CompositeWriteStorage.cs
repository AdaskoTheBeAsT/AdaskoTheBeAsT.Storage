using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Writes objects across multiple named <see cref="IWriteStorage"/> targets sequentially or in parallel,
/// reporting both per-store progress and aggregated average progress across all targets.
/// </summary>
public sealed class CompositeWriteStorage : IWriteStorage
{
    private readonly WriteStorageTarget[] _targets;
    private readonly Dictionary<string, IWriteStorage> _targetsByName;
    private readonly int _primaryIndex;
    private readonly StorageExecutionMode _executionMode;
    private readonly StorageWritePolicy _writePolicy;
    private readonly int _requiredSuccessCount;
    private readonly TimeSpan _rollbackTimeout;
    private readonly Action<StorageTargetWriteFailure>? _onTargetFailure;

    public CompositeWriteStorage(
        IEnumerable<WriteStorageTarget> targets,
        CompositeWriteStorageOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var list = targets as WriteStorageTarget[] ?? [.. targets];
        (_targetsByName, _primaryIndex) = ValidateTargets(list);

        var effectiveOptions = options ?? new CompositeWriteStorageOptions();
        _requiredSuccessCount = ValidateOptions(effectiveOptions, list.Length);

        StoreName = effectiveOptions.StoreName;
        _targets = list;
        _executionMode = effectiveOptions.ExecutionMode;
        _writePolicy = effectiveOptions.WritePolicy;
        _rollbackTimeout = effectiveOptions.RollbackTimeout;
        _onTargetFailure = effectiveOptions.OnTargetFailure;
    }

    public string StoreName { get; }

    public string ProviderName => "Composite";

    public IReadOnlyList<WriteStorageTarget> Targets => _targets;

    public string PrimaryTargetName => _targets[_primaryIndex].Name;

    public StorageExecutionMode ExecutionMode => _executionMode;

    public StorageWritePolicy WritePolicy => _writePolicy;

    public int RequiredSuccessCount => _requiredSuccessCount;

    public Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        CancellationToken cancellationToken = default) =>
        WriteCoreAsync(request, source, progress: null, cancellationToken);

    public Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long> progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return WriteCoreAsync(request, source, progress, cancellationToken);
    }

    public Task<StorageWriteReceipt> WriteAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? aggregatedProgress,
        IProgress<StorageTargetProgressUpdate>? targetProgress,
        CancellationToken cancellationToken = default)
    {
        var combined = (aggregatedProgress, targetProgress) switch
        {
            (null, null) => null,
            (not null, null) => aggregatedProgress,
            _ => new DualProgressAdapter(aggregatedProgress, targetProgress),
        };
        return WriteCoreAsync(request, source, combined, cancellationToken);
    }

    public Task DeleteAsync(
        StorageWriteReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        cancellationToken.ThrowIfCancellationRequested();

        var work = CollectDeleteWork(receipt);
        if (work.Count == 0)
        {
            return Task.CompletedTask;
        }

        return _executionMode == StorageExecutionMode.Parallel && work.Count > 1
            ? DeleteParallelAsync(work, cancellationToken)
            : DeleteSequentialAsync(work, cancellationToken);
    }

    private static (Dictionary<string, IWriteStorage> ByName, int PrimaryIndex) ValidateTargets(
        WriteStorageTarget[] list)
    {
        if (list.Length == 0)
        {
            throw new ArgumentException("Configure at least one storage target.", nameof(list));
        }

        var byName = new Dictionary<string, IWriteStorage>(list.Length, StringComparer.Ordinal);
        var primaryIndex = -1;
        for (var i = 0; i < list.Length; i++)
        {
            var entry = list[i]
                        ?? throw new ArgumentException(
                            "Configured storage targets cannot contain null entries.",
                            nameof(list));
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Name);
            ArgumentNullException.ThrowIfNull(entry.Storage);
            if (!byName.TryAdd(entry.Name, entry.Storage))
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"Duplicate storage target name '{entry.Name}'."),
                    nameof(list));
            }

            if (entry.IsPrimary)
            {
                if (primaryIndex >= 0)
                {
                    throw new ArgumentException("At most one storage target can be marked as primary.", nameof(list));
                }

                primaryIndex = i;
            }
        }

        return (byName, primaryIndex >= 0 ? primaryIndex : 0);
    }

    private static int ValidateOptions(
        CompositeWriteStorageOptions options,
        int targetCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        if (!Enum.IsDefined(options.ExecutionMode))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unsupported execution mode.");
        }

        if (!Enum.IsDefined(options.WritePolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unsupported write policy.");
        }

        if (options.RollbackTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RollbackTimeout must be positive.");
        }

        if (options.WritePolicy == StorageWritePolicy.Quorum)
        {
            var requiredCount = options.MinimumSucceededTargets ?? ((targetCount / 2) + 1);
            if (requiredCount < 1
                || requiredCount > targetCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"MinimumSucceededTargets must be between 1 and {targetCount} for Quorum write policy."));
            }

            return requiredCount;
        }

        if (options.MinimumSucceededTargets.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MinimumSucceededTargets.Value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(options.MinimumSucceededTargets.Value, targetCount);
        }

        return options.WritePolicy == StorageWritePolicy.AllMustSucceed ? targetCount : 1;
    }

    private static async Task DeleteParallelAsync(
        List<(string Name, IWriteStorage Storage, StorageWriteReceipt TargetReceipt)> work,
        CancellationToken cancellationToken)
    {
        var tasks = new Task<Exception?>[work.Count];
        for (var i = 0; i < work.Count; i++)
        {
            var entry = work[i];
            tasks[i] = Task.Run(
                async () =>
                {
                    try
                    {
                        await entry.Storage.DeleteAsync(entry.TargetReceipt, cancellationToken).ConfigureAwait(false);
                        return null;
                    }
                    catch (Exception ex)
                    {
                        return (Exception)new IOException(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"Could not delete object '{entry.TargetReceipt.Id}' from storage target '{entry.Name}'."),
                            ex);
                    }
                },
                CancellationToken.None);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var errors = results.OfType<Exception>().ToList();

        if (errors.Count > 0)
        {
            throw new AggregateException("Could not delete object from one or more storage targets.", errors);
        }
    }

    private static async Task DeleteSequentialAsync(
        List<(string Name, IWriteStorage Storage, StorageWriteReceipt TargetReceipt)> work,
        CancellationToken cancellationToken)
    {
        List<Exception>? failures = null;
        for (var i = work.Count - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = work[i];
            try
            {
                await entry.Storage.DeleteAsync(entry.TargetReceipt, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(
                    new IOException(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Could not delete object '{entry.TargetReceipt.Id}' from storage target '{entry.Name}'."),
                        ex));
            }
        }

        if (failures is not null)
        {
            throw new AggregateException("Could not delete object from one or more storage targets.", failures);
        }
    }

    private List<(string Name, IWriteStorage Storage, StorageWriteReceipt TargetReceipt)> CollectDeleteWork(
        StorageWriteReceipt receipt)
    {
        var work = new List<(string Name, IWriteStorage Storage, StorageWriteReceipt TargetReceipt)>(_targets.Length);
        if (receipt.Targets is { Count: > 0 } targetReceipts)
        {
            foreach (var item in targetReceipts)
            {
                if (item.Succeeded
                    && item.Receipt is not null
                    && _targetsByName.TryGetValue(item.TargetName, out var storage))
                {
                    work.Add((item.TargetName, storage, item.Receipt));
                }
            }
        }
        else
        {
            foreach (var target in _targets)
            {
                work.Add((target.Name, target.Storage, receipt));
            }
        }

        return work;
    }

    private Task<StorageWriteReceipt> WriteCoreAsync(
        StorageWriteRequest request,
        Stream source,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();

        if (_targets.Length > 1
            && !source.CanSeek)
        {
            throw new ArgumentException(
                "Composite write storage requires a seekable source stream when storing to multiple targets.",
                nameof(source));
        }

        var aggregator = progress is null ? null : new CompositeProgressAggregator(_targets, request.Length, progress);

        if (_targets.Length == 1)
        {
            return WriteSingleTargetAsync(request, source, aggregator, cancellationToken);
        }

        return _executionMode == StorageExecutionMode.Parallel
            ? WriteParallelAsync(request, source, aggregator, cancellationToken)
            : WriteSequentialAsync(request, source, aggregator, cancellationToken);
    }

    private async Task<StorageWriteReceipt> WriteSingleTargetAsync(
        StorageWriteRequest request,
        Stream source,
        CompositeProgressAggregator? aggregator,
        CancellationToken cancellationToken)
    {
        var target = _targets[0];
        var targetProgress = aggregator?.StartTarget(0);
        try
        {
            var receipt = targetProgress is null
                ? await target.Storage.WriteAsync(request, source, cancellationToken).ConfigureAwait(false)
                : await target.Storage.WriteAsync(request, source, targetProgress, cancellationToken)
                    .ConfigureAwait(false);
            aggregator?.CompleteTarget(0);
            return receipt with
            {
                Targets = [new StorageTargetWriteReceipt(target.Name, Succeeded: true, Receipt: receipt)],
            };
        }
        catch (Exception ex)
        {
            aggregator?.FailTarget(0, ex);
            throw;
        }
    }

    private async Task<StorageWriteReceipt> WriteSequentialAsync(
        StorageWriteRequest request,
        Stream source,
        CompositeProgressAggregator? aggregator,
        CancellationToken cancellationToken)
    {
        var origin = source.Position;
        var outcomes = new TargetOutcome[_targets.Length];
        var order = BuildSequentialOrder();
        var succeededCount = 0;

        try
        {
            for (var step = 0; step < order.Length; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                source.Position = origin;
                var shouldStop = await ExecuteSequentialStepAsync(
                        order[step],
                        order.Length - step - 1,
                        request,
                        source,
                        aggregator,
                        outcomes,
                        succeededCount,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (outcomes[order[step]].Succeeded)
                {
                    succeededCount++;
                }

                if (shouldStop)
                {
                    break;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsurePolicyMet(outcomes, succeededCount);
        }
        catch (Exception original)
        {
            await RollbackConfirmedAsync(outcomes, original).ConfigureAwait(false);
            throw;
        }
        finally
        {
            source.Position = origin;
        }

        NotifyNonFatalFailures(request, outcomes);
        return BuildCompositeReceipt(outcomes);
    }

    private async Task<bool> ExecuteSequentialStepAsync(
        int index,
        int remainingTargets,
        StorageWriteRequest request,
        Stream source,
        CompositeProgressAggregator? aggregator,
        TargetOutcome[] outcomes,
        int currentSucceededCount,
        CancellationToken cancellationToken)
    {
        var target = _targets[index];
        var targetProgress = aggregator?.StartTarget(index);
        try
        {
            var receipt = targetProgress is null
                ? await target.Storage.WriteAsync(request, source, cancellationToken).ConfigureAwait(false)
                : await target.Storage.WriteAsync(request, source, targetProgress, cancellationToken)
                    .ConfigureAwait(false);
            outcomes[index] = TargetOutcome.Success(receipt);
            aggregator?.CompleteTarget(index);
            return false;
        }
        catch (Exception ex)
        {
            outcomes[index] = TargetOutcome.Failure(ex);
            aggregator?.FailTarget(index, ex);

            if (cancellationToken.IsCancellationRequested
                || _writePolicy == StorageWritePolicy.AllMustSucceed
                || (_writePolicy == StorageWritePolicy.PrimaryRequired && index == _primaryIndex))
            {
                throw;
            }

            return _writePolicy == StorageWritePolicy.Quorum
                   && currentSucceededCount + remainingTargets < _requiredSuccessCount;
        }
    }

    private async Task<StorageWriteReceipt> WriteParallelAsync(
        StorageWriteRequest request,
        Stream source,
        CompositeProgressAggregator? aggregator,
        CancellationToken cancellationToken)
    {
        var outcomes = new TargetOutcome[_targets.Length];
        var failedCounter = new FailureCounter();

        using (var views = ConcurrentStreamViews.Create(source, _targets.Length))
        using (var siblingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var tasks = new Task[_targets.Length];
            for (var i = 0; i < _targets.Length; i++)
            {
                var index = i;
                var view = views.Views[index];
                tasks[index] = Task.Run(
                    async () => await ExecuteParallelTargetAsync(
                            index,
                            request,
                            view,
                            aggregator,
                            outcomes,
                            failedCounter,
                            siblingCts)
                        .ConfigureAwait(false),
                    CancellationToken.None);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        var succeededCount = 0;
        foreach (var outcome in outcomes)
        {
            if (outcome.Succeeded)
            {
                succeededCount++;
            }
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsurePolicyMet(outcomes, succeededCount);
        }
        catch (Exception original)
        {
            await RollbackConfirmedAsync(outcomes, original).ConfigureAwait(false);
            throw;
        }

        NotifyNonFatalFailures(request, outcomes);
        return BuildCompositeReceipt(outcomes);
    }

    private async Task ExecuteParallelTargetAsync(
        int index,
        StorageWriteRequest request,
        Stream view,
        CompositeProgressAggregator? aggregator,
        TargetOutcome[] outcomes,
        FailureCounter failedCounter,
        CancellationTokenSource siblingCts)
    {
        var target = _targets[index];
        var targetProgress = aggregator?.StartTarget(index);
        try
        {
            var receipt = targetProgress is null
                ? await target.Storage.WriteAsync(request, view, siblingCts.Token).ConfigureAwait(false)
                : await target.Storage.WriteAsync(request, view, targetProgress, siblingCts.Token)
                    .ConfigureAwait(false);
            outcomes[index] = TargetOutcome.Success(receipt);
            aggregator?.CompleteTarget(index);
        }
        catch (Exception ex)
        {
            outcomes[index] = TargetOutcome.Failure(ex);
            aggregator?.FailTarget(index, ex);
            var totalFailed = failedCounter.Increment();

            var shouldCancelSiblings = _writePolicy switch
            {
                StorageWritePolicy.AllMustSucceed => true,
                StorageWritePolicy.PrimaryRequired => index == _primaryIndex,
                StorageWritePolicy.Quorum => _targets.Length - totalFailed < _requiredSuccessCount,
                _ => true,
            };

            if (shouldCancelSiblings)
            {
                await siblingCts.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    private int[] BuildSequentialOrder()
    {
        var order = new int[_targets.Length];
        if (_writePolicy == StorageWritePolicy.PrimaryRequired
            && _primaryIndex != 0)
        {
            order[0] = _primaryIndex;
            var pos = 1;
            for (var i = 0; i < _targets.Length; i++)
            {
                if (i != _primaryIndex)
                {
                    order[pos++] = i;
                }
            }

            return order;
        }

        for (var i = 0; i < _targets.Length; i++)
        {
            order[i] = i;
        }

        return order;
    }

    private void EnsurePolicyMet(
        TargetOutcome[] outcomes,
        int succeededCount)
    {
        var policyMet = _writePolicy switch
        {
            StorageWritePolicy.AllMustSucceed => succeededCount == _targets.Length,
            StorageWritePolicy.PrimaryRequired => outcomes[_primaryIndex].Succeeded,
            StorageWritePolicy.Quorum => succeededCount >= _requiredSuccessCount,
            _ => false,
        };

        if (policyMet)
        {
            return;
        }

        if (_writePolicy == StorageWritePolicy.PrimaryRequired
            && outcomes[_primaryIndex].Exception is { } primaryError)
        {
            throw primaryError;
        }

        var errors = new List<Exception>();
        foreach (var outcome in outcomes)
        {
            if (outcome.Exception is { } ex)
            {
                errors.Add(ex);
            }
        }

        if (errors.Count == 1)
        {
            throw errors[0];
        }

        throw new AggregateException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Composite write policy '{_writePolicy}' was not satisfied ({succeededCount} of {_targets.Length} targets succeeded)."),
            errors);
    }

    private async Task RollbackConfirmedAsync(
        TargetOutcome[] outcomes,
        Exception original)
    {
        List<Exception>? rollbackErrors = null;
        for (var i = outcomes.Length - 1; i >= 0; i--)
        {
            if (!outcomes[i].Succeeded
                || outcomes[i].Receipt is not { } receipt)
            {
                continue;
            }

            try
            {
                using var timeout = new CancellationTokenSource(_rollbackTimeout);
                await _targets[i].Storage.DeleteAsync(receipt, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                (rollbackErrors ??= [original]).Add(
                    new IOException(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"Could not roll back confirmed write '{receipt.Id}' on storage target '{_targets[i].Name}'."),
                        error));
            }
        }

        if (rollbackErrors is not null)
        {
            throw new AggregateException("Composite write failed and rollback requires attention.", rollbackErrors);
        }
    }

    private void NotifyNonFatalFailures(
        StorageWriteRequest request,
        TargetOutcome[] outcomes)
    {
        if (_onTargetFailure is null)
        {
            return;
        }

        for (var i = 0; i < outcomes.Length; i++)
        {
            if (!outcomes[i].Succeeded
                && outcomes[i].Exception is { } ex)
            {
                try
                {
                    _onTargetFailure(new StorageTargetWriteFailure(_targets[i].Name, request, ex));
                }
#pragma warning disable CC0004, RCS1075 // Telemetry callbacks must never fail an already committed write.
                catch (Exception)
                {
                    _ = 0;
                }
#pragma warning restore CC0004, RCS1075
            }
        }
    }

    private StorageWriteReceipt BuildCompositeReceipt(TargetOutcome[] outcomes)
    {
        var targetReceipts = new StorageTargetWriteReceipt[_targets.Length];
        var representative = outcomes[_primaryIndex].Succeeded ? outcomes[_primaryIndex].Receipt : null;

        for (var i = 0; i < _targets.Length; i++)
        {
            var outcome = outcomes[i];
            if (outcome.Succeeded
                && outcome.Receipt is not null)
            {
                representative ??= outcome.Receipt;
                targetReceipts[i] = new StorageTargetWriteReceipt(
                    _targets[i].Name,
                    Succeeded: true,
                    Receipt: outcome.Receipt);
            }
            else
            {
                targetReceipts[i] = new StorageTargetWriteReceipt(
                    _targets[i].Name,
                    Succeeded: false,
                    Receipt: null,
                    Error: outcome.Exception?.Message ?? "Target did not complete.");
            }
        }

        var effective = representative
                        ?? throw new InvalidOperationException(
                            "Composite write completed without any confirmed target receipt.");

        return new StorageWriteReceipt(effective.Id, effective.Version)
        {
            Targets = targetReceipts,
        };
    }

    private readonly record struct TargetOutcome(
        bool Succeeded,
        StorageWriteReceipt? Receipt,
        Exception? Exception)
    {
        public static TargetOutcome Success(StorageWriteReceipt receipt) =>
            new(Succeeded: true, Receipt: receipt, Exception: null);

        public static TargetOutcome Failure(Exception exception) =>
            new(Succeeded: false, Receipt: null, Exception: exception);
    }

    private sealed class FailureCounter
    {
        private int _count;

        public int Increment() => Interlocked.Increment(ref _count);
    }

    private sealed class DualProgressAdapter(
        IProgress<long>? aggregated,
        IProgress<StorageTargetProgressUpdate>? perTarget)
        : IStorageTargetProgress
    {
        public void Report(long value) => aggregated?.Report(value);

        public void ReportTarget(StorageTargetProgressUpdate update) => perTarget?.Report(update);
    }

    private sealed class CompositeProgressAggregator
    {
        private readonly WriteStorageTarget[] _targets;
        private readonly long _totalBytes;
        private readonly IProgress<long> _aggregated;
        private readonly IStorageTargetProgress? _targetSink;
        private readonly long[] _perTargetBytes;
        private readonly Lock _gate = new();
        private long _lastReportedAverage = -1;

        public CompositeProgressAggregator(
            WriteStorageTarget[] targets,
            long totalBytes,
            IProgress<long> progress)
        {
            _targets = targets;
            _totalBytes = totalBytes;
            _aggregated = progress;
            _targetSink = progress as IStorageTargetProgress;
            _perTargetBytes = new long[targets.Length];
        }

        public IProgress<long> StartTarget(int index)
        {
            long average;
            lock (_gate)
            {
                average = ComputeAverageLocked();
            }

            _targetSink?.ReportTarget(
                new StorageTargetProgressUpdate(
                    _targets[index].Name,
                    StorageTargetStatus.InProgress,
                    Bytes: 0,
                    TotalBytes: _totalBytes,
                    AggregatedAverageBytes: average));

            return new TargetProgressReporter(this, index);
        }

        public void ReportTargetBytes(
            int index,
            long bytes)
        {
            long clamped;
            long average;
            bool reportAggregate;

            lock (_gate)
            {
                clamped = Math.Clamp(bytes, 0, _totalBytes);
                if (clamped <= _perTargetBytes[index])
                {
                    return;
                }

                _perTargetBytes[index] = clamped;
                average = ComputeAverageLocked();
                reportAggregate = average > _lastReportedAverage;
                if (reportAggregate)
                {
                    _lastReportedAverage = average;
                }
            }

            if (reportAggregate)
            {
                _aggregated.Report(average);
            }

            _targetSink?.ReportTarget(
                new StorageTargetProgressUpdate(
                    _targets[index].Name,
                    StorageTargetStatus.InProgress,
                    Bytes: clamped,
                    TotalBytes: _totalBytes,
                    AggregatedAverageBytes: average));
        }

        public void CompleteTarget(int index)
        {
            long average;
            bool reportAggregate;

            lock (_gate)
            {
                _perTargetBytes[index] = _totalBytes;
                average = ComputeAverageLocked();
                reportAggregate = average > _lastReportedAverage;
                if (reportAggregate)
                {
                    _lastReportedAverage = average;
                }
            }

            if (reportAggregate)
            {
                _aggregated.Report(average);
            }

            _targetSink?.ReportTarget(
                new StorageTargetProgressUpdate(
                    _targets[index].Name,
                    StorageTargetStatus.Completed,
                    Bytes: _totalBytes,
                    TotalBytes: _totalBytes,
                    AggregatedAverageBytes: average));
        }

        public void FailTarget(
            int index,
            Exception exception)
        {
            long current;
            long average;

            lock (_gate)
            {
                current = _perTargetBytes[index];
                average = ComputeAverageLocked();
            }

            _targetSink?.ReportTarget(
                new StorageTargetProgressUpdate(
                    _targets[index].Name,
                    StorageTargetStatus.Failed,
                    Bytes: current,
                    TotalBytes: _totalBytes,
                    AggregatedAverageBytes: average,
                    Error: exception.Message));
        }

        private long ComputeAverageLocked()
        {
            Int128 sum = 0;
            foreach (var bytes in _perTargetBytes)
            {
                sum += bytes;
            }

            return (long)(sum / _perTargetBytes.Length);
        }

        private sealed class TargetProgressReporter(
            CompositeProgressAggregator owner,
            int index) : IProgress<long>
        {
            public void Report(long value) => owner.ReportTargetBytes(index, value);
        }
    }
}

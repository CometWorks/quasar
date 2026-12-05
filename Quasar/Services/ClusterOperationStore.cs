using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Magnetar.Protocol.Runtime;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace Quasar.Services;

public sealed class ClusterOperationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<(string Cluster, string Kind, string Key), SemaphoreSlim> _localExecutionGates = new();
    // Every record stays in memory for its retention, so a large result stays in its file only (SE-2229):
    // a backup's result holds the whole cluster definition, megabytes of it, once an hour.
    private readonly ConcurrentDictionary<string, ClusterOperation> _operations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _resultsOnDisk = new(StringComparer.Ordinal);
    internal const int InlineResultBytes = 64 * 1024;
    private readonly ILogger<ClusterOperationStore>? _logger;
    private volatile bool _ready = true;

    public ClusterOperationStore(ILogger<ClusterOperationStore> logger)
        : this(Path.Combine(MagnetarPaths.GetQuasarDirectory(), "Operations", "Clusters"), logger)
    {
    }

    public ClusterOperationStore(string directory, ILogger<ClusterOperationStore>? logger = null)
    {
        _directory = directory;
        _logger = logger;
        try
        {
            Directory.CreateDirectory(_directory);
            foreach (string path in Directory.EnumerateFiles(_directory, "*.json"))
                Load(path);
            // A local operation runs inside this process, so none can still be running at startup.
            // Pending Gateway mutations are different: they resume with their persisted identity.
            foreach (var orphan in _operations.Values.Where(o => o.State == ClusterOperationState.Running && o.GatewayRequest is null).ToArray())
            {
                var failed = orphan with { State = ClusterOperationState.Failed, UpdatedAt = DateTimeOffset.UtcNow,
                    Error = new("interrupted_by_restart", "Quasar stopped before this operation completed. Check the cluster state and submit it again with a new Idempotency-Key.") };
                File.WriteAllText(Path.Combine(_directory, failed.OperationId + ".json"), JsonSerializer.Serialize(failed, JsonOptions));
                Remember(failed);
                _logger?.LogWarning("Cluster operation {OperationId} ({Kind}) of {Cluster} was interrupted by a restart and is now Failed.",
                    failed.OperationId, failed.Kind, failed.Cluster);
            }
            PruneRecords();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger?.LogError(exception, "Cluster operation store {Directory} is unavailable.", _directory);
            _ready = false;
        }
    }

    // Every record is loaded at startup and some hold whole cluster definitions (SE-217). The newest of a
    // kind stays for each cluster: AttemptKey keeps a failed attempt terminal for its lifecycle, however old.
    private void PruneRecords()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - RecordRetention;
        try
        {
            foreach (var old in _operations.Values.GroupBy(o => (Cluster: o.Cluster.ToLowerInvariant(), o.Kind))
                .SelectMany(kind => kind.OrderByDescending(o => o.UpdatedAt).Skip(1))
                .Where(o => o.State != ClusterOperationState.Running && o.UpdatedAt < cutoff).ToArray())
            {
                File.Delete(Path.Combine(_directory, old.OperationId + ".json"));
                _operations.TryRemove(old.OperationId, out _);
            }
            foreach (string corrupt in Directory.EnumerateFiles(_directory, "*.json.corrupt"))
                if (File.GetLastWriteTimeUtc(corrupt) < cutoff.UtcDateTime) File.Delete(corrupt);
        }
        // Old records only cost space; they must not disable cluster management.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(exception, "Old cluster operation records in {Directory} were not removed.", _directory);
        }
    }

    internal static readonly TimeSpan RecordRetention = TimeSpan.FromDays(30);
    internal const string CancelledCode = "operation_cancelled";

    // One unreadable record (for example a zero-length file after power loss) must not
    // disable cluster management; it is set aside and named in the log instead.
    private void Load(string path)
    {
        try
        {
            ClusterOperation? operation = JsonSerializer.Deserialize<ClusterOperation>(File.ReadAllBytes(path), JsonOptions);
            if (operation == null || string.IsNullOrEmpty(operation.OperationId))
                throw new InvalidDataException("The record has no operation ID.");
            Remember(operation);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            string quarantine = path + ".corrupt";
            try
            {
                File.Move(path, quarantine, overwrite: true);
                _logger?.LogError(exception, "Invalid cluster operation record {Path} was moved to {Quarantine} and ignored.", path, quarantine);
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                _logger?.LogError(exception, "Invalid cluster operation record {Path} was ignored and could not be moved aside: {Reason}", path, moveError.Message);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger?.LogError(exception, "Cluster operation record {Path} could not be read and was ignored.", path);
        }
    }

    public bool IsReady => (_ready || Recover()) && Directory.Exists(_directory);

    // A transient write failure (disk full, read-only remount) must not need a restart to clear.
    private bool Recover()
    {
        string probe = Path.Combine(_directory, ".probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            _logger?.LogInformation("Cluster operation store {Directory} is writable again.", _directory);
            return _ready = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public ClusterOperation? Get(string operationId) =>
        _operations.GetValueOrDefault(operationId) is { } operation ? WithResult(operation) : null;

    private void Remember(ClusterOperation operation)
    {
        if (operation.Result is { } result && JsonMarshal.GetRawUtf8Value(result).Length > InlineResultBytes)
        {
            _resultsOnDisk[operation.OperationId] = 0;
            operation = operation with { Result = null };
        }
        else _resultsOnDisk.TryRemove(operation.OperationId, out _);
        _operations[operation.OperationId] = operation;
    }

    /// <summary>The record with its result. Records that Find, List and GetRecent return lack a large result.</summary>
    internal ClusterOperation WithResult(ClusterOperation operation)
    {
        if (operation.Result is not null || !_resultsOnDisk.ContainsKey(operation.OperationId)) return operation;
        string path = Path.Combine(_directory, operation.OperationId + ".json");
        try
        {
            return operation with { Result = JsonSerializer.Deserialize<ClusterOperation>(File.ReadAllBytes(path), JsonOptions)?.Result };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger?.LogError(exception, "The result of cluster operation {OperationId} could not be read from {Path}.", operation.OperationId, path);
            return operation;
        }
    }

    public event Action? Changed;

    public IReadOnlyList<ClusterOperation> GetRecent(IEnumerable<string> clusters, int count)
    {
        var included = clusters.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _operations.Values.Where(operation => included.Contains(operation.Cluster))
            .OrderByDescending(operation => operation.UpdatedAt).Take(count).ToArray();
    }

    internal ClusterOperation? Find(string cluster, string kind, string idempotencyKey) => _operations.Values.FirstOrDefault(o =>
        o.Cluster.Equals(cluster, StringComparison.OrdinalIgnoreCase) && o.Kind == kind && o.IdempotencyKey == idempotencyKey);

    internal IEnumerable<ClusterOperation> List(string cluster, string kind) => _operations.Values
        .Where(o => o.Cluster.Equals(cluster, StringComparison.OrdinalIgnoreCase) && o.Kind == kind)
        .OrderByDescending(o => o.UpdatedAt).ToArray();

    internal bool HasPendingOperations(string cluster) => _operations.Values.Any(operation =>
        operation.Cluster.Equals(cluster, StringComparison.OrdinalIgnoreCase)
        && operation.State == ClusterOperationState.Running);

    // A purged cluster's records move out, so its ID starts over: no idempotent replay, no terminal failed attempt.
    internal async Task<int> ArchiveClusterAsync(string cluster, string archive, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            var records = _operations.Values.Where(o => o.Cluster.Equals(cluster, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (records.Any(o => o.State == ClusterOperationState.Running))
                throw new InvalidOperationException("Wait for pending cluster operations to finish before purging the cluster.");
            if (records.Length != 0) Directory.CreateDirectory(archive);
            foreach (var record in records)
            {
                string path = Path.Combine(_directory, record.OperationId + ".json");
                if (File.Exists(path)) File.Move(path, Path.Combine(archive, record.OperationId + ".json"));
                _operations.TryRemove(record.OperationId, out _);
            }
            if (records.Length != 0) Changed?.Invoke();
            return records.Length;
        }
        finally { _gate.Release(); }
    }

    internal bool HasPendingShutdown(string cluster) => _operations.Values.Any(operation =>
        operation.Cluster.Equals(cluster, StringComparison.OrdinalIgnoreCase)
        && operation.State == ClusterOperationState.Running
        && operation.Kind is "cluster.lifecycle.shutdown" or "cluster.shutdown");

    // Idempotency key for an automatic request that is retried when it fails. A Failed operation is
    // terminal for its key, so a fixed key would replay the first failure forever. The first attempt
    // uses baseKey itself; after a failure older than retryAfter the next attempt gets a new key.
    // retryCancelledAtOnce: an attempt cancelled by a Quasar stop gets a new key without waiting out retryAfter.
    internal string AttemptKey(string cluster, string kind, string baseKey, TimeSpan retryAfter, bool retryCancelledAtOnce = false)
    {
        var attempts = _operations.Values.Where(o => o.Cluster.Equals(cluster, StringComparison.OrdinalIgnoreCase) && o.Kind == kind
            && (o.IdempotencyKey == baseKey || o.IdempotencyKey.StartsWith(baseKey + ":", StringComparison.Ordinal)))
            .OrderBy(o => o.CreatedAt).ToArray();
        if (attempts.Length == 0) return baseKey;
        var latest = attempts[^1];
        if (retryCancelledAtOnce && latest.Error?.Code == CancelledCode) retryAfter = TimeSpan.Zero;
        return latest.State == ClusterOperationState.Failed && DateTimeOffset.UtcNow - latest.UpdatedAt >= retryAfter
            ? baseKey + ":" + (attempts.Length + 1) : latest.IdempotencyKey;
    }

    // The lifecycle owner calls this only after verifying clean Down AND the matching
    // fenced Host stop. A remote operation may remain Running if its final reply was lost.
    internal async Task CompleteShutdownAsync(Quasar.Models.ClusterDefinition cluster, CancellationToken token)
    {
        var proof = cluster.ShutdownProof;
        if (cluster.GoalState != Quasar.Models.DedicatedServerGoalState.Off
            || proof is null || proof.LifecycleId != cluster.GetLifecycleId())
            throw new InvalidOperationException("Shutdown completion requires matching clean-shutdown proof.");
        await _gate.WaitAsync(token);
        try
        {
            foreach (var operation in _operations.Values.Where(o =>
                o.Cluster.Equals(cluster.UniqueName, StringComparison.OrdinalIgnoreCase)
                && o.State == ClusterOperationState.Running
                && o.Kind is "cluster.lifecycle.shutdown" or "cluster.shutdown"
                && o.GatewayRequest?.GatewayUrl == cluster.GatewayUrl).ToArray())
                await SaveAsync(operation with { State = ClusterOperationState.Succeeded,
                    UpdatedAt = DateTimeOffset.UtcNow, Error = null,
                    Result = JsonSerializer.SerializeToElement(new { phase = "Down",
                        confirmation = "clean-shutdown-proof", proof }, JsonOptions) }, token);
        }
        finally { _gate.Release(); }
    }

    internal async Task FenceGatewayOperationsForRestoreAsync(string cluster, CancellationToken token, bool recovery = false)
    {
        await _gate.WaitAsync(token);
        try
        {
            foreach (var operation in _operations.Values.Where(o => o.Cluster == cluster
                && o.State == ClusterOperationState.Running && o.GatewayRequest is not null).ToArray())
                await SaveAsync(operation with { State = ClusterOperationState.Failed, UpdatedAt = DateTimeOffset.UtcNow,
                    Error = recovery ? new("superseded_by_recovery", "Explicit recovery fenced this earlier Gateway operation.")
                        : new("superseded_by_restore", "Explicit restore fenced this pre-restore Gateway operation.") }, token);
        }
        finally { _gate.Release(); }
    }

    public async Task<ClusterOperation> ExecuteAsync<TRequest, TResult>(string cluster, string kind,
        string idempotencyKey, string actor, TRequest request,
        Func<CancellationToken, Task<Admin.AdminEnvelope<TResult>>> execute,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new ClusterOperationConflictException(StatusCodes.Status400BadRequest, "idempotency_key_required",
                "Idempotency-Key is required and cannot exceed 128 characters.");
        if (!IsReady)
            throw new ClusterOperationStoreUnavailableException();
        string requestHash = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions))).ToLowerInvariant();
        string key = idempotencyKey.Trim();

        // Downloads can take minutes. Serialize retries of one local operation without
        // holding up Gateway administration or unrelated local operations.
        var executionGate = _localExecutionGates.GetOrAdd((cluster.ToUpperInvariant(), kind, key), _ => new(1, 1));
        await executionGate.WaitAsync(cancellationToken);
        try
        {
            ClusterOperation? existing = _operations.Values.FirstOrDefault(operation =>
                operation.Cluster.Equals(cluster, StringComparison.OrdinalIgnoreCase)
                && operation.Kind == kind && operation.IdempotencyKey == key);
            if (existing != null)
            {
                if (existing.RequestHash != requestHash)
                    throw new ClusterOperationConflictException(StatusCodes.Status409Conflict, "idempotency_key_conflict",
                        "Idempotency-Key is already bound to different request content.");
                if (existing.State != ClusterOperationState.Running)
                    return WithResult(existing);
            }
            else
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                existing = new ClusterOperation(Guid.NewGuid().ToString("N"), cluster, kind, key,
                    requestHash, actor, ClusterOperationState.Running, now, now, null, null);
                await PersistAsync(existing, cancellationToken);
                Remember(existing);
                Changed?.Invoke();
            }

            try
            {
                Admin.AdminEnvelope<TResult> result = await execute(cancellationToken);
                existing = existing with
                {
                    State = ClusterOperationState.Succeeded,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Result = JsonSerializer.SerializeToElement(result.Data, JsonOptions),
                };
            }
            catch (ClusterGatewayException exception)
            {
                existing = existing with
                {
                    State = ClusterOperationState.Failed,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Error = new ClusterOperationError(exception.Code, exception.Message),
                };
            }
            catch (ClusterHostException exception)
            {
                existing = existing with
                {
                    State = ClusterOperationState.Failed,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Error = new ClusterOperationError(exception.Code, exception.Message),
                };
            }
            catch (ClusterPackageException exception)
            {
                existing = existing with
                {
                    State = ClusterOperationState.Failed,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Error = new ClusterOperationError("cluster_package_failed", exception.Message),
                };
            }
            catch (ClusterOperationConflictException exception)
            {
                // A conflict from the mutation itself is terminal. Admission/key conflicts above
                // still return HTTP errors without creating a durable operation.
                existing = existing with
                {
                    State = ClusterOperationState.Failed,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Error = new ClusterOperationError(exception.Code, exception.Message),
                };
            }
            // Any other failure, a client disconnect included, must still close the record: a
            // record left Running blocks cluster deletion forever. The caller sees the exception.
            catch (Exception exception)
            {
                existing = existing with
                {
                    State = ClusterOperationState.Failed,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Error = exception is OperationCanceledException
                        ? new ClusterOperationError(CancelledCode, "The operation was cancelled before it completed.")
                        : new ClusterOperationError("operation_failed", exception.Message),
                };
                Remember(existing);
                await PersistAsync(existing, CancellationToken.None);
                Changed?.Invoke();
                throw;
            }
            Remember(existing);
            await PersistAsync(existing, CancellationToken.None);
            Changed?.Invoke();
            return existing;
        }
        finally
        {
            executionGate.Release();
        }
    }

    /// <summary>
    /// Runs a long local operation apart from the request that started it (SE-1988): it ends on its own, or when
    /// <paramref name="background"/> cancels at Quasar's stop, never because the client gave up waiting. Returns the
    /// record once it exists, Running while it runs; a replayed key returns its record as ExecuteAsync does.
    /// </summary>
    public async Task<ClusterOperation> StartAsync<TRequest, TResult>(string cluster, string kind,
        string idempotencyKey, string actor, TRequest request,
        Func<CancellationToken, Task<Admin.AdminEnvelope<TResult>>> execute, CancellationToken background)
    {
        // Off the request's thread: a restore verifies whole archives before its first await.
        var run = Task.Run(() => ExecuteAsync(cluster, kind, idempotencyKey, actor, request, execute, background));
        string hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions))).ToLowerInvariant();
        while (!run.IsCompleted)
        {
            if (Find(cluster, kind, idempotencyKey?.Trim() ?? "") is { State: ClusterOperationState.Running } running && running.RequestHash == hash)
            {
                // ExecuteAsync has recorded the outcome; the exception only says it failed.
                _ = run.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return running;
            }
            await Task.WhenAny(run, Task.Delay(20));
        }
        return await run;
    }

    public async Task<ClusterOperation> ExecuteGatewayAsync(Quasar.Models.ClusterDefinition cluster,
        string kind, string method, string route, object? request, string idempotencyKey, string actor,
        ClusterGatewayClient client, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new ClusterOperationConflictException(400, "idempotency_key_required", "Idempotency-Key is required (maximum 128 characters).");
        if (!IsReady) throw new ClusterOperationStoreUnavailableException();
        var pending = new GatewayOperationRequest(cluster.GatewayUrl, method, route,
            JsonSerializer.SerializeToElement(request, JsonOptions));
        string hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(pending, JsonOptions)));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var operation = _operations.Values.FirstOrDefault(o =>
                o.Cluster.Equals(cluster.UniqueName, StringComparison.OrdinalIgnoreCase)
                && o.Kind == kind && o.IdempotencyKey == idempotencyKey.Trim());
            if (operation is not null && operation.RequestHash != hash)
                throw new ClusterOperationConflictException(409, "idempotency_key_conflict", "The key is bound to different request content.");
            if (operation is null)
            {
                var now = DateTimeOffset.UtcNow;
                operation = new ClusterOperation(Guid.NewGuid().ToString("N"), cluster.UniqueName, kind,
                    idempotencyKey.Trim(), hash, actor, ClusterOperationState.Running, now, now, null, null,
                    GatewayRequest: pending);
                await SaveAsync(operation, cancellationToken);
            }
            return await ResumeGatewayAsync(operation, cluster, client, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task ReconcileGatewayAsync(ClusterCatalog catalog, ClusterGatewayClient client,
        CancellationToken cancellationToken)
    {
        if (!IsReady) return;
        foreach (var pending in _operations.Values.Where(o => o.State == ClusterOperationState.Running && o.GatewayRequest is not null))
        {
            if (catalog.GetCluster(pending.Cluster) is null) continue;
            await catalog.TryWithLifecycleAsync(pending.Cluster, async cluster =>
            {
                await _gate.WaitAsync(cancellationToken);
                try { await ResumeGatewayAsync(_operations[pending.OperationId], cluster, client, cancellationToken); }
                finally { _gate.Release(); }
            }, cancellationToken);
        }
    }

    // A mutation the Gateway never acknowledged is retried only this long. Delivering a shutdown,
    // Gateway restart or kick whenever connectivity returns, possibly hours later, surprises the operator.
    internal static readonly TimeSpan UndeliveredMutationLifetime = TimeSpan.FromMinutes(10);

    // Withdraws a mutation that has no Gateway operation yet. One the Gateway accepted cannot be
    // recalled from here; it keeps being observed until the Gateway reports its outcome.
    public async Task<ClusterOperation?> CancelGatewayAsync(string cluster, string operationId, string actor, CancellationToken token)
    {
        if (!IsReady) throw new ClusterOperationStoreUnavailableException();
        await _gate.WaitAsync(token);
        try
        {
            if (Get(operationId) is not { } operation || !operation.Cluster.Equals(cluster, StringComparison.OrdinalIgnoreCase)) return null;
            if (operation.State != ClusterOperationState.Running) return operation;
            if (operation.GatewayRequest is null)
                throw new ClusterOperationConflictException(409, "operation_not_cancellable", "Only a pending Gateway request can be cancelled.");
            if (operation.GatewayOperationId is not null)
                throw new ClusterOperationConflictException(409, "operation_already_accepted", "The Gateway already accepted this request; it can no longer be withdrawn.");
            return await SaveAsync(operation with { State = ClusterOperationState.Failed, UpdatedAt = DateTimeOffset.UtcNow,
                Error = new("cancelled", $"Cancelled by {actor} before the Gateway acknowledged it. If an earlier reply was lost, the Gateway may still have applied it.") }, token);
        }
        finally { _gate.Release(); }
    }

    private async Task<ClusterOperation> ResumeGatewayAsync(ClusterOperation operation,
        Quasar.Models.ClusterDefinition cluster, ClusterGatewayClient client, CancellationToken token)
    {
        if (operation.State != ClusterOperationState.Running) return operation;
        var request = operation.GatewayRequest!;
        if (operation.GatewayOperationId is null && DateTimeOffset.UtcNow - operation.CreatedAt > UndeliveredMutationLifetime)
            return await SaveAsync(operation with { State = ClusterOperationState.Failed, UpdatedAt = DateTimeOffset.UtcNow,
                Error = new("gateway_delivery_expired", $"The Gateway did not acknowledge this request within {UndeliveredMutationLifetime.TotalMinutes:0} minutes"
                    + $" ({operation.Error?.Message ?? "no reply"}); it is no longer retried. Check the cluster state and submit it again if it is still wanted.") }, token);
        if (!request.GatewayUrl.Equals(cluster.GatewayUrl, StringComparison.Ordinal))
            return await SaveAsync(operation with { Error = new("gateway_changed", "Restore the original Gateway URL to resume this operation.") }, token);
        try
        {
            if (operation.Kind is "cluster.set-player-promotion" or "cluster.clear-kick-cooldown")
                await client.GetStatusAsync(cluster, token);
            Admin.AdminOperation remote;
            // Role commands reconcile the same WA ledger GUID even when a Gateway restarted
            // with a Running record. CAS prevents a delayed command undoing a later decision.
            if (operation.GatewayOperationId is { } id && operation.Kind != "cluster.set-player-promotion")
                remote = (await client.GetOperationAsync(cluster, id, token)).Data;
            else
            {
                remote = (await client.MutateAsync(cluster, request.Route, new HttpMethod(request.Method),
                    request.Body, "quasar-" + operation.OperationId, token)).Data;
            }
            if (remote.IdempotencyKey != "quasar-" + operation.OperationId
                || (operation.GatewayOperationId is { } expectedId && remote.OperationId != expectedId))
                throw new ClusterGatewayException(System.Net.HttpStatusCode.BadGateway, "protocol_mismatch", "Gateway returned a different operation identity.");
            operation = operation with
            {
                GatewayOperationId = remote.OperationId,
                State = remote.State switch
                {
                    Admin.AdminOperationState.Succeeded => ClusterOperationState.Succeeded,
                    Admin.AdminOperationState.Failed when operation.Kind == "cluster.set-player-promotion" && remote.Error?.Code == "promotion_uncertain" => ClusterOperationState.Running,
                    Admin.AdminOperationState.Failed => ClusterOperationState.Failed,
                    _ => ClusterOperationState.Running,
                },
                Result = JsonSerializer.SerializeToElement(remote, JsonOptions),
                Error = remote.Error is null ? null : new(remote.Error.Code, remote.Error.Message),
                UpdatedAt = DateTimeOffset.UtcNow,
            };
        }
        catch (ClusterGatewayException error)
        {
            // A timeout or unavailable Gateway leaves the outcome unknown. Resume with the
            // same persisted key/ID; never turn a lost response into a second mutation.
            bool retry = (int)error.StatusCode >= 500 || (int)error.StatusCode is 408 or 429
                || (operation.GatewayOperationId is not null && (int)error.StatusCode is 401 or 403);
            var failure = new ClusterOperationError(error.Code, error.Message);
            // An unchanged retry outcome is not written again every two seconds.
            if (retry && operation.Error == failure) return operation;
            operation = operation with
            {
                State = retry ? ClusterOperationState.Running : ClusterOperationState.Failed,
                Error = failure, UpdatedAt = DateTimeOffset.UtcNow,
            };
        }
        return await SaveAsync(operation, token);
    }

    private async Task<ClusterOperation> SaveAsync(ClusterOperation operation, CancellationToken token)
    {
        await PersistAsync(operation, token);
        Remember(operation);
        Changed?.Invoke();
        return operation;
    }

    private async Task PersistAsync(ClusterOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            await AtomicFileWriter.WriteTextAsync(Path.Combine(_directory, operation.OperationId + ".json"),
                // A record taken from memory lacks its large result; the file must keep it.
                JsonSerializer.Serialize(WithResult(operation), JsonOptions), cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger?.LogError(exception, "Cluster operation {OperationId} could not be written to {Directory}.", operation.OperationId, _directory);
            _ready = false;
            throw;
        }
    }
}

public enum ClusterOperationState { Running, Succeeded, Failed }

public sealed record ClusterOperation(
    string OperationId,
    string Cluster,
    string Kind,
    string IdempotencyKey,
    string RequestHash,
    string Actor,
    ClusterOperationState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    JsonElement? Result,
    ClusterOperationError? Error,
    string? GatewayOperationId = null,
    GatewayOperationRequest? GatewayRequest = null);

public sealed record ClusterOperationError(string Code, string Message);

public sealed class ClusterPackageException(string message) : Exception(message);

public sealed class ClusterOperationConflictException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public sealed class ClusterOperationStoreUnavailableException : Exception
{
    public ClusterOperationStoreUnavailableException() : base("Cluster operation store is unavailable.")
    {
    }
}

public sealed record GatewayOperationRequest(string GatewayUrl, string Method, string Route, JsonElement Body);

public sealed class ClusterOperationReconciler(ClusterOperationStore operations, ClusterCatalog catalog,
    ClusterGatewayClient client, ILogger<ClusterOperationReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try { await operations.ReconcileGatewayAsync(catalog, client, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error) { logger.LogWarning(error, "Cluster operation reconciliation failed."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

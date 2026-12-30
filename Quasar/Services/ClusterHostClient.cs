using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Quasar.Models;
using HostContract = global::Quasar.Host.Contract.V1;

namespace Quasar.Services;

public sealed partial class ClusterHostClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly HttpClient _http;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    private readonly ClusterCredentialStore? _credentials;
    private readonly Players.PlayerAccessCatalog? _playerAccess;
    private readonly SteamLoginTokenStore? _steamLoginTokens;
    public ClusterHostClient(HttpClient http, ClusterCredentialStore? credentials = null,
        Players.PlayerAccessCatalog? playerAccess = null, SteamLoginTokenStore? steamLoginTokens = null)
        => (_http, _credentials, _playerAccess, _steamLoginTokens) = (http, credentials, playerAccess, steamLoginTokens);

    private string? ResolveCredential(string reference) => _credentials?.Resolve(reference) ?? Environment.GetEnvironmentVariable(reference);
    private static void TunnelAuthority(HttpRequestMessage request)
    {
        if (request.RequestUri!.Host.EndsWith(".quasar-host.invalid", StringComparison.Ordinal))
            request.Headers.Host = "127.0.0.1:" + request.RequestUri.Port;
    }

    public Task<HostContract.HostEnvelope<HostContract.HostStatus>> GetStatusAsync(
        ClusterDefinition cluster, CancellationToken cancellationToken) => SendAsync<HostContract.HostStatus>(
        cluster, HttpMethod.Get, HostContract.HostProtocol.StatusRoute, null, cancellationToken);

    public Task<HostContract.HostEnvelope<JsonElement>> InstallCredentialsAsync(ClusterDefinition target,
        HostContract.HostManagedCredentials credentials, CancellationToken token) => SendAsync<JsonElement>(target,
            HttpMethod.Put, HostContract.HostProtocol.RoutePrefix + "/managed-credentials", credentials, token);

    public Task<HostContract.HostEnvelope<HostContract.HostAttachmentStatus>> ApplyAttachmentAsync(
        ClusterDefinition cluster, HostContract.HostAttachmentSpec attachment,
        CancellationToken cancellationToken) => SendAsync<HostContract.HostAttachmentStatus>(cluster,
        HttpMethod.Put, HostContract.HostProtocol.AttachmentRoute(attachment.ClusterId),
        attachment, cancellationToken);

    public async Task<HostContract.HostEnvelope<HostContract.GatewayStatus>> ApplyGatewayAsync(
        ClusterDefinition cluster, HostContract.GatewaySpec gateway,
        CancellationToken cancellationToken)
    {
        // Never accept launch intent supplied through the public Gateway API or persisted cluster config.
        gateway = gateway with { PlayerAccess = PlayerAccessIntent(cluster.UniqueName) };
        if (gateway.Goal == HostContract.GatewayGoal.On && gateway.PlayerAccess?.Enabled == true)
            await RequirePlayerAccessHostAsync(cluster, cancellationToken);
        // The Gateway takes the cluster's Steam login token when it starts, so the Host gets the current one first.
        // A Host that cannot take it does not stop the cluster from starting: the Gateway logs in anonymously, and
        // the cluster's settings show why.
        if (gateway.Goal == HostContract.GatewayGoal.On)
            await TrySyncSteamLoginTokenAsync(cluster, cancellationToken);
        return await SendAsync<HostContract.GatewayStatus>(cluster,
            HttpMethod.Put, HostContract.HostProtocol.GatewayRoute(gateway.ClusterId), gateway, cancellationToken);
    }

    /// <summary>
    /// SE-4087: hands the cluster's Steam game server login token (or its removal) to the Gateway Host, which gives it
    /// to the cluster's Gateway, and only the Gateway, when it next starts the Gateway process. No-op for a cluster
    /// without a Quasar-managed Gateway yet: its first start sends the token.
    /// </summary>
    public async Task SyncSteamLoginTokenAsync(ClusterDefinition cluster, CancellationToken token)
    {
        if (_steamLoginTokens is null) return;
        var owner = SteamLoginTokenOwner.Cluster(cluster.UniqueName);
        if (cluster.Gateway is null || string.IsNullOrWhiteSpace(cluster.HostCommandUrl))
        {
            _steamLoginTokens.SetDeliveryProblem(owner, null);
            return;
        }
        string? value = _steamLoginTokens.Get(owner);
        var status = (await GetStatusAsync(cluster, token)).Data;
        if (!status.SteamLoginToken)
        {
            if (value is null) { _steamLoginTokens.SetDeliveryProblem(owner, null); return; }
            throw new InvalidOperationException("The Gateway Host runs a Quasar.Host that cannot pass a Steam login token to the Gateway. Update the Host executor; until then the Gateway logs in to Steam anonymously.");
        }
        string route = HostContract.HostProtocol.SteamLoginTokenRoute(cluster.UniqueName);
        if (value is null) await SendAsync<JsonElement>(cluster, HttpMethod.Delete, route, null, token);
        else await SendAsync<JsonElement>(cluster, HttpMethod.Put, route, new HostContract.HostSteamLoginToken(value), token);
        _steamLoginTokens.SetDeliveryProblem(owner, null);
    }

    /// <summary>Like <see cref="SyncSteamLoginTokenAsync"/>, but records a failure for the cluster's settings instead of
    /// throwing it.</summary>
    public async Task<bool> TrySyncSteamLoginTokenAsync(ClusterDefinition cluster, CancellationToken token)
    {
        try
        {
            await SyncSteamLoginTokenAsync(cluster, token);
            return true;
        }
        catch (Exception exception) when (exception is ClusterHostException or InvalidOperationException)
        {
            _steamLoginTokens?.SetDeliveryProblem(SteamLoginTokenOwner.Cluster(cluster.UniqueName), exception.Message);
            return false;
        }
    }

    /// <summary>SE-2198: the goal of the cluster's region relay on the Host <paramref name="target"/> points at.</summary>
    public Task<HostContract.HostEnvelope<HostContract.GatewayStatus>> ApplyRelayAsync(ClusterDefinition target,
        HostContract.GatewaySpec relay, CancellationToken cancellationToken) => SendAsync<HostContract.GatewayStatus>(target,
        HttpMethod.Put, HostContract.HostProtocol.RelayRoute(relay.ClusterId), relay with { PlayerAccess = null }, cancellationToken);

    internal async Task<HostContract.HostStatus> RequirePlayerAccessHostAsync(ClusterDefinition cluster, CancellationToken token)
    {
        if (cluster.Gateway is null)
            throw new InvalidOperationException("Configure a Quasar-managed Gateway before enabling cluster player authentication.");
        var status = (await GetStatusAsync(cluster, token)).Data;
        if (!status.PlayerAccessFencing)
            throw new InvalidOperationException("Update the Gateway Host to support player authentication launch fencing.");
        return status;
    }

    private HostContract.GatewayPlayerAccessIntent? PlayerAccessIntent(string clusterId)
    {
        var settings = _playerAccess?.GetSettings();
        var policy = settings?.Policies.SingleOrDefault(p => p.Target == "cluster:" + clusterId);
        return policy is null ? null : new(settings!.Revision, policy.Enabled, policy.Enabled);
    }

    // Persist before publishing decisions, without changing process goals or recovery settings.
    internal async Task SyncPlayerAccessIntentAsync(ClusterDefinition cluster, CancellationToken token)
    {
        await RequirePlayerAccessHostAsync(cluster, token);
        var intent = PlayerAccessIntent(cluster.UniqueName)
            ?? throw new InvalidOperationException("The cluster player access policy no longer exists.");
        await SendAsync<HostContract.GatewayPlayerAccessIntent>(cluster, HttpMethod.Put,
            HostContract.HostProtocol.GatewayRoute(cluster.UniqueName) + "/player-access", intent, token);
    }

    public Task<HostContract.HostEnvelope<HostContract.HostClusterDetach>> DetachClusterAsync(ClusterDefinition cluster,
        string bundleManifestSha256, CancellationToken token) => SendAsync<HostContract.HostClusterDetach>(cluster,
            HttpMethod.Delete, HostContract.HostProtocol.ClusterRoute(cluster.UniqueName)
                + "?sha256=" + Uri.EscapeDataString(bundleManifestSha256), null, token);

    public Task<HostContract.HostEnvelope<HostContract.HostRecoveryReadiness>> CheckRecoveryAsync(
        ClusterDefinition cluster, string expectedHash, CancellationToken token) => SendAsync<HostContract.HostRecoveryReadiness>(cluster,
            HttpMethod.Get, HostContract.HostProtocol.RoutePrefix + "/recovery-readiness/" + Uri.EscapeDataString(cluster.UniqueName)
                + "?sha256=" + Uri.EscapeDataString(expectedHash), null, token);

    /// <summary>Every Host of the active deployment proves that no node of the cluster runs or is launching. Throws otherwise.</summary>
    internal async Task RequireNodesStoppedAsync(ClusterDefinition cluster, CancellationToken token)
    {
        foreach (var host in cluster.ActiveDeployment!.Hosts)
        {
            var target = cluster.Clone();
            target.HostCommandUrl = host.CommandUrl;
            target.HostCommandTokenEnvironmentVariable = host.TokenEnvironmentVariable;
            var ready = (await CheckRecoveryAsync(target, host.Deployment.BundleManifestSha256, token)).Data;
            if (ready.HostId != host.HostId || ready.BundleManifestSha256 != host.Deployment.BundleManifestSha256)
                throw new InvalidOperationException("Host recovery identity mismatch.");
        }
    }

    /// <summary>SE-2095: stages (or with <paramref name="preview"/> only classifies) a roll candidate on the Host.</summary>
    public Task<HostContract.HostEnvelope<HostContract.HostRollCandidateStatus>> StageRollCandidateAsync(
        ClusterDefinition cluster, HostContract.HostRollCandidate request, bool preview, CancellationToken token) =>
        SendAsync<HostContract.HostRollCandidateStatus>(cluster, preview ? HttpMethod.Post : HttpMethod.Put,
            HostContract.HostProtocol.RoutePrefix + "/roll-candidates/" + Uri.EscapeDataString(request.ClusterId), request, token,
            longRunning: true);

    /// <summary>SE-2097: the Host makes the confirmed roll candidate its active bundle.</summary>
    public Task<HostContract.HostEnvelope<HostContract.HostActiveDeployment>> PromoteRollCandidateAsync(
        ClusterDefinition cluster, HostContract.HostRollPromotion request, CancellationToken token) =>
        SendAsync<HostContract.HostActiveDeployment>(cluster, HttpMethod.Put,
            HostContract.HostProtocol.RoutePrefix + "/roll-promotions/" + Uri.EscapeDataString(request.ClusterId), request, token);

    public Task<HostContract.HostEnvelope<HostContract.HostUnitConversion>> PrepareUnitConversionAsync(
        ClusterDefinition cluster, HostContract.HostDeploymentActivation request, CancellationToken token) =>
        SendAsync<HostContract.HostUnitConversion>(cluster, HttpMethod.Post,
            HostContract.HostProtocol.RoutePrefix + "/unit-conversions/" + Uri.EscapeDataString(request.ClusterId), request, token,
            longRunning: true);

    public Task<HostContract.HostEnvelope<HostContract.HostActiveDeployment>> ActivateDeploymentAsync(
        ClusterDefinition cluster, HostContract.HostDeploymentActivation request, CancellationToken cancellationToken) =>
        SendAsync<HostContract.HostActiveDeployment>(cluster, HttpMethod.Put,
            HostContract.HostProtocol.RoutePrefix + "/deployments/" + Uri.EscapeDataString(request.ClusterId), request, cancellationToken, longRunning: true);

    public Task<HostContract.HostEnvelope<HostContract.HostActiveDeployment>> PreviewDeploymentAsync(
        ClusterDefinition cluster, HostContract.HostDeploymentActivation request, CancellationToken cancellationToken, bool online = false) =>
        SendAsync<HostContract.HostActiveDeployment>(cluster, HttpMethod.Post,
            HostContract.HostProtocol.RoutePrefix + "/deployments/" + Uri.EscapeDataString(request.ClusterId) + (online ? "?online=true" : ""), request, cancellationToken, longRunning: true);

    public Task<HostContract.HostEnvelope<HostContract.HostPreparedConfiguration>> PrepareDeploymentAsync(
        ClusterDefinition cluster, HostContract.HostDeploymentPreparation request, CancellationToken cancellationToken) =>
        SendAsync<HostContract.HostPreparedConfiguration>(cluster, HttpMethod.Post,
            HostContract.HostProtocol.RoutePrefix + "/deployment-preparations/" + Uri.EscapeDataString(request.ClusterId), request, cancellationToken, longRunning: true);

    public Task<HostContract.HostEnvelope<HostContract.HostSnapshot>> CaptureSnapshotAsync(ClusterDefinition cluster,
        HostContract.HostSnapshotRequest request, CancellationToken token) => SendAsync<HostContract.HostSnapshot>(cluster,
            HttpMethod.Post, HostContract.HostProtocol.RoutePrefix + "/snapshots/" + Uri.EscapeDataString(cluster.UniqueName) + "/" + request.SnapshotId
            + (request.Online ? "?online=true" : ""), request, token, longRunning: true);

    public Task<HostContract.HostEnvelope<JsonElement>> RestoreSnapshotAsync(ClusterDefinition cluster,
        HostContract.HostSnapshotRestore request, CancellationToken token, bool preview = false) => SendAsync<JsonElement>(cluster,
            preview ? HttpMethod.Put : HttpMethod.Post, HostContract.HostProtocol.RoutePrefix + "/restores/" + Uri.EscapeDataString(cluster.UniqueName), request, token, longRunning: true);

    public Task<HostContract.HostEnvelope<JsonElement>> ReleaseSnapshotAsync(ClusterDefinition cluster, HostContract.HostSnapshot snapshot,
        CancellationToken token) => SendAsync<JsonElement>(cluster, HttpMethod.Delete,
            HostContract.HostProtocol.RoutePrefix + "/snapshots/" + Uri.EscapeDataString(cluster.UniqueName) + "/" + snapshot.SnapshotId
                + "?sha256=" + snapshot.ArchiveSha256, null, token, longRunning: true); // SE-1405: hashes a whole archive first

    public async Task RetrieveArtifactAsync(ClusterDefinition cluster, CometWorks.ClusterGateway.AdminContract.V1.ArtifactDescriptor artifact,
        string directory, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromHours(2));
        token = deadline.Token;
        if (artifact.FileChecksums.Count is < 1 or > 500_000 || artifact.SizeBytes is < 0 or > 1024L * 1024 * 1024 * 1024)
            throw new InvalidDataException("Artifact exceeds supported bounds.");
        string manifest = string.Join('\n', artifact.FileChecksums.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + ":" + p.Value));
        if (!Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(manifest)))
            .Equals(artifact.ManifestSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Artifact manifest checksum mismatch.");
        using var request = new HttpRequestMessage(HttpMethod.Get, cluster.HostCommandUrl + HostContract.HostProtocol.RoutePrefix
            + "/artifacts/" + Uri.EscapeDataString(cluster.UniqueName) + "/" + Uri.EscapeDataString(artifact.ArtifactId));
        TunnelAuthority(request);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ResolveCredential(cluster.HostCommandTokenEnvironmentVariable)
            ?? throw new InvalidOperationException("Host executor credential is unavailable."));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(token);
        using var reader = new System.Formats.Tar.TarReader(input);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        while (await reader.GetNextEntryAsync(cancellationToken: token) is { } entry)
        {
            if (entry.EntryType != System.Formats.Tar.TarEntryType.RegularFile || Path.IsPathRooted(entry.Name) || entry.Name.Contains('\\')
                || entry.Name.Split('/').Any(p => p is "" or "." or "..") || !seen.Add(entry.Name)
                || !artifact.FileChecksums.TryGetValue(entry.Name, out string? expected) || entry.Length > artifact.SizeBytes - bytes)
                throw new InvalidDataException("Invalid artifact entry.");
            bytes += entry.Length;
            string path = Path.Combine(directory, entry.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var output = new FileStream(path, FileMode.CreateNew))
            { if (entry.DataStream is not null) await entry.DataStream.CopyToAsync(output, token); output.Flush(true); }
            using var file = File.OpenRead(path);
            if (!Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file, token)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Artifact content checksum mismatch.");
        }
        if (seen.Count != artifact.FileChecksums.Count || bytes != artifact.SizeBytes) throw new InvalidDataException("Incomplete artifact.");
    }

    /// <summary>SE-2651: downloads the Host's archive into <paramref name="output"/> without the files
    /// <paramref name="has"/> says the caller holds already; <paramref name="open"/> gives the caller's copy of one.
    /// The archive that comes out is checked against the Host's length and SHA-256, as a whole download is. Returns
    /// the bytes that crossed the connection and what was taken from the caller's copies.</summary>
    public async Task<(long Transferred, long ReusedBytes, int ReusedFiles)> TransferSnapshotSparseAsync(ClusterDefinition cluster,
        HostContract.HostSnapshot snapshot, Func<string, bool> has, Func<string, Stream> open, Stream output, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromHours(2));
        token = deadline.Token;
        var (answer, asked) = await RequestSparseAsync(cluster, snapshot.SnapshotId, has, token);
        using var _ = answer;
        using var frames = new CountingStream(await answer.Content.ReadAsStreamAsync(token));
        using var archive = new Quasar.ClusterDeployment.SparseArchive.Reader(frames, open);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1024 * 1024]; long total = 0; int read;
        // The frames arrive over the network; the reader's own copies are local files.
        while ((read = await Task.Run(() => archive.Read(buffer, 0, buffer.Length), token)) != 0)
        {
            total += read;
            if (total > snapshot.ArchiveBytes) throw new InvalidDataException("Snapshot download exceeds descriptor size.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        await output.FlushAsync(token);
        if (total != snapshot.ArchiveBytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(snapshot.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Snapshot download failed SHA-256 verification.");
        return (asked + frames.Count, archive.ReusedBytes, archive.ReusedFiles);
    }

    /// <summary>SE-2873: an incremental snapshot's frames as the Host sends them, without the files
    /// <paramref name="has"/> says the caller holds. The caller stores them; nothing here rebuilds or hashes the
    /// archive. Returns the bytes that crossed the connection.</summary>
    public async Task<long> TransferSnapshotFramesAsync(ClusterDefinition cluster, Guid snapshotId, Func<string, bool> has,
        Stream output, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromHours(2));
        token = deadline.Token;
        var (answer, asked) = await RequestSparseAsync(cluster, snapshotId, has, token);
        using var _ = answer;
        using var frames = new CountingStream(await answer.Content.ReadAsStreamAsync(token));
        await frames.CopyToAsync(output, 1 << 20, token);
        await output.FlushAsync(token);
        return asked + frames.Count;
    }

    // SE-2651: the Host's index of the archive's larger files, then one bit per file the caller has; the answer
    // streams the archive as frames. Returns the answer and the bytes the two requests moved.
    private async Task<(HttpResponseMessage Answer, long Bytes)> RequestSparseAsync(ClusterDefinition cluster, Guid snapshotId,
        Func<string, bool> has, CancellationToken token)
    {
        string url = cluster.HostCommandUrl + HostContract.HostProtocol.RoutePrefix + "/snapshots/"
            + Uri.EscapeDataString(cluster.UniqueName) + "/" + snapshotId;
        string credential = ResolveCredential(cluster.HostCommandTokenEnvironmentVariable)
            ?? throw new InvalidOperationException("Host executor credential is unavailable.");
        HttpRequestMessage Request(HttpMethod method, string query)
        {
            var request = new HttpRequestMessage(method, url + query);
            TunnelAuthority(request);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            return request;
        }
        byte[] index;
        using (var request = Request(HttpMethod.Get, "?index=true"))
        using (var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token))
        {
            response.EnsureSuccessStatusCode();
            index = await response.Content.ReadAsByteArrayAsync(token);
        }
        byte[] omit = Quasar.ClusterDeployment.SparseArchive.Omit(Quasar.ClusterDeployment.SparseArchive.ReadIndex(index), has);
        using var sparse = Request(HttpMethod.Post, "?sparse=true");
        sparse.Content = new ByteArrayContent(omit);
        var answer = await _http.SendAsync(sparse, HttpCompletionOption.ResponseHeadersRead, token);
        try { answer.EnsureSuccessStatusCode(); }
        catch { answer.Dispose(); throw; }
        return (answer, index.Length + omit.Length);
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        internal long Count { get; private set; }
        public override int Read(byte[] buffer, int offset, int count) { int read = inner.Read(buffer, offset, count); Count += read; return read; }
        public override int Read(Span<byte> buffer) { int read = inner.Read(buffer); Count += read; return read; }
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Downloads the Host's archive into <paramref name="file"/>, or into <paramref name="data"/> when given,
    /// or uploads it from there.</summary>
    public async Task TransferSnapshotAsync(ClusterDefinition cluster, HostContract.HostSnapshot snapshot,
        string file, bool upload, CancellationToken token, Stream? data = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromHours(2));
        token = deadline.Token;
        string url = cluster.HostCommandUrl + HostContract.HostProtocol.RoutePrefix + "/snapshots/"
            + Uri.EscapeDataString(cluster.UniqueName) + "/" + snapshot.SnapshotId + (upload ? "?sha256=" + snapshot.ArchiveSha256 : "");
        using var request = new HttpRequestMessage(upload ? HttpMethod.Put : HttpMethod.Get, url);
        string credential = ResolveCredential(cluster.HostCommandTokenEnvironmentVariable)
            ?? throw new InvalidOperationException("Host executor credential is unavailable.");
        TunnelAuthority(request);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        if (upload)
        {
            request.Content = new StreamContent(data ?? File.OpenRead(file));
            request.Content.Headers.ContentLength = snapshot.ArchiveBytes;
        }
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (upload) return;
        if (response.Content.Headers.ContentLength != snapshot.ArchiveBytes)
            throw new InvalidDataException("Snapshot download length mismatch.");
        using var input = await response.Content.ReadAsStreamAsync(token);
        using var owned = data is null ? new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None) : null;
        var output = data ?? owned!;
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1024 * 1024]; long total = 0; int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            total += read;
            if (total > snapshot.ArchiveBytes) throw new InvalidDataException("Snapshot download exceeds descriptor size.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (owned is not null) owned.Flush(true);
        else await output.FlushAsync(token);
        if (total != snapshot.ArchiveBytes || !Convert.ToHexString(hash.GetHashAndReset()).Equals(snapshot.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Snapshot download failed SHA-256 verification.");
    }

    /// <summary>Stages Valve's steamclient.so in the Host's state folder for the Gateway's Steam frontend.</summary>
    public async Task<HostContract.HostSteamClientLibrary> InstallSteamClientLibraryAsync(ClusterDefinition cluster,
        string file, string hash, CancellationToken token)
    {
        using var content = new StreamContent(File.OpenRead(file));
        return (await SendAsync<HostContract.HostSteamClientLibrary>(cluster, HttpMethod.Put,
            HostContract.HostProtocol.SteamClientLibraryRoute + "?sha256=" + hash, content, token, longRunning: true)).Data;
    }

    public async Task<HostContract.ClusterDeploymentInputs?> GetDeploymentInputsAsync(ClusterDefinition cluster,
        string hash, CancellationToken token)
    {
        if (!ClusterPackageService.IsHash(hash, 64)) throw new InvalidDataException("Invalid installation hash.");
        try
        {
            // The previous installation can list tens of thousands of files over a regional link.
            return (
                await SendAsync<HostContract.ClusterDeploymentInputs>(
                    cluster,
                    HttpMethod.Get,
                    HostContract.HostProtocol.RoutePrefix + "/deployment-inputs/" + hash,
                    null,
                    token,
                    longRunning: true
                )
            ).Data;
        }
        catch (ClusterHostException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null; // Older Hosts use the complete archive protocol.
        }
    }

    internal async Task<string[]> ReleaseDeletedClusterAsync(ClusterDefinition cluster, HostContract.HostDeletedClusterData data, CancellationToken token) =>
        (await SendAsync<string[]>(cluster, HttpMethod.Post, HostContract.HostProtocol.RoutePrefix
            + "/deleted-clusters/" + Uri.EscapeDataString(cluster.UniqueName), data, token, longRunning: true)).Data; // Deleting a whole runtime.

    internal async Task RetainDeploymentInputsAsync(ClusterDefinition cluster, HostContract.HostDeploymentReferences references, CancellationToken token)
    {
        try
        {
            await SendAsync<int>(cluster, HttpMethod.Post, HostContract.HostProtocol.RoutePrefix
                + "/deployment-references/" + Uri.EscapeDataString(cluster.UniqueName), references, token);
        }
        catch (ClusterHostException error) when (error.StatusCode == HttpStatusCode.NotFound)
        { /* Older Hosts retain their installations until upgraded. */ }
    }

    internal async Task<Dictionary<string, HostContract.DeploymentFile>?> GetModInputsAsync(ClusterDefinition cluster,
        string hash, CancellationToken token)
    {
        if (!ClusterPackageService.IsHash(hash, 64)) return null;
        try
        {
            return (await SendAsync<Dictionary<string, HostContract.DeploymentFile>>(cluster, HttpMethod.Get,
                HostContract.HostProtocol.RoutePrefix + "/deployment-mods/" + hash, null, token)).Data;
        }
        catch (ClusterHostException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    /// <summary>The Host's inventory of an installed world input, or null for a Host without the route (older than #1313).</summary>
    internal async Task<Dictionary<string, HostContract.DeploymentFile>?> GetWorldInputsAsync(ClusterDefinition cluster,
        string hash, CancellationToken token)
    {
        if (!ClusterPackageService.IsHash(hash, 64)) return null;
        try
        {
            return (await SendAsync<Dictionary<string, HostContract.DeploymentFile>>(cluster, HttpMethod.Get,
                HostContract.HostProtocol.RoutePrefix + "/deployment-worlds/" + hash, null, token)).Data;
        }
        catch (ClusterHostException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    /// <summary>SE-2631: downloads the Host's installed world seed (<c>worlds</c>) or mod set (<c>mods</c>) as the archive
    /// its transfer took into <paramref name="archive"/>. The receiving Host checks it against <paramref name="hash"/>.</summary>
    internal async Task DownloadConversionInputAsync(ClusterDefinition cluster, string kind, string hash, string archive,
        CancellationToken token)
    {
        if (kind is not ("worlds" or "mods") || !ClusterPackageService.IsHash(hash, 64)) throw new ArgumentException("Invalid input.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromHours(2));
        using var request = new HttpRequestMessage(HttpMethod.Get, cluster.HostCommandUrl + HostContract.HostProtocol.RoutePrefix
            + "/deployment-" + kind + "/" + hash + "/archive");
        TunnelAuthority(request);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ResolveCredential(cluster.HostCommandTokenEnvironmentVariable)
            ?? throw new InvalidOperationException("Host executor credential is unavailable."));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException($"The Host has no {kind} input {hash[..8]}, or it is older than SE-2631: update its Host executor.");
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
        await using var output = File.Create(archive);
        await input.CopyToAsync(output, deadline.Token);
    }

    /// <summary>SE-2648: the World Authority's mod Storage from its Host into <paramref name="archive"/>; its hash, or null
    /// when that Host holds no World Authority data (a cluster that never started).</summary>
    internal async Task<string?> DownloadModStorageAsync(ClusterDefinition cluster, string archive, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, cluster.HostCommandUrl + HostContract.HostProtocol.RoutePrefix
            + "/mod-storages/" + Uri.EscapeDataString(cluster.UniqueName));
        TunnelAuthority(request);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ResolveCredential(cluster.HostCommandTokenEnvironmentVariable)
            ?? throw new InvalidOperationException("Host executor credential is unavailable."));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        string hash = response.Headers.TryGetValues("X-Quasar-Sha256", out var values) ? values.Single() : "";
        if (!ClusterPackageService.IsHash(hash, 64)) throw new InvalidDataException("The Host sent mod Storage without its hash.");
        await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
        await using var output = File.Create(archive);
        await input.CopyToAsync(output, deadline.Token);
        return hash;
    }

    /// <summary>SE-2648: makes <paramref name="archive"/> the World Authority's mod Storage copy of a Host without it.</summary>
    internal async Task UploadModStorageAsync(ClusterDefinition cluster, string archive, string hash, CancellationToken token)
    {
        using var content = new StreamContent(File.OpenRead(archive));
        await SendAsync<JsonElement>(cluster, HttpMethod.Put, HostContract.HostProtocol.RoutePrefix + "/mod-storages/"
            + Uri.EscapeDataString(cluster.UniqueName) + "?sha256=" + hash, content, token, longRunning: true);
    }

    public async Task<HostContract.HostConversionPaths> TransferConversionInputAsync(ClusterDefinition cluster, Guid id,
        string kind, string archive, string hash, CancellationToken token, string? baseInputsHash = null)
    {
        using var content = new StreamContent(File.OpenRead(archive));
        var response = await SendAsync<HostContract.HostConversionPaths>(cluster, HttpMethod.Put,
            HostContract.HostProtocol.RoutePrefix + "/conversion-inputs/" + id + "/" + kind + "?sha256=" + hash
                + "&clusterId=" + Uri.EscapeDataString(cluster.UniqueName)
                + (baseInputsHash is null ? "" : "&baseInputsSha256=" + Uri.EscapeDataString(baseInputsHash)),
            content, token, longRunning: true);
        return response.Data;
    }

    private async Task<HostContract.HostEnvelope<T>> SendAsync<T>(ClusterDefinition cluster,
        HttpMethod method, string route, object? body, CancellationToken cancellationToken, bool longRunning = false)
    {
        if (string.IsNullOrWhiteSpace(cluster.HostCommandUrl))
            throw new ClusterHostException(HttpStatusCode.ServiceUnavailable, "host_command_unconfigured",
                "Host executor command endpoint is not configured.");
        string? token = ResolveCredential(cluster.HostCommandTokenEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(token))
            throw new ClusterHostException(HttpStatusCode.ServiceUnavailable, "host_credential_missing",
                $"Host executor credential environment variable '{cluster.HostCommandTokenEnvironmentVariable}' is not set.");
        using var request = new HttpRequestMessage(method, cluster.HostCommandUrl + route);
        TunnelAuthority(request);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = body as HttpContent ?? JsonContent.Create(body, options: JsonOptions);
        var timeout = longRunning ? TimeSpan.FromHours(2) : TimeSpan.FromSeconds(30);
        using var timer = new CancellationTokenSource(timeout, Clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timer.Token
        );
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(request,
                HttpCompletionOption.ResponseContentRead, deadline.Token);
            string json = await response.Content.ReadAsStringAsync(deadline.Token);
            ValidateProtocol(response, json);
            if (!response.IsSuccessStatusCode)
            {
                HostContract.HostErrorEnvelope? error =
                    JsonSerializer.Deserialize<HostContract.HostErrorEnvelope>(json, JsonOptions);
                throw new ClusterHostException(response.StatusCode,
                    error?.Error.Code ?? "host_rejected",
                    error?.Error.Message ?? "Host executor rejected the command.");
            }
            return JsonSerializer.Deserialize<HostContract.HostEnvelope<T>>(json, JsonOptions)
                ?? throw ProtocolMismatch();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ClusterHostException(HttpStatusCode.GatewayTimeout, "host_timeout",
                "Host executor command timed out.");
        }
        catch (HttpRequestException exception)
        {
            var endpoint = new Uri(cluster.HostCommandUrl);
            const string tunnelSuffix = ".quasar-host.invalid";
            string message = endpoint.Host.EndsWith(tunnelSuffix, StringComparison.Ordinal)
                ? $"Cannot reach Host executor '{endpoint.Host[..^tunnelSuffix.Length]}'. Start the Host executor (Quasar.Host) on that host machine and wait for it to reconnect before retrying."
                : $"Cannot reach the Host executor at {endpoint.GetComponents(UriComponents.SchemeAndServer, UriFormat.SafeUnescaped)} ({exception.HttpRequestError}). Install or start the Host executor (Quasar.Host) on that host machine and check its control port.";
            throw new ClusterHostException(HttpStatusCode.ServiceUnavailable, "host_unavailable",
                message, exception);
        }
        catch (JsonException exception)
        {
            throw new ClusterHostException(HttpStatusCode.BadGateway, "host_protocol_mismatch",
                "Host executor returned invalid contract JSON.", exception);
        }
    }

    private static void ValidateProtocol(HttpResponseMessage response, string json)
    {
        if (!response.Headers.TryGetValues(HostContract.HostProtocol.HeaderName,
                out IEnumerable<string>? values)
            || !values.SequenceEqual([HostContract.HostProtocol.Version.ToString()]))
            throw ProtocolMismatch();
        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("protocolVersion", out JsonElement version)
            || version.GetInt32() != HostContract.HostProtocol.Version)
            throw ProtocolMismatch();
    }

    private static ClusterHostException ProtocolMismatch() => new(HttpStatusCode.BadGateway,
        "host_protocol_mismatch", "Host executor command contract version is incompatible.");
}

public sealed class ClusterHostException : Exception
{
    public ClusterHostException(HttpStatusCode statusCode, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public HttpStatusCode StatusCode { get; }
    public string Code { get; }
}

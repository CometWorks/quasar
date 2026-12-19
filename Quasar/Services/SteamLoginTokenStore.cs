using System.Text.Json;
using System.Text.RegularExpressions;
using Magnetar.Protocol.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Quasar.Client.Fleet;

namespace Quasar.Services;

/// <summary>Who uses a Steam game server login token: a standalone server, or a cluster (its Gateway).</summary>
public readonly record struct SteamLoginTokenOwner(SteamLoginTokenOwnerKind Kind, string Name)
{
    public static SteamLoginTokenOwner Server(string uniqueName) => new(SteamLoginTokenOwnerKind.Server, uniqueName);
    public static SteamLoginTokenOwner Cluster(string uniqueName) => new(SteamLoginTokenOwnerKind.Cluster, uniqueName);

    internal string Key => (Kind == SteamLoginTokenOwnerKind.Server ? "server:" : "cluster:") + Name.ToLowerInvariant();

    internal static SteamLoginTokenOwner? FromKey(string key) =>
        key.StartsWith("server:", StringComparison.Ordinal) ? Server(key["server:".Length..])
        : key.StartsWith("cluster:", StringComparison.Ordinal) ? Cluster(key["cluster:".Length..])
        : null;

    public override string ToString() => (Kind == SteamLoginTokenOwnerKind.Server ? "server " : "cluster ") + Name;
}

public enum SteamLoginTokenOwnerKind { Server, Cluster }

/// <summary>A token that another server or cluster on this Quasar already uses. Steam lets one running server use
/// a token at a time: a second login with the same token disconnects the first.</summary>
public sealed class SteamLoginTokenInUseException(SteamLoginTokenOwner owner)
    : InvalidOperationException($"This Steam game server login token is already used by {owner}. Steam disconnects a server when another one logs in with the same token, so create a separate token for each server.")
{
    public SteamLoginTokenOwner Owner { get; } = owner;
}

/// <summary>
/// Steam game server login tokens (GSLT) of standalone servers and clusters. They are secrets, so they are kept
/// apart from servers.json and the cluster definitions, encrypted with ASP.NET Data Protection, in a file only the
/// service account can read. Nothing reads them back except the launch of the server or Gateway that uses them.
/// </summary>
public sealed class SteamLoginTokenStore
{
    private const string Purpose = "Quasar.SteamLoginTokens.v1";
    // Valve issues 32 hexadecimal characters. Any printable value without whitespace is accepted, so a format change
    // on Valve's side does not lock operators out; Steam itself rejects a wrong token at login.
    private static readonly Regex TokenPattern = new(@"\A[\x21-\x7E]{8,256}\z", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly IDataProtector _protector;
    private readonly string _path;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private Dictionary<string, Entry> _entries;

    public SteamLoginTokenStore(IDataProtectionProvider protection, ILogger<SteamLoginTokenStore> logger)
        : this(protection, Path.Combine(MagnetarPaths.GetQuasarDirectory(), "steam-login-tokens.json"), logger) { }

    internal SteamLoginTokenStore(IDataProtectionProvider protection, string path, ILogger? logger = null)
    {
        _protector = protection.CreateProtector(Purpose);
        _path = path;
        _logger = logger;
        _entries = Load();
    }

    public event Action<SteamLoginTokenOwner>? Changed;

    /// <summary>Normalizes a token typed or pasted by an operator, or throws <see cref="ArgumentException"/>.</summary>
    public static string Normalize(string token)
    {
        string value = (token ?? string.Empty).Trim();
        if (!TokenPattern.IsMatch(value))
            throw new ArgumentException("Enter the login token exactly as Steam shows it: 8 to 256 characters without spaces.");
        return value;
    }

    public SteamLoginTokenStatus GetStatus(SteamLoginTokenOwner owner)
    {
        Entry? entry;
        lock (_sync) _entries.TryGetValue(owner.Key, out entry);
        if (entry is null) return new(false, null, null);
        string? token = TryUnprotect(owner, entry);
        return new(token is not null, token is null ? null : token[^4..], entry.UpdatedAtUtc,
            token is null ? "The stored token cannot be decrypted (the Data Protection keys changed). Enter it again." : null);
    }

    /// <summary>The token itself, for the launch environment of the server or Gateway that uses it.</summary>
    public string? Get(SteamLoginTokenOwner owner)
    {
        Entry? entry;
        lock (_sync) _entries.TryGetValue(owner.Key, out entry);
        return entry is null ? null : TryUnprotect(owner, entry);
    }

    /// <summary>Sets or replaces the token of <paramref name="owner"/>. Refuses a token that another owner for which
    /// <paramref name="exists"/> holds already uses; entries of deleted servers and clusters do not count.</summary>
    public async Task SetAsync(SteamLoginTokenOwner owner, string token, Func<SteamLoginTokenOwner, bool> exists,
        CancellationToken cancellationToken = default)
    {
        string value = Normalize(token);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var (key, entry) in Snapshot())
            {
                if (key == owner.Key || SteamLoginTokenOwner.FromKey(key) is not { } other || !exists(other)) continue;
                if (TryUnprotect(other, entry) == value) throw new SteamLoginTokenInUseException(other);
            }
            var next = Snapshot();
            next[owner.Key] = new(_protector.Protect(value), DateTimeOffset.UtcNow);
            await SaveAsync(next, cancellationToken);
        }
        finally { _gate.Release(); }
        Changed?.Invoke(owner);
    }

    /// <summary>Removes the token of <paramref name="owner"/>; true when there was one.</summary>
    public async Task<bool> ClearAsync(SteamLoginTokenOwner owner, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var next = Snapshot();
            if (!next.Remove(owner.Key)) return false;
            await SaveAsync(next, cancellationToken);
        }
        finally { _gate.Release(); }
        Changed?.Invoke(owner);
        return true;
    }

    /// <summary>
    /// Hands the token of <paramref name="from"/> to <paramref name="to"/>, as a rename or a conversion between a
    /// standalone server and a cluster does: the source keeps no copy, because two running servers cannot share a
    /// token. Leaves both alone when <paramref name="to"/> already has a token of its own; returns whether it moved.
    /// </summary>
    public async Task<bool> MoveAsync(SteamLoginTokenOwner from, SteamLoginTokenOwner to, CancellationToken cancellationToken = default)
    {
        if (from.Key == to.Key) return false;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var next = Snapshot();
            if (!next.TryGetValue(from.Key, out var entry) || next.ContainsKey(to.Key)) return false;
            string token = TryUnprotect(from, entry) ?? throw new InvalidOperationException($"The login token of {from} cannot be decrypted.");
            next.Remove(from.Key);
            next[to.Key] = new(_protector.Protect(token), DateTimeOffset.UtcNow);
            await SaveAsync(next, cancellationToken);
        }
        finally { _gate.Release(); }
        Changed?.Invoke(from);
        Changed?.Invoke(to);
        return true;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _deliveryProblems = new(StringComparer.Ordinal);

    /// <summary>Records why the token of <paramref name="owner"/> has not reached the process that uses it (a cluster's
    /// Gateway Host), or with null that it has. In memory only: the next delivery attempt replaces it.</summary>
    public void SetDeliveryProblem(SteamLoginTokenOwner owner, string? problem)
    {
        if (problem is null) _deliveryProblems.TryRemove(owner.Key, out _);
        else _deliveryProblems[owner.Key] = problem;
    }

    public string? GetDeliveryProblem(SteamLoginTokenOwner owner) =>
        _deliveryProblems.TryGetValue(owner.Key, out var problem) ? problem : null;

    private Dictionary<string, Entry> Snapshot()
    {
        lock (_sync) return new(_entries, StringComparer.Ordinal);
    }

    private string? TryUnprotect(SteamLoginTokenOwner owner, Entry entry)
    {
        try { return _protector.Unprotect(entry.Protected); }
        catch (System.Security.Cryptography.CryptographicException exception)
        {
            _logger?.LogWarning(exception, "The Steam game server login token of {Owner} cannot be decrypted. Enter it again.", owner);
            return null;
        }
    }

    private async Task SaveAsync(Dictionary<string, Entry> entries, CancellationToken cancellationToken)
    {
        await AtomicFileWriter.WritePrivateTextAsync(_path, JsonSerializer.Serialize(entries, Json), cancellationToken);
        lock (_sync) _entries = entries;
    }

    // A torn file must not keep Quasar from starting: it is set aside, never overwritten, and the servers log in
    // anonymously until the tokens are entered again.
    private Dictionary<string, Entry> Load()
    {
        if (!File.Exists(_path)) return new(StringComparer.Ordinal);
        try
        {
            var entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllBytes(_path), Json)
                ?? throw new InvalidDataException("The token file is empty.");
            return new(entries.Where(pair => pair.Value?.Protected is { Length: > 0 }), StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            string quarantine = _path + ".corrupt-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");
            File.Move(_path, quarantine, overwrite: true);
            _logger?.LogError(exception, "Steam game server login token file {Path} is unreadable and was moved to {Quarantine}. Enter the tokens again.", _path, quarantine);
            return new(StringComparer.Ordinal);
        }
    }

    private sealed record Entry(string Protected, DateTimeOffset UpdatedAtUtc);
}

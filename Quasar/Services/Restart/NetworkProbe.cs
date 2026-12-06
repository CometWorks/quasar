using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Quasar.Services.Restart;

internal interface INetworkProbe
{
    /// <summary>Null when every target answers, otherwise the first one that did not, in words.</summary>
    Task<string?> CheckAsync(IReadOnlyList<string> targets, CancellationToken token);
}

/// <summary>
/// The network check before a scheduled start: <c>gateway</c> pings the default gateways, <c>host:port</c> opens a
/// TCP connection, anything else is a host name or address to ping.
/// </summary>
internal sealed class NetworkProbe : INetworkProbe
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public async Task<string?> CheckAsync(IReadOnlyList<string> targets, CancellationToken token)
    {
        foreach (var target in targets)
        {
            if (await CheckAsync(target, token) is { } failure)
                return failure;
        }
        return null;
    }

    private static async Task<string?> CheckAsync(string target, CancellationToken token)
    {
        try
        {
            if (string.Equals(target, "gateway", StringComparison.OrdinalIgnoreCase))
            {
                var gateways = DefaultGateways();
                if (gateways.Length == 0)
                    return "no default gateway";
                foreach (var gateway in gateways)
                {
                    if (!await PingAsync(gateway.ToString(), token))
                        return $"the default gateway {gateway} does not answer";
                }
                return null;
            }
            if (SplitPort(target) is var (host, port))
            {
                using var client = new TcpClient();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(Timeout);
                await client.ConnectAsync(host, port, timeout.Token);
                return null;
            }
            return await PingAsync(target, token) ? null : $"{target} does not answer";
        }
        catch (Exception error)
            when (!token.IsCancellationRequested
                && error
                    is SocketException
                        or OperationCanceledException
                        or PingException
                        or InvalidOperationException
            )
        {
            return $"{target} does not answer: {error.Message}";
        }
    }

    private static async Task<bool> PingAsync(string host, CancellationToken token)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(host, Timeout, cancellationToken: token);
        return reply.Status == IPStatus.Success;
    }

    /// <summary>Host and port of <c>host:port</c> or <c>[v6]:port</c>; null for a plain host or IPv6 address.</summary>
    internal static (string Host, int Port)? SplitPort(string target)
    {
        var colon = target.LastIndexOf(':');
        if (
            colon <= 0
            || !int.TryParse(target[(colon + 1)..], out var port)
            || port is < 1 or > 65535
        )
            return null;
        var host = target[..colon];
        if (host.StartsWith('[') && host.EndsWith(']'))
            return (host[1..^1], port);
        return host.Contains(':') ? null : (host, port);
    }

    private static IPAddress[] DefaultGateways() =>
        NetworkInterface
            .GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
            .SelectMany(adapter => adapter.GetIPProperties().GatewayAddresses)
            .Select(gateway => gateway.Address)
            .Where(address =>
                address.AddressFamily == AddressFamily.InterNetwork
                && !address.Equals(IPAddress.Any)
            )
            .Distinct()
            .ToArray();
}

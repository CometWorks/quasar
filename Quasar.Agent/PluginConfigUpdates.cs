using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Magnetar.Protocol.Model;

namespace Quasar.Agent
{
    /// <summary>
    /// Runs each plugin configuration update once per server run. Quasar repeats a request after a lost
    /// connection; applying it again could overwrite a change made in game since the first time.
    /// </summary>
    internal sealed class PluginConfigUpdates
    {
        private const int MaxRemembered = 1024;

        private readonly object _sync = new object();
        private readonly Dictionary<string, Task<PluginConfigUpdateResult>> _results =
            new Dictionary<string, Task<PluginConfigUpdateResult>>(StringComparer.Ordinal);
        private readonly Queue<string> _order = new Queue<string>();

        /// <summary>Identifies this process to Quasar; process IDs are reused.</summary>
        public string RunId { get; } = Guid.NewGuid().ToString("N");

        public Task<PluginConfigUpdateResult> Apply(PluginConfigUpdateRequest request,
            Func<PluginConfigUpdateRequest, Task<PluginConfigUpdateResult>> apply)
        {
            if (string.IsNullOrEmpty(request.RequestId))
                return apply(request);

            lock (_sync)
            {
                if (_results.TryGetValue(request.RequestId, out var known))
                    return known;
                if (_order.Count >= MaxRemembered)
                    _results.Remove(_order.Dequeue());
                // Started inside the lock, so updates reach the game thread in the order they arrived.
                var result = apply(request);
                _results[request.RequestId] = result;
                _order.Enqueue(request.RequestId);
                return result;
            }
        }
    }
}

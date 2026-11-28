using System;
using System.Collections.Generic;
using Magnetar.Protocol.Model;

namespace Quasar.Agent
{
    /// <summary>
    /// The chart metrics of the last half hour, kept in the server process. The agent sends them with the first
    /// snapshot of every connection, so Quasar's charts have no hole for the time Quasar was restarting, updating
    /// or unreachable (SE-2038). Quasar drops the samples it already has.
    /// </summary>
    internal sealed class MetricsBacklog
    {
        // The pace the connection sends snapshots at, so backfilled history is as dense as live history.
        internal static readonly TimeSpan Spacing = TimeSpan.FromSeconds(2);
        internal const int Capacity = 900;

        private readonly object _sync = new object();
        private readonly Queue<KeyValuePair<string, MetricsBacklogEntry>> _entries =
            new Queue<KeyValuePair<string, MetricsBacklogEntry>>();
        private DateTimeOffset _latest = DateTimeOffset.MinValue;

        /// <summary>Called for every snapshot the game thread builds. A paused node (a hot spare) records nothing.</summary>
        public void Record(AgentSnapshot snapshot)
        {
            if (snapshot == null || snapshot.Metrics == null || snapshot.TelemetryPaused)
                return;

            lock (_sync)
            {
                if (snapshot.CapturedAtUtc - _latest < Spacing)
                    return;

                _latest = snapshot.CapturedAtUtc;
                _entries.Enqueue(
                    new KeyValuePair<string, MetricsBacklogEntry>(
                        snapshot.ClusterSlot ?? string.Empty,
                        new MetricsBacklogEntry
                        {
                            CapturedAtUtc = snapshot.CapturedAtUtc,
                            Metrics = snapshot.Metrics,
                        }
                    )
                );
                while (_entries.Count > Capacity)
                    _entries.Dequeue();
            }
        }

        /// <summary>What was recorded before <paramref name="current"/> for the slot it reports, oldest first.</summary>
        public List<MetricsBacklogEntry> Before(AgentSnapshot current)
        {
            var result = new List<MetricsBacklogEntry>();
            var slot = current.ClusterSlot ?? string.Empty;
            lock (_sync)
            {
                foreach (var entry in _entries)
                    if (entry.Key == slot && entry.Value.CapturedAtUtc < current.CapturedAtUtc)
                        result.Add(entry.Value);
            }

            return result;
        }
    }
}

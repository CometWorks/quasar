using System;
using System.Reflection;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using VRage.Network;

namespace Quasar.Agent
{
    /// <summary>Opens a URL in one player's Steam overlay, as MyVisualScriptLogicProvider.OpenSteamOverlay does, but by
    /// Steam ID so cluster nodes can reach their attached players directly. The client opens only its whitelisted
    /// hosts (steamcommunity.com among them); other sites go through Steam's link filter, which warns and continues.</summary>
    internal static class SteamOverlay
    {
        internal const string Prefix = "https://steamcommunity.com/";
        private static Func<IMyEventOwner, Action<string>> _open;

        internal static bool IsAllowed(string url) => url != null && url.Length <= 2048
            && url.StartsWith(Prefix, StringComparison.Ordinal) && Uri.TryCreate(url, UriKind.Absolute, out _);

        internal static void Open(ulong steamId, string url) =>
            MyMultiplayer.RaiseStaticEvent(Event(), url, new EndpointId(steamId));

        // The replication layer finds the [Event] by the returned delegate's method.
        private static Func<IMyEventOwner, Action<string>> Event()
        {
            if (_open != null) return _open;
            var method = typeof(MyVisualScriptLogicProvider).GetMethod("OpenSteamOverlaySync", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(nameof(MyVisualScriptLogicProvider), "OpenSteamOverlaySync");
            var action = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), method);
            return _open = _ => action;
        }
    }
}

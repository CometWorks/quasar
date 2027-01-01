using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Magnetar.Protocol.Bridge;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Sandbox.Game;
using PluginSdk;
using PluginSdk.Commands;
using PluginSdk.Config;
using PluginSdk.Logging;
using Sandbox;
using Sandbox.Engine.Networking;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Gui;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.Screens.Helpers;
using Sandbox.Game.World;
using VRage.Game;
using VRage.GameServices;
using VRage.Game.ModAPI;
using VRage.Plugins;

namespace Quasar.Agent
{
    public class GameBridge : IDisposable
    {
        private static readonly TimeSpan SnapshotInterval = TimeSpan.FromSeconds(1);
        private static readonly Logger Log = Logger.Create("Quasar.Agent");
        private const string ServerChatAuthorName = "Server";
        private static readonly MyPromoteLevel[] PromoteLevels =
        {
            MyPromoteLevel.None,
            MyPromoteLevel.Scripter,
            MyPromoteLevel.Moderator,
            MyPromoteLevel.SpaceMaster,
            MyPromoteLevel.Admin,
        };

        private static readonly JsonSerializerSettings PayloadJsonSettings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
        };

        private readonly Stopwatch _uptime = Stopwatch.StartNew();
        private readonly object _sync = new object();
        private readonly GameThreadCommandQueue _gameThreadCommands;
        private readonly int _processId = Process.GetCurrentProcess().Id;
        private readonly string _processName = Process.GetCurrentProcess().ProcessName;
        private readonly string _hostName = Environment.MachineName;
        private readonly string _hostId;
        private readonly string _uniqueName;
        private readonly string _pluginVersion;
        private readonly AgentOptions _options;
        private readonly ConcurrentQueue<DeathEventSnapshot> _deathQueue = new ConcurrentQueue<DeathEventSnapshot>();
        private readonly object _chatSync = new object();
        private readonly Queue<ChatMessageSnapshot> _recentChat = new Queue<ChatMessageSnapshot>();
        private readonly object _saveSync = new object();
        private MyMultiplayerBase _chatSource;
        private long _lastChatTimestampTicksUtc;
        private string _worldSavePath = string.Empty;
        private bool _worldSaveStateLoaded;
        private bool _lastSaveInProgress;
        private DateTimeOffset? _lastWorldSaveUtc;
        private long? _lastWorldSaveElapsedGameTicks;
        private long _lastWorkingSetBytes;
        private TimeSpan _lastProcessCpuTime;
        private DateTime _lastProcessCpuSampleUtc = DateTime.MinValue;
        private float _lastProcessCpuLoadPercent;
        private DateTime _lastSnapshotUtc = DateTime.MinValue;
        private readonly string _clusterProcessIdentity = Guid.NewGuid().ToString("N");
        private AgentHello _latestHello;
        private readonly PluginConfigUpdates _pluginConfigUpdates = new PluginConfigUpdates();
        private AgentSnapshot _latestSnapshot;
        private readonly MetricsBacklog _metricsBacklog = new MetricsBacklog();
        private volatile bool _quasarRequestedStop;
        private readonly ClusterChatRelay _clusterChat = new ClusterChatRelay();
        private readonly PlayerAccessEnforcement _playerAccess;

        /// <summary>
        /// True once Quasar itself asked this server to stop (via a
        /// <see cref="ServerCommandType.StopServer"/> command). Used to tell an
        /// admin-issued in-game stop apart from a Quasar-initiated one when the
        /// Magnetar host raises its termination event.
        /// </summary>
        public bool QuasarRequestedStop => _quasarRequestedStop;

        public GameBridge(object gameServer, AgentOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _hostId = (Environment.GetEnvironmentVariable("MAGNETAR_HOST_ID") ?? _hostName)
                .Trim()
                .ToLowerInvariant();
            _uniqueName = (Environment.GetEnvironmentVariable("QUASAR_UNIQUE_NAME")
                    ?? $"unmanaged-{_hostId}-{_processId}")
                .Trim();
            _pluginVersion = GetAgentVersion();
            _gameThreadCommands = new GameThreadCommandQueue(
                ExecuteCommandOnGameThread,
                (command, success, message) => CreateResult(command, success, message),
                message => Console.WriteLine("[Quasar.Agent] " + message));
            if (!_options.ClusterMode)
            {
                try { _playerAccess = new PlayerAccessEnforcement(_uniqueName); }
                catch (Exception error)
                {
                    Console.WriteLine("Quasar player access recovery failed; refusing to start with unknown access state: " + error.Message);
                    Environment.Exit(1);
                    throw;
                }
            }
            MySession.OnSaved += OnWorldSaved;
        }

        public void Dispose()
        {
            MySession.OnSaved -= OnWorldSaved;
            _clusterChat.Dispose();
            _playerAccess?.Dispose();
            if (_chatSource != null)
                _chatSource.ChatMessageReceived -= OnChatMessageReceived;
        }

        private static string GetAgentVersion()
        {
            var assembly = typeof(AdminPlugin).Assembly;
            return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? string.Empty;
        }

        public void Update()
        {
            AgentProfiler.MarkGameThread();
            _gameThreadCommands.Drain();
            AgentProfiler.Update();
            RefreshChatSubscription();
            if (_options.ClusterMode) _clusterChat.Update();
            else _playerAccess?.Update();

            if ((DateTime.UtcNow - _lastSnapshotUtc) < SnapshotInterval)
                return;

            _lastSnapshotUtc = DateTime.UtcNow;
            RefreshSnapshotOnGameThread();
        }

        public AgentHello GetHello()
        {
            lock (_sync)
            {
                return _latestHello ?? BuildHello();
            }
        }

        public AgentSnapshot GetSnapshot()
        {
            lock (_sync)
            {
                return _latestSnapshot ?? BuildSnapshot();
            }
        }

        /// <summary>The chart metrics recorded before <paramref name="current"/>, for the first snapshot of a connection.</summary>
        public List<MetricsBacklogEntry> GetMetricsBacklog(AgentSnapshot current) => _metricsBacklog.Before(current);

        public Task<ServerCommandResult> ExecuteCommandAsync(ServerCommandEnvelope command, CancellationToken cancellationToken)
        {
            if (command == null)
                throw new ArgumentNullException(nameof(command));

            if (!_options.AllowsCommand(command.CommandType))
                return Task.FromResult(CreateResult(command, false,
                    "Cluster nodes reject agent-local save and stop commands; use the Gateway cluster API."));

            if (_options.ClusterMode && ClusterChatRelay.Handles(command.CommandType))
                return _clusterChat.SendAsync(command, cancellationToken);

            if (command.CommandType == ServerCommandType.PluginRequest)
                return ExecuteCompanionPluginRequestAsync(command, cancellationToken);

            var game = MySandboxGame.Static;
            if (game == null)
            {
                if (command.CommandType == ServerCommandType.SetProfilerMode)
                    return Task.FromResult(SetProfilerMode(command));

                if (command.CommandType == ServerCommandType.StopServer)
                {
                    LogLifecycleStop(command);
                    _quasarRequestedStop = true;
                    ServerControl.SaveAndQuit();
                    return Task.FromResult(CreateResult(command, true, "Server shutdown requested."));
                }

                return Task.FromResult(CreateResult(command, false, "Game server not available."));
            }

            return _gameThreadCommands.Enqueue(command, cancellationToken);
        }

        private async Task<ServerCommandResult> ExecuteCompanionPluginRequestAsync(ServerCommandEnvelope command, CancellationToken cancellationToken)
        {
            var request = DeserializePayload<CompanionPluginRequest>(command.Payload);
            if (request == null)
                return CreateResult(command, false, "Companion plugin request is missing.");
            if (string.IsNullOrWhiteSpace(request.PluginId))
                return CreateResult(command, false, "Companion plugin id is missing.");
            if (string.IsNullOrWhiteSpace(request.Operation))
                return CreateResult(command, false, "Companion plugin operation is missing.");
            if (string.Equals(request.Operation, ConfigLookupRequest.Operation, StringComparison.Ordinal))
                return ExecuteConfigLookup(command, request);

            var handler = ResolveCompanionHandler(request.PluginId);
            if (handler == null)
                return CreateResult(command, false, $"Companion plugin '{request.PluginId}' is not loaded or does not expose a Quasar handler.");

            CompanionPluginResponse response;
            try
            {
                response = await handler.HandleQuasarCompanionRequestAsync(request, cancellationToken).ConfigureAwait(false)
                           ?? new CompanionPluginResponse
                           {
                               CorrelationId = request.CorrelationId,
                               Success = false,
                               Error = "Companion plugin returned no response.",
                           };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The connection is closing; there is nobody left to answer.
                throw;
            }
            catch (Exception exception)
            {
                // Includes a plugin's own timeout or cancellation: that fails this request only,
                // it must not take down the agent's connection to Quasar.
                response = new CompanionPluginResponse
                {
                    CorrelationId = request.CorrelationId,
                    Success = false,
                    Error = exception.Message,
                };
            }

            if (string.IsNullOrWhiteSpace(response.CorrelationId))
                response.CorrelationId = request.CorrelationId;

            var message = response.Success
                ? "Companion plugin response returned."
                : FirstNonEmpty(response.Error, "Companion plugin request failed.");
            return CreateResult(command, response.Success, message, SerializePayload(response));
        }

        // Older Magnetar releases ship a PluginSdk without config lookups, so it is found by reflection.
        private static readonly MethodInfo ConfigLookupQueryJson = typeof(ConfigStorage).Assembly
            .GetType("PluginSdk.Config.ConfigLookups")
            ?.GetMethod("QueryJson", BindingFlags.Public | BindingFlags.Static, null,
                new[] { typeof(Type), typeof(string), typeof(string), typeof(int) }, null);

        /// <summary>
        /// Answers a search on a <c>[Lookup]</c> config field from the plugin's
        /// <c>ConfigLookups</c> handler. Runs on the agent's request task, off the game
        /// thread; the SDK requires lookup handlers to be thread-safe.
        /// </summary>
        private ServerCommandResult ExecuteConfigLookup(ServerCommandEnvelope command, CompanionPluginRequest request)
        {
            var response = new CompanionPluginResponse { CorrelationId = request.CorrelationId };
            try
            {
                if (ConfigLookupQueryJson == null)
                    throw new InvalidOperationException("This server's Magnetar does not support config lookups yet.");

                var lookup = DeserializePayload<ConfigLookupRequest>(request.PayloadJson)
                             ?? throw new InvalidOperationException("Config lookup request is missing.");
                if (string.IsNullOrWhiteSpace(lookup.Source))
                    throw new InvalidOperationException("Config lookup source is missing.");

                var provider = EnumerateConfigProviders()
                                   .FirstOrDefault(p => string.Equals(p.PluginId, request.PluginId, StringComparison.OrdinalIgnoreCase))
                               ?? throw new InvalidOperationException($"Plugin '{request.PluginId}' has no configuration.");
                var configType = provider.FindConfigType(lookup.ConfigType)
                                 ?? throw new InvalidOperationException($"Plugin '{request.PluginId}' has no PluginSdk configuration for lookups.");

                response.PayloadJson = (string)ConfigLookupQueryJson.Invoke(null,
                    new object[] { configType, lookup.Source, lookup.Query ?? string.Empty, lookup.Limit });
                response.Success = true;
            }
            catch (Exception exception)
            {
                // A handler's own exception arrives wrapped by the reflective call.
                response.Error = (exception as TargetInvocationException)?.InnerException?.Message ?? exception.Message;
            }

            return CreateResult(command, response.Success,
                response.Success ? "Config lookup returned." : FirstNonEmpty(response.Error, "Config lookup failed."),
                SerializePayload(response));
        }

        private void RefreshSnapshotOnGameThread()
        {
            lock (_sync)
            {
                _latestHello = BuildHello();
                _latestSnapshot = BuildSnapshot(_latestHello);
                _metricsBacklog.Record(_latestSnapshot);
            }
        }

        private AgentHello BuildHello()
        {
            var session = MySession.Static;
            var serverName = GetServerName(session);
            var worldName = GetWorldName(session);
            var serverId = _uniqueName;
            _options.RefreshClusterIdentity(_processId);
            var agentId = _options.ClusterMode ? $"{serverId}:{_clusterProcessIdentity}" : $"{serverId}:{_processId}";

            return new AgentHello
            {
                UniqueName = _uniqueName,
                AgentId = agentId,
                HostId = _hostId,
                HostName = _hostName,
                ServerId = serverId,
                ServerName = serverName,
                WorldName = worldName,
                ClusterMode = _options.ClusterMode,
                ClusterId = _options.ClusterId,
                ClusterNodeId = _options.ClusterNodeId,
                ClusterNodeRole = _options.ClusterNodeRole,
                ClusterSlot = _options.ClusterSlot,
                ClusterLaunchAttempt = _options.ClusterLaunchAttempt,
                ClusterEpoch = _options.ClusterEpoch,
                DeploymentRevision = _options.DeploymentRevision,
                ReadinessVerified = _options.ReadinessVerified,
                DeploymentFailure = _options.DeploymentFailure,
                PluginId = "quasar-agent",
                PluginVersion = _pluginVersion,
                PlayerAccessVersion = _playerAccess?.Ready == true ? PlayerAccessSnapshot.ProtocolVersion : 0,
                ProcessId = _processId,
                ProcessName = _processName,
                GameVersion = session?.AppVersionFromSave.ToString() ?? string.Empty,
                ConnectedAtUtc = DateTimeOffset.UtcNow,
            };
        }

        private AgentSnapshot BuildSnapshot(AgentHello hello = null)
        {
            hello ??= BuildHello();
            var session = MySession.Static;
            var telemetryPaused = ClusterTelemetryGate.IsPaused(_options);

            return new AgentSnapshot
            {
                UniqueName = hello.UniqueName,
                AgentId = hello.AgentId,
                HostId = hello.HostId,
                HostName = hello.HostName,
                ServerId = hello.ServerId,
                ServerName = hello.ServerName,
                WorldName = hello.WorldName,
                ClusterMode = hello.ClusterMode,
                ClusterChatReady = hello.ClusterMode && _clusterChat.IsReady,
                PlayerCommandsReady = PlayerCommands.Registered,
                ClusterId = hello.ClusterId,
                ClusterNodeId = hello.ClusterNodeId,
                ClusterNodeRole = hello.ClusterNodeRole,
                ClusterSlot = hello.ClusterSlot,
                ClusterEpoch = hello.ClusterEpoch,
                DeploymentRevision = hello.DeploymentRevision,
                ReadinessVerified = hello.ReadinessVerified,
                DeploymentFailure = hello.DeploymentFailure,
                IsRunning = session != null && session.Ready,
                CapturedAtUtc = DateTimeOffset.UtcNow,
                Metrics = BuildMetrics(session),
                TelemetryPaused = telemetryPaused,
                ProfilerMode = AgentProfiler.Mode.ToString(),
                Profiler = telemetryPaused ? null : AgentProfiler.GetLatestSnapshot(),
                PluginStats = telemetryPaused ? null : PluginStatsCollector.Collect(),
                Players = GetPlayers(session),
                HiddenPlayerSteamIds = GetHiddenPlayerSteamIds(session),
                HiddenPlayerIdentityIds = GetHiddenPlayerIdentityIds(session),
                KickedPlayers = GetKickedPlayers(session),
                RecentChat = GetRecentChat(),
                ChatCommands = GetChatCommands(),
                RecentDeaths = GetRecentDeaths(),
                Plugins = GetPlugins(),
            };
        }

        public void RecordDeath(DeathEventSnapshot death)
        {
            if (death == null)
                return;

            _deathQueue.Enqueue(death);
            while (_deathQueue.Count > 50)
                _deathQueue.TryDequeue(out _);
        }

        /// <summary>
        /// Collects the configuration of every loaded plugin that implements
        /// <see cref="IQuasarConfigProvider"/>. Each entry carries the full
        /// <c>SaveJson</c> envelope (schema + defaults + values). Reading is a
        /// pure serialization of the config POCO, so it runs off the game
        /// thread for responsiveness.
        /// </summary>
        public PluginConfigSnapshot GetPluginConfigs()
        {
            var snapshot = new PluginConfigSnapshot
            {
                AgentId = GetHello().AgentId,
                RunId = _pluginConfigUpdates.RunId,
                // Read before the plugins: Magnetar loads the world after every plugin's Init.
                Complete = MySession.Static != null,
            };

            foreach (var provider in EnumerateConfigProviders())
            {
                string pluginId;
                string displayName;
                string json;
                PluginConfigurationData[] additional;
                try
                {
                    pluginId = provider.PluginId ?? string.Empty;
                    displayName = provider.DisplayName ?? provider.PluginId ?? string.Empty;
                    json = provider.GetConfigJson();
                    additional = provider.GetAdditionalConfigurations();
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"[Quasar.Agent] Failed reading plugin config from {provider.DisplayName}: {exception.Message}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(json))
                    continue;

                snapshot.Plugins.Add(new PluginConfigData
                {
                    PluginId = pluginId,
                    DisplayName = displayName,
                    ConfigType = provider.ConfigType,
                    ConfigJson = json,
                    ReadOnly = provider.ReadOnly,
                    AdditionalConfigurations = additional,
                });
            }

            return snapshot;
        }

        /// <summary>
        /// Applies a values document to the plugin the request names, once per request ID. The apply is
        /// marshalled onto the game thread because it mutates live config state observed by game logic.
        /// </summary>
        public Task<PluginConfigUpdateResult> ApplyPluginConfigAsync(PluginConfigUpdateRequest request)
        {
            if (_options.ClusterMode)
                throw new InvalidOperationException("Cluster plugin configuration must be activated for the whole cluster.");
            return _pluginConfigUpdates.Apply(request, StartPluginConfigUpdate);
        }

        private static Task<PluginConfigUpdateResult> StartPluginConfigUpdate(PluginConfigUpdateRequest request)
        {
            var pluginId = request.PluginId;

            PluginConfigUpdateResult Result(string error) => new PluginConfigUpdateResult
            {
                RequestId = request.RequestId,
                PluginId = pluginId,
                Success = error == null,
                Message = error ?? string.Empty,
            };

            ConfigProviderAdapter provider = null;
            foreach (var candidate in EnumerateConfigProviders())
            {
                if (string.Equals(candidate.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                {
                    provider = candidate;
                    break;
                }
            }

            if (provider == null)
            {
                Console.Error.WriteLine($"[Quasar.Agent] No plugin config provider matched id '{pluginId}'.");
                return Task.FromResult(Result("The plugin is not loaded or has no configuration."));
            }

            if (provider.ReadOnly)
                return Task.FromResult(Result(ConfigProviderAdapter.ReadOnlyMessage));

            var completion = new TaskCompletionSource<PluginConfigUpdateResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Apply()
            {
                try
                {
                    provider.ApplyConfigJson(request.ValuesJson ?? string.Empty);
                    completion.TrySetResult(Result(null));
                }
                catch (Exception exception)
                {
                    var cause = exception.GetBaseException();
                    Console.Error.WriteLine($"[Quasar.Agent] Failed applying plugin config to '{pluginId}': {cause.Message}");
                    // The text of a plugin's exception can quote a value, so only its type leaves the server.
                    completion.TrySetResult(Result($"The plugin rejected the values ({cause.GetType().Name}). The server console has the details."));
                }
            }

            var game = MySandboxGame.Static;
            if (game == null)
                Apply();
            else
                game.Invoke(Apply, "Quasar.Agent:ApplyPluginConfig");

            return completion.Task;
        }

        private static IEnumerable<ConfigProviderAdapter> EnumerateConfigProviders()
        {
            foreach (var loaded in EnumeratePlugins())
            {
                var plugin = loaded.Plugin;
                if (plugin is IQuasarConfigProvider provider)
                {
                    yield return ConfigProviderAdapter.ForExplicit(loaded, provider);
                    continue;
                }

                var sdkProvider = ConfigProviderAdapter.TryCreateForSdkConfig(loaded);
                if (sdkProvider != null)
                    yield return sdkProvider;
            }
        }

        private static IQuasarCompanionRequestHandler ResolveCompanionHandler(string pluginId)
        {
            foreach (var loaded in EnumeratePlugins())
            {
                var handler = CompanionHandlers.Find(loaded.Plugin, loaded.PluginId, pluginId);
                if (handler != null)
                    return handler;
            }

            return null;
        }

        private static IEnumerable<LoadedPlugin> EnumeratePlugins()
        {
            List<IPlugin> roots;
            try
            {
                roots = MyPlugins.Plugins.Where(plugin => plugin != null).ToList();
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"[Quasar.Agent] Failed enumerating plugins: {exception.Message}");
                yield break;
            }

            var seen = new HashSet<IPlugin>();
            foreach (var plugin in roots)
            {
                if (seen.Add(plugin))
                    yield return LoadedPlugin.FromPlugin(plugin);

                foreach (var child in EnumerateChildPlugins(plugin))
                {
                    if (child.Plugin != null && seen.Add(child.Plugin))
                        yield return child;
                }
            }
        }

        private static IEnumerable<LoadedPlugin> EnumerateChildPlugins(IPlugin plugin)
        {
            var pluginType = plugin.GetType();
            if (!string.Equals(pluginType.FullName, "Pulsar.Legacy.Loader.PluginLoader", StringComparison.Ordinal))
                yield break;

            IEnumerable servers = null;
            try
            {
                servers = pluginType
                    .GetProperty("Plugins", BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(plugin) as IEnumerable;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"[Quasar.Agent] Failed reading Pulsar plugin list: {exception.Message}");
            }

            if (servers == null)
                yield break;

            foreach (var server in servers)
            {
                var child = TryCreateLoadedPluginFromServer(server);
                if (child != null)
                    yield return child;
            }
        }

        private static LoadedPlugin TryCreateLoadedPluginFromServer(object server)
        {
            if (server == null)
                return null;

            try
            {
                var serverType = server.GetType();
                var plugin = serverType
                    .GetField("plugin", BindingFlags.NonPublic | BindingFlags.Instance)
                    ?.GetValue(server) as IPlugin;
                if (plugin == null)
                    return null;

                var pluginId = serverType
                    .GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(server) as string;
                var displayName = serverType
                    .GetProperty("FriendlyName", BindingFlags.Public | BindingFlags.Instance)
                    ?.GetValue(server) as string;

                return LoadedPlugin.FromPlugin(plugin, pluginId, displayName);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"[Quasar.Agent] Failed reading Pulsar plugin server: {exception.Message}");
                return null;
            }
        }

        private sealed class LoadedPlugin
        {
            public IPlugin Plugin { get; private set; }

            public string PluginId { get; private set; }

            public string DisplayName { get; private set; }

            public static LoadedPlugin FromPlugin(IPlugin plugin, string pluginId = null, string displayName = null)
            {
                var assemblyName = plugin.GetType().Assembly.GetName().Name ?? plugin.GetType().Name;
                return new LoadedPlugin
                {
                    Plugin = plugin,
                    PluginId = string.IsNullOrWhiteSpace(pluginId) ? assemblyName : pluginId.Trim(),
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? assemblyName : displayName.Trim(),
                };
            }
        }

        private sealed class ConfigProviderAdapter
        {
            private static readonly MethodInfo SaveJsonMethod = typeof(ConfigStorage)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(method => method.Name == nameof(ConfigStorage.SaveJson)
                                  && method.IsGenericMethodDefinition);

            private static readonly MethodInfo LoadJsonMethod = typeof(ConfigStorage)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(method => method.Name == nameof(ConfigStorage.LoadJson)
                                  && method.IsGenericMethodDefinition);

            // Reflective lookup preserves support for SDK releases predating tracked configs.
            private static readonly MethodInfo GetLoadedConfigurationsMethod = typeof(ConfigStorage)
                .GetMethod("GetLoadedConfigurations", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(Assembly) }, null);

            private readonly IQuasarConfigProvider _explicitProvider;
            private readonly PluginConfig _sdkConfig;
            private readonly PluginConfig[] _additionalConfigs;
            private readonly bool _canConvert;
            private readonly bool _hasPublicConfig;

            private ConfigProviderAdapter(
                string pluginId,
                string displayName,
                IQuasarConfigProvider explicitProvider,
                PluginConfig sdkConfig,
                PluginConfig[] additionalConfigs = null,
                bool canConvert = true,
                bool hasPublicConfig = true)
            {
                PluginId = pluginId;
                DisplayName = displayName;
                _explicitProvider = explicitProvider;
                _sdkConfig = sdkConfig;
                _additionalConfigs = additionalConfigs ?? Array.Empty<PluginConfig>();
                _canConvert = canConvert;
                _hasPublicConfig = hasPublicConfig;
            }

            public string PluginId { get; }
            public string DisplayName { get; }
            public bool ReadOnly => _explicitProvider == null && !_hasPublicConfig;
            public const string ReadOnlyMessage =
                "SDK-tracked configuration is read-only here. Edit its plugin-owned settings directly, or prepare cluster configuration.";
            // Explicit providers may serialize a different envelope; never infer an SDK type.
            public string ConfigType => _explicitProvider == null && _canConvert ? _sdkConfig.GetType().FullName : string.Empty;

            public static ConfigProviderAdapter ForExplicit(LoadedPlugin loaded, IQuasarConfigProvider provider)
            {
                return new ConfigProviderAdapter(
                    string.IsNullOrWhiteSpace(provider.PluginId) ? loaded.PluginId : provider.PluginId,
                    loaded.DisplayName,
                    provider,
                    null);
            }

            public static ConfigProviderAdapter TryCreateForSdkConfig(LoadedPlugin loaded)
            {
                var publicConfigs = GetPublicSdkConfigs(loaded.Plugin).ToArray();
                var tracked = GetLoadedConfigurationsMethod?.Invoke(null, new object[] { loaded.Plugin.GetType().Assembly })
                    as IEnumerable<PluginConfig> ?? Array.Empty<PluginConfig>();
                var groups = publicConfigs.Concat(tracked).GroupBy(config => config.GetType().FullName, StringComparer.Ordinal).ToArray();
                var configs = groups.Select(group => group.First()).ToArray();
                // A private-only type with different live copies has no provable source of truth.
                // Keep the ordinary editor available, but block automatic conversion of this snapshot.
                bool canConvert = groups.All(group => publicConfigs.Any(config => config.GetType().FullName == group.Key)
                    || group.Select(SerializeConfig).Distinct(StringComparer.Ordinal).Take(2).Count() <= 1);
                if (configs.Length == 0)
                    return null;

                return new ConfigProviderAdapter(
                    loaded.PluginId,
                    loaded.DisplayName,
                    null,
                    configs[0], configs.Skip(1).ToArray(), canConvert, publicConfigs.Length > 0);
            }

            /// <summary>
            /// The SDK config type named <paramref name="configType"/> (its full name), or the main
            /// config's type when it is empty. <c>null</c> for explicit providers, which have no SDK type.
            /// </summary>
            public Type FindConfigType(string configType)
            {
                if (_explicitProvider != null || _sdkConfig == null)
                    return null;
                if (string.IsNullOrWhiteSpace(configType))
                    return _sdkConfig.GetType();
                return new[] { _sdkConfig }.Concat(_additionalConfigs)
                    .Select(config => config.GetType())
                    .FirstOrDefault(type => string.Equals(type.FullName, configType, StringComparison.Ordinal));
            }

            public PluginConfigurationData[] GetAdditionalConfigurations() => _additionalConfigs
                .Select(config => new PluginConfigurationData { ConfigType = config.GetType().FullName,
                    ConfigJson = SerializeConfig(config) }).ToArray();

            private static string SerializeConfig(PluginConfig config) => (string)SaveJsonMethod
                .MakeGenericMethod(config.GetType()).Invoke(null, new object[] { config });

            public string GetConfigJson()
            {
                if (_explicitProvider != null)
                    return _explicitProvider.GetConfigJson();

                return SerializeConfig(_sdkConfig);
            }

            public void ApplyConfigJson(string json)
            {
                if (_explicitProvider != null)
                {
                    _explicitProvider.ApplyConfigJson(json);
                    return;
                }

                if (!_hasPublicConfig)
                    throw new InvalidOperationException(ReadOnlyMessage);

                var updated = (PluginConfig)LoadJsonMethod
                    .MakeGenericMethod(_sdkConfig.GetType())
                    .Invoke(null, new object[] { json ?? string.Empty });

                foreach (var property in GetOptionProperties(_sdkConfig.GetType()))
                    property.SetValue(_sdkConfig, property.GetValue(updated));
            }

            private static IEnumerable<PluginConfig> GetPublicSdkConfigs(IPlugin plugin)
            {
                // Existing public primary stays first so standalone editing keeps its target.
                return plugin.GetType()
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.CanRead
                                       && property.GetIndexParameters().Length == 0
                                       && typeof(PluginConfig).IsAssignableFrom(property.PropertyType))
                    .OrderByDescending(property => string.Equals(property.Name, "PluginConfig", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(property => property.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(property => property.GetValue(plugin) as PluginConfig)
                    .Where(config => config != null);
            }

            private static IEnumerable<PropertyInfo> GetOptionProperties(Type configType)
            {
                return configType
                    .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(property => property.CanRead
                                       && property.CanWrite
                                       && property.GetCustomAttribute<ConfigOptionAttribute>(inherit: true) != null);
            }
        }

        private ServerMetrics BuildMetrics(MySession session)
        {
            var process = Process.GetCurrentProcess();
            var processCpuLoadPercent = GetProcessCpuLoadPercent(process);
            _lastWorkingSetBytes = process.WorkingSet64;

            if (session == null)
            {
                return new ServerMetrics
                {
                    ServerCpuLoadPercent = processCpuLoadPercent,
                    MemoryWorkingSetMb = _lastWorkingSetBytes >> 20,
                    UptimeSeconds = (int)_uptime.Elapsed.TotalSeconds,
                    PluginsLoaded = GetPlugins().Count,
                };
            }

            var usedPcu = 0;
            if (session.BlockLimitsEnabled != MyBlockLimitsEnabledEnum.GLOBALLY)
                usedPcu = session.SessionBlockLimits?.PCUBuilt ?? 0;
            else
                usedPcu = session.GlobalBlockLimits?.PCUBuilt ?? 0;

            var isSaveInProgress = session.IsSaveInProgress || MyAsyncSaving.InProgress;
            var worldSaveTelemetry = GetWorldSaveTelemetry(session, isSaveInProgress);
            int? activeGridCount = null;
            int? activeEntityCount = null;
            int? totalBlockCount = null;
            int? floatingObjectCount = null;
            var gridPcu = 0;

            if (session.Ready)
            {
                try
                {
                    var entities = MyEntities.GetEntities();
                    activeEntityCount = entities?.Count ?? 0;
                    if (entities != null)
                    {
                        var grids = entities.OfType<MyCubeGrid>().ToList();
                        activeGridCount = grids.Count;
                        totalBlockCount = grids.Sum(grid => Math.Max(0, grid.BlocksCount));
                        gridPcu = grids.Sum(grid => Math.Max(0, grid.BlocksPCU));
                        floatingObjectCount = entities.OfType<MyFloatingObject>().Count();
                    }
                    else
                    {
                        activeGridCount = 0;
                        totalBlockCount = 0;
                        floatingObjectCount = 0;
                    }
                }
                catch
                {
                    activeGridCount = null;
                    activeEntityCount = null;
                    totalBlockCount = null;
                    floatingObjectCount = null;
                }
            }

            return new ServerMetrics
            {
                PlayersOnline = GetOnlinePlayerCount(session),
                MaxPlayers = session.Settings.MaxPlayers,
                SimulationFrameCounter = MySandboxGame.Static?.SimulationFrameCounter ?? 0,
                SimSpeed = Sync.ServerSimulationRatio,
                SimCpuLoadPercent = (float)Math.Round(Sync.ServerCPULoad, 1),
                ServerCpuLoadPercent = processCpuLoadPercent,
                IsSaveInProgress = isSaveInProgress,
                LastWorldSaveUtc = worldSaveTelemetry.LastWorldSaveUtc,
                UnsavedGameTimeSeconds = worldSaveTelemetry.UnsavedGameTimeSeconds,
                UsedPcu = usedPcu > 0 ? usedPcu : gridPcu,
                TotalPcu = session.Settings.TotalPCU,
                MemoryWorkingSetMb = _lastWorkingSetBytes >> 20,
                ActiveGridCount = activeGridCount,
                ActiveEntityCount = activeEntityCount,
                TotalBlockCount = totalBlockCount,
                FloatingObjectCount = floatingObjectCount,
                UptimeSeconds = (int)_uptime.Elapsed.TotalSeconds,
                ModsLoaded = session.Mods?.Count ?? 0,
                PluginsLoaded = GetPlugins().Count,
            };
        }

        private void OnWorldSaved(bool success, string sessionPath)
        {
            if (!success)
                return;

            var session = MySession.Static;
            var normalizedPath = NormalizeSessionPath(!string.IsNullOrWhiteSpace(sessionPath)
                ? sessionPath
                : session?.CurrentPath);
            long? elapsedGameTicks = session == null ? (long?)null : session.ElapsedGameTime.Ticks;

            lock (_saveSync)
            {
                _worldSavePath = normalizedPath;
                _worldSaveStateLoaded = true;
                _lastWorldSaveUtc = DateTimeOffset.UtcNow;
                _lastWorldSaveElapsedGameTicks = elapsedGameTicks;
            }
        }

        private WorldSaveTelemetry GetWorldSaveTelemetry(MySession session, bool isSaveInProgress)
        {
            var sessionPath = NormalizeSessionPath(session?.CurrentPath);
            ObserveSaveProgress(sessionPath, isSaveInProgress);
            EnsureWorldSaveStateLoaded(sessionPath);

            DateTimeOffset? lastWorldSaveUtc;
            long? lastWorldSaveElapsedGameTicks;
            lock (_saveSync)
            {
                lastWorldSaveUtc = _lastWorldSaveUtc;
                lastWorldSaveElapsedGameTicks = _lastWorldSaveElapsedGameTicks;
            }

            long? unsavedGameTimeSeconds = null;
            if (session != null && lastWorldSaveElapsedGameTicks.HasValue)
            {
                var unsavedTicks = session.ElapsedGameTime.Ticks - lastWorldSaveElapsedGameTicks.Value;
                unsavedGameTimeSeconds = Math.Max(0, unsavedTicks / TimeSpan.TicksPerSecond);
            }

            return new WorldSaveTelemetry
            {
                LastWorldSaveUtc = lastWorldSaveUtc,
                UnsavedGameTimeSeconds = unsavedGameTimeSeconds,
            };
        }

        private void ObserveSaveProgress(string sessionPath, bool isSaveInProgress)
        {
            lock (_saveSync)
            {
                if (_lastSaveInProgress && !isSaveInProgress && !string.IsNullOrWhiteSpace(sessionPath))
                {
                    _worldSaveStateLoaded = false;
                    _lastWorldSaveUtc = null;
                    _lastWorldSaveElapsedGameTicks = null;
                }

                _lastSaveInProgress = isSaveInProgress;
            }
        }

        private void EnsureWorldSaveStateLoaded(string sessionPath)
        {
            var shouldLoad = false;
            lock (_saveSync)
            {
                if (!string.Equals(_worldSavePath, sessionPath, StringComparison.Ordinal))
                {
                    _worldSavePath = sessionPath;
                    _worldSaveStateLoaded = false;
                    _lastWorldSaveUtc = null;
                    _lastWorldSaveElapsedGameTicks = null;
                }

                shouldLoad = !_worldSaveStateLoaded && !string.IsNullOrWhiteSpace(sessionPath);
            }

            if (!shouldLoad)
                return;

            var checkpoint = TryLoadWorldSaveCheckpoint(sessionPath);
            lock (_saveSync)
            {
                if (!string.Equals(_worldSavePath, sessionPath, StringComparison.Ordinal))
                    return;

                _worldSaveStateLoaded = true;
                _lastWorldSaveUtc = checkpoint?.LastWorldSaveUtc;
                _lastWorldSaveElapsedGameTicks = checkpoint?.LastWorldSaveElapsedGameTicks;
            }
        }

        private static WorldSaveCheckpoint TryLoadWorldSaveCheckpoint(string sessionPath)
        {
            try
            {
                var checkpoint = MyLocalCache.LoadCheckpoint(sessionPath, out _);
                var lastWorldSaveUtc = NormalizeSaveTime(checkpoint?.LastSaveTime ?? default);

                return new WorldSaveCheckpoint
                {
                    LastWorldSaveUtc = lastWorldSaveUtc,
                    LastWorldSaveElapsedGameTicks = lastWorldSaveUtc.HasValue
                        ? checkpoint?.ElapsedGameTime
                        : null,
                };
            }
            catch
            {
                return null;
            }
        }

        private static DateTimeOffset? NormalizeSaveTime(DateTime saveTime)
        {
            if (saveTime == default)
                return null;

            if (saveTime.Kind == DateTimeKind.Unspecified)
                saveTime = DateTime.SpecifyKind(saveTime, DateTimeKind.Local);

            return new DateTimeOffset(saveTime).ToUniversalTime();
        }

        private static string NormalizeSessionPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            var trimmed = path.Trim();
            if (trimmed.EndsWith(".sbc", StringComparison.OrdinalIgnoreCase))
                trimmed = Path.GetDirectoryName(trimmed) ?? string.Empty;

            if (string.IsNullOrWhiteSpace(trimmed))
                return string.Empty;

            try
            {
                return Path.GetFullPath(trimmed);
            }
            catch
            {
                return trimmed;
            }
        }

        private float GetProcessCpuLoadPercent(Process process)
        {
            var now = DateTime.UtcNow;
            var processCpuTime = process.TotalProcessorTime;

            if (_lastProcessCpuSampleUtc == DateTime.MinValue)
            {
                _lastProcessCpuSampleUtc = now;
                _lastProcessCpuTime = processCpuTime;
                return _lastProcessCpuLoadPercent;
            }

            var elapsedMs = (now - _lastProcessCpuSampleUtc).TotalMilliseconds;
            var cpuMs = (processCpuTime - _lastProcessCpuTime).TotalMilliseconds;
            _lastProcessCpuSampleUtc = now;
            _lastProcessCpuTime = processCpuTime;

            if (elapsedMs <= 0 || cpuMs < 0)
                return _lastProcessCpuLoadPercent;

            var cpuPercent = cpuMs / elapsedMs * 100d;
            if (double.IsNaN(cpuPercent) || double.IsInfinity(cpuPercent))
                return _lastProcessCpuLoadPercent;

            _lastProcessCpuLoadPercent = (float)Math.Round(Math.Max(0d, cpuPercent), 1);
            return _lastProcessCpuLoadPercent;
        }

        private List<PlayerSnapshot> GetPlayers(MySession session)
        {
            var result = new List<PlayerSnapshot>();
            if (session == null || !session.Ready)
                return result;

            try
            {
                foreach (var player in session.Players.GetOnlinePlayers())
                {
                    if (!IsHumanPlayer(session, player))
                        continue;

                    var steamId = (long)player.Id.SteamId;
                    var identityId = player.Identity?.IdentityId ?? 0;

                    result.Add(new PlayerSnapshot
                    {
                        SteamId = steamId,
                        IdentityId = identityId,
                        SerialId = player.Id.SerialId,
                        DisplayName = player.DisplayName ?? string.Empty,
                        PlatformDisplayName = player.PlatformDisplayName ?? string.Empty,
                        PlatformIcon = player.PlatformIcon ?? string.Empty,
                        GameAcronym = player.GameAcronym ?? string.Empty,
                        ServiceName = GetPlayerServiceName(player.Id.SteamId),
                        FactionTag = GetPlayerFaction(session, identityId),
                        PromoteLevel = session.GetUserPromoteLevel(player.Id.SteamId).ToString(),
                        IsAdmin = session.IsUserAdmin(player.Id.SteamId),
                        PingMs = 0,
                    });
                }
            }
            catch
            {
            }

            return result;
        }

        private static bool IsHumanPlayer(MySession session, MyPlayer player)
        {
            if (player == null || player.Id.SteamId == 0 || player.IsBot)
                return false;

            var identityId = player.Identity?.IdentityId ?? 0;
            return !IsNpcIdentity(session, identityId);
        }

        private static bool IsNpcIdentity(MySession session, long identityId)
        {
            return identityId != 0 &&
                   session?.Players != null &&
                   session.Players.IdentityIsNpc(identityId);
        }

        private static List<long> GetHiddenPlayerSteamIds(MySession session) =>
            GetHiddenPlayerIds(session, player => (long)player.Id.SteamId, id => id > 0);

        private static List<long> GetHiddenPlayerIdentityIds(MySession session) =>
            GetHiddenPlayerIds(session, player => player.Identity?.IdentityId ?? 0, id => id != 0);

        private static List<long> GetHiddenPlayerIds(MySession session, Func<MyPlayer, long> selectId, Predicate<long> shouldInclude)
        {
            var result = new HashSet<long>();
            if (session == null || !session.Ready)
                return result.ToList();

            try
            {
                foreach (var player in session.Players.GetOnlinePlayers())
                {
                    if (IsHumanPlayer(session, player))
                        continue;

                    var id = selectId(player);
                    if (shouldInclude(id))
                        result.Add(id);
                }
            }
            catch
            {
            }

            return result.ToList();
        }

        // Mirrors the game's own kick-cooldown bookkeeping (see MyKickedPlayersController in
        // VRage.Dedicated): the server keeps kicked SteamIds in MyMultiplayer.Static.KickedClients
        // mapped to the game-time they were kicked, and clears them KICK_TIMEOUT_MS later.
        private List<KickedPlayerSnapshot> GetKickedPlayers(MySession session)
        {
            var result = new List<KickedPlayerSnapshot>();
            var multiplayer = MyMultiplayer.Static;
            if (session == null || !session.Ready || multiplayer == null)
                return result;

            try
            {
                var now = MySandboxGame.TotalTimeInMilliseconds;
                foreach (var kicked in multiplayer.KickedClients)
                {
                    var remaining = kicked.Value + MyMultiplayerBase.KICK_TIMEOUT_MS - now;
                    if (remaining <= 0)
                        continue;

                    result.Add(new KickedPlayerSnapshot
                    {
                        SteamId = (long)kicked.Key,
                        DisplayName = session.Players.TryGetIdentityNameFromSteamId(kicked.Key) ?? string.Empty,
                        RemainingCooldownMs = remaining,
                    });
                }
            }
            catch
            {
            }

            return result;
        }

        private List<ChatMessageSnapshot> GetRecentChat()
        {
            lock (_chatSync)
            {
                return _recentChat.ToList();
            }
        }

        private void RefreshChatSubscription()
        {
            var multiplayer = MyMultiplayer.Static;
            if (ReferenceEquals(_chatSource, multiplayer))
                return;

            if (_chatSource != null)
                _chatSource.ChatMessageReceived -= OnChatMessageReceived;

            _chatSource = multiplayer;
            if (_chatSource != null)
                _chatSource.ChatMessageReceived += OnChatMessageReceived;
        }

        private void OnChatMessageReceived(
            ulong steamId,
            string content,
            ChatChannel channel,
            long targetId,
            ChatMessageCustomData? customData)
        {
            // Delivery callbacks may run once per recipient. Capture only the first matching
            // callback of the accepted server receive operation, using its original sender.
            if (!ChatCaptureScope.TryCapture(content, (byte)channel, targetId, out var source))
                return;

            steamId = source.Sender;
            var session = MySession.Static;
            var authorName = source.AuthorName;
            if (string.IsNullOrWhiteSpace(authorName) && !source.IsServerMessage)
                authorName = session?.Players?.TryGetIdentityNameFromSteamId(steamId) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(authorName) && !source.IsServerMessage)
                authorName = _chatSource?.GetMemberName(steamId) ?? string.Empty;

            var numericSteamId = (long)steamId;
            var isServerMessage = source.IsServerMessage || IsServerChatMessage(numericSteamId, authorName);
            var snapshot = new ChatMessageSnapshot
            {
                SteamId = numericSteamId,
                AuthorName = isServerMessage ? ServerChatAuthorName : authorName,
                Content = content ?? string.Empty,
                Channel = MapChatChannel(channel),
                TargetId = targetId,
                TargetName = channel == ChatChannel.Private
                    ? session?.Players?.TryGetIdentity(targetId)?.DisplayName ?? string.Empty
                    : string.Empty,
                FactionTag = channel == ChatChannel.Faction
                    ? session?.Factions?.TryGetFactionById(targetId)?.Tag ?? string.Empty
                    : string.Empty,
                IsServerMessage = isServerMessage,
                IsQuasarBroadcast = source.IsQuasarBroadcast && channel == ChatChannel.Global,
            };

            lock (_chatSync)
            {
                snapshot.TimestampTicksUtc = Math.Max(DateTime.UtcNow.Ticks, _lastChatTimestampTicksUtc + 1);
                _lastChatTimestampTicksUtc = snapshot.TimestampTicksUtc;
                _recentChat.Enqueue(snapshot);
                while (_recentChat.Count > 100)
                    _recentChat.Dequeue();
            }
        }

        private static ChatMessageChannel MapChatChannel(ChatChannel channel)
        {
            switch (channel)
            {
                case ChatChannel.Global:
                    return ChatMessageChannel.Global;
                case ChatChannel.GlobalScripted:
                    return ChatMessageChannel.GlobalScripted;
                case ChatChannel.Faction:
                    return ChatMessageChannel.Faction;
                case ChatChannel.Private:
                    return ChatMessageChannel.Whisper;
                case ChatChannel.ChatBot:
                    return ChatMessageChannel.ChatBot;
                case ChatChannel.BroadcastController:
                    return ChatMessageChannel.BroadcastController;
                default:
                    return ChatMessageChannel.Unknown;
            }
        }

        private static bool IsServerChatMessage(long steamId, string authorName)
        {
            if (steamId <= 0)
                return true;

            var normalizedAuthor = (authorName ?? string.Empty).Trim();
            return string.Equals(normalizedAuthor, "Good.bot", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(normalizedAuthor, ServerChatAuthorName, StringComparison.OrdinalIgnoreCase);
        }

        private List<PluginRuntimeInfo> GetPlugins()
        {
            var result = new List<PluginRuntimeInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var loaded in EnumeratePlugins())
            {
                AddPluginKeys(seen, loaded.PluginId);
                AddPluginKeys(seen, loaded.DisplayName);

                result.Add(new PluginRuntimeInfo
                {
                    PluginId = loaded.PluginId,
                    DisplayName = loaded.DisplayName,
                    Version = GetPluginVersion(loaded.Plugin),
                    IsLoaded = true,
                });
            }

            var pluginPaths = MySandboxGame.ConfigDedicated?.Plugins;
            if (pluginPaths == null)
                return result;

            foreach (var pluginPath in pluginPaths)
            {
                var declared = ResolveDeclaredPlugin(pluginPath);
                if (string.IsNullOrWhiteSpace(declared.PluginId) && string.IsNullOrWhiteSpace(declared.DisplayName))
                    continue;

                if (HasAnyPluginKey(seen, declared.Keys))
                    continue;

                result.Add(new PluginRuntimeInfo
                {
                    PluginId = declared.PluginId,
                    DisplayName = declared.DisplayName,
                    Version = string.Empty,
                    IsLoaded = false,
                });
            }

            return result;
        }

        private List<ChatCommandSnapshot> GetChatCommands()
        {
            var result = new List<ChatCommandSnapshot>();

            try
            {
                object registrar = ServerCommands.Registrar;
                if (registrar == null)
                    return result;

                object registry = GetFieldValue(registrar, "registry");
                if (registry == null)
                    return result;

                foreach (object root in EnumerateCommandRoots(registry))
                {
                    var prefix = GetStringProperty(root, "Prefix");
                    var title = GetStringProperty(root, "Title");
                    var ownerId = GetStringProperty(root, "OwnerId");

                    AddChatCommandSnapshot(result, GetPropertyValue(root, "Default"), prefix, title, ownerId);

                    var enumerateCommands = root.GetType().GetMethod(
                        "EnumerateCommands",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (enumerateCommands?.Invoke(root, null) is IEnumerable commands)
                    {
                        foreach (object command in commands)
                            AddChatCommandSnapshot(result, command, prefix, title, ownerId);
                    }
                }
            }
            catch
            {
            }

            return result
                .Where(command => !string.IsNullOrWhiteSpace(command.Text))
                .GroupBy(command => command.Text, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(command => command.Text, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static IEnumerable<object> EnumerateCommandRoots(object registry)
        {
            object roots = GetFieldValue(registry, "roots");
            if (roots is IDictionary dictionary)
            {
                foreach (object value in dictionary.Values)
                    yield return value;
            }
        }

        private static void AddChatCommandSnapshot(
            List<ChatCommandSnapshot> result,
            object command,
            string fallbackPrefix,
            string title,
            string fallbackOwnerId)
        {
            if (command == null)
                return;

            var prefix = GetStringProperty(command, "Prefix");
            if (string.IsNullOrWhiteSpace(prefix))
                prefix = fallbackPrefix;

            if (string.IsNullOrWhiteSpace(prefix))
                return;

            var segments = GetStringListProperty(command, "Path");
            var path = string.Join(" ", segments);
            var text = "!" + prefix + (path.Length == 0 ? string.Empty : " " + path);

            result.Add(new ChatCommandSnapshot
            {
                Text = text,
                Syntax = GetStringProperty(command, "Syntax"),
                Prefix = prefix,
                Path = path,
                Description = GetStringProperty(command, "Description"),
                HelpText = GetStringProperty(command, "HelpText"),
                Title = title,
                OwnerId = FirstNonEmpty(GetStringProperty(command, "OwnerId"), fallbackOwnerId),
                MinimumPromoteLevel = GetPropertyValue(command, "MinPromoteLevel")?.ToString() ?? string.Empty,
                PathSegments = segments,
            });
        }

        private static object GetFieldValue(object instance, string fieldName)
        {
            return instance.GetType()
                .GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(instance);
        }

        private static object GetPropertyValue(object instance, string propertyName)
        {
            return instance.GetType()
                .GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(instance, null);
        }

        private static string GetStringProperty(object instance, string propertyName)
        {
            return GetPropertyValue(instance, propertyName) as string ?? string.Empty;
        }

        private static List<string> GetStringListProperty(object instance, string propertyName)
        {
            var result = new List<string>();
            if (GetPropertyValue(instance, propertyName) is not IEnumerable values)
                return result;

            foreach (object value in values)
            {
                if (value is string text && !string.IsNullOrWhiteSpace(text))
                    result.Add(text);
            }

            return result;
        }

        private static string GetPluginVersion(IPlugin plugin)
        {
            try
            {
                var assembly = plugin.GetType().Assembly;
                return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? assembly.GetName().Version?.ToString()
                    ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static DeclaredPlugin ResolveDeclaredPlugin(string pluginPath)
        {
            var trimmed = pluginPath == null ? string.Empty : pluginPath.Trim();
            var fileStem = GetFileNameWithoutExtension(trimmed);
            var parentName = GetParentDirectoryName(trimmed);
            var keys = new List<string>();
            AddPluginKeys(keys, trimmed);

            var manifestId = string.Empty;
            var friendlyName = string.Empty;
            if (string.Equals(GetExtension(trimmed), ".xml", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(trimmed))
            {
                try
                {
                    var root = XDocument.Load(trimmed, LoadOptions.None).Root;
                    if (root != null)
                    {
                        manifestId = GetXmlValue(root, "Id");
                        friendlyName = GetXmlValue(root, "FriendlyName");
                        AddPluginKeys(keys, manifestId);
                        AddPluginKeys(keys, friendlyName);
                    }
                }
                catch
                {
                }
            }

            return new DeclaredPlugin
            {
                PluginId = FirstNonEmpty(manifestId, trimmed),
                DisplayName = FirstNonEmpty(friendlyName, fileStem, parentName, manifestId, trimmed),
                Keys = keys
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            };
        }

        private static string GetXmlValue(XElement root, string name)
        {
            var value = root.Element(name)?.Value;
            return string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        }

        private static bool HasAnyPluginKey(HashSet<string> seen, IEnumerable<string> values)
        {
            foreach (var value in values)
            {
                if (seen.Contains(value))
                    return true;
            }

            return false;
        }

        private static void AddPluginKeys(HashSet<string> seen, string value)
        {
            var keys = new List<string>();
            AddPluginKeys(keys, value);
            foreach (var key in keys)
                seen.Add(key);
        }

        private static void AddPluginKeys(List<string> keys, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            var trimmed = value.Trim();
            keys.Add(trimmed);

            var fileName = GetFileNameWithoutExtension(trimmed);
            if (!string.IsNullOrWhiteSpace(fileName))
                keys.Add(fileName);

            var parentName = GetParentDirectoryName(trimmed);
            if (!string.IsNullOrWhiteSpace(parentName))
                keys.Add(parentName);
        }

        private static string GetFileNameWithoutExtension(string value)
        {
            var fileName = GetFileName(value);
            var extension = GetExtension(fileName);
            return string.IsNullOrEmpty(extension)
                ? fileName
                : fileName.Substring(0, fileName.Length - extension.Length);
        }

        private static string GetExtension(string value)
        {
            var fileName = GetFileName(value);
            return string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetExtension(fileName);
        }

        private static string GetFileName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var normalized = value.Trim().Replace('\\', '/').TrimEnd('/');
            var slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        private static string GetParentDirectoryName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var normalized = value.Trim().Replace('\\', '/').TrimEnd('/');
            var slash = normalized.LastIndexOf('/');
            if (slash <= 0)
                return string.Empty;

            var parent = normalized.Substring(0, slash).TrimEnd('/');
            var parentSlash = parent.LastIndexOf('/');
            return parentSlash >= 0 ? parent.Substring(parentSlash + 1) : parent;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }

            return string.Empty;
        }

        private sealed class DeclaredPlugin
        {
            public string PluginId { get; set; }

            public string DisplayName { get; set; }

            public List<string> Keys { get; set; }
        }

        private List<DeathEventSnapshot> GetRecentDeaths()
        {
            var result = new List<DeathEventSnapshot>();
            while (_deathQueue.TryDequeue(out var death))
                result.Add(death);

            return result;
        }

        private ServerCommandResult ExecuteCommandOnGameThread(ServerCommandEnvelope command)
        {
            if (command.CommandType != ServerCommandType.Refresh &&
                command.CommandType != ServerCommandType.StopServer &&
                command.CommandType != ServerCommandType.SetProfilerMode &&
                (MySession.Static == null || !MySession.Static.Ready))
                return CreateResult(command, false, "Session not ready.");

            switch (command.CommandType)
            {
                case ServerCommandType.Refresh:
                    RefreshSnapshotOnGameThread();
                    return CreateResult(command, true, "Snapshot refreshed.");

                case ServerCommandType.SendChat:
                    return SendChat(command);

                case ServerCommandType.SendWhisper:
                    return SendWhisper(command);

                case ServerCommandType.OpenPlayerUrl:
                    return OpenPlayerUrl(command);

                case ServerCommandType.SendFactionChat:
                    return SendFactionChat(command);

                case ServerCommandType.RunChatCommand:
                    return RunChatCommand(command);

                case ServerCommandType.SaveWorld:
                    return SaveWorldIfReady()
                        ? CreateResult(command, true, "World saved.")
                        : CreateResult(command, false, "Session not ready.");

                case ServerCommandType.StopServer:
                    LogLifecycleStop(command);
                    _quasarRequestedStop = true;
                    ServerControl.SaveAndQuit();
                    return CreateResult(command, true, "World save and server shutdown requested.");

                case ServerCommandType.SetProfilerMode:
                    return SetProfilerMode(command);

                case ServerCommandType.KickPlayer:
                    MyMultiplayer.Static?.KickClient((ulong)(command.SteamId ?? 0));
                    return CreateResult(command, true, $"Kick requested for {command.SteamId}.");

                case ServerCommandType.ClearKickCooldown:
                    MyMultiplayer.Static?.KickClient((ulong)(command.SteamId ?? 0), kicked: false);
                    return CreateResult(command, true, $"Kick cooldown cleared for {command.SteamId}.");

                case ServerCommandType.BanPlayer:
                    MyMultiplayer.Static?.BanClient((ulong)(command.SteamId ?? 0), true);
                    return CreateResult(command, true, $"Ban requested for {command.SteamId}.");

                case ServerCommandType.UnbanPlayer:
                    MyMultiplayer.Static?.BanClient((ulong)(command.SteamId ?? 0), false);
                    return CreateResult(command, true, $"Unban requested for {command.SteamId}.");

                case ServerCommandType.PromotePlayer:
                    var promotedLevel = GetAdjacentPromoteLevel((ulong)(command.SteamId ?? 0), 1);
                    _playerAccess?.RecordManualPromotion((ulong)(command.SteamId ?? 0), promotedLevel);
                    MySession.Static.SetUserPromoteLevel((ulong)(command.SteamId ?? 0), promotedLevel);
                    return CreateResult(command, true, $"Promote requested for {command.SteamId} to {promotedLevel}.");

                case ServerCommandType.DemotePlayer:
                    var demotedLevel = GetAdjacentPromoteLevel((ulong)(command.SteamId ?? 0), -1);
                    _playerAccess?.RecordManualPromotion((ulong)(command.SteamId ?? 0), demotedLevel);
                    MySession.Static.SetUserPromoteLevel((ulong)(command.SteamId ?? 0), demotedLevel);
                    return CreateResult(command, true, $"Demote requested for {command.SteamId} to {demotedLevel}.");

                case ServerCommandType.SetPlayerPromoteLevel:
                    if (!TryParsePromoteLevel(command.Text, out var targetLevel))
                        return CreateResult(command, false, $"Unknown promote level '{command.Text}'.");

                    _playerAccess?.RecordManualPromotion((ulong)(command.SteamId ?? 0), targetLevel);
                    MySession.Static.SetUserPromoteLevel((ulong)(command.SteamId ?? 0), targetLevel);
                    return CreateResult(command, true, $"Promote level set to {targetLevel} for {command.SteamId}.");

                case ServerCommandType.UpdatePlayerAccess:
                    if (_options.ClusterMode) return CreateResult(command, false, "Cluster player access belongs to the Gateway.");
                    var accessUpdate = DeserializePayload<PlayerAccessSnapshot>(command.Payload);
                    if (accessUpdate?.Enabled == true && GetPlugins().Any(plugin => plugin.IsLoaded &&
                        (string.Equals(plugin.PluginId, "EC39AAEF-E46A-4291-A511-91ECE969D1D7", StringComparison.OrdinalIgnoreCase)
                        || plugin.DisplayName.IndexOf("GameServerAuth", StringComparison.OrdinalIgnoreCase) >= 0)))
                        return CreateResult(command, false, "Remove the separate GameServerAuth plugin before enabling built-in player access.");
                    _playerAccess.Apply(accessUpdate);
                    if (MySession.Static?.Ready != true)
                        return CreateResult(command, false, "Player access policy staged; wait for world readiness to confirm promotion recovery.");
                    return CreateResult(command, true, "Player access policy applied.");

                case ServerCommandType.ListEntities:
                    return ListEntities(command);

                case ServerCommandType.DeleteEntity:
                    return DeleteEntity(command);

                case ServerCommandType.EntityAction:
                    return RunEntityAction(command);

                case ServerCommandType.ResolvePositionOwner:
                    return ResolvePositionOwner(command);

                default:
                    return CreateResult(command, false, $"Unsupported command '{command.CommandType}'.");
            }
        }

        private ServerCommandResult SetProfilerMode(ServerCommandEnvelope command)
        {
            var rawMode = !string.IsNullOrWhiteSpace(command.Text)
                ? command.Text
                : command.Payload;
            if (!AgentOptions.TryParseProfilerMode(rawMode, out var mode))
                return CreateResult(command, false, $"Unknown profiler mode '{rawMode}'.");

            AgentProfilerPatches.Reconfigure(mode);
            RefreshSnapshotOnGameThread();
            return CreateResult(command, true, $"Profiler mode set to {mode}.", mode.ToString());
        }

        private static bool SaveWorldIfReady()
        {
            var session = MySession.Static;
            if (session == null || !session.Ready)
                return false;

            return ServerControl.SaveWorld();
        }

        private ServerCommandResult SendChat(ServerCommandEnvelope command)
        {
            var text = (command.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text))
                return CreateResult(command, false, "Chat message is empty.");

            var multiplayer = MyMultiplayer.Static;
            if (multiplayer == null)
                return CreateResult(command, false, "Game session is not ready.");

            using (new ChatCaptureScope(multiplayer.ServerId, ServerChatAuthorName, true,
                text, (byte)ChatChannel.Global, 0L, isBroadcastSend: true))
                ServerChat.Send(multiplayer, text, ChatChannel.Global, 0L);

            return CreateResult(command, true, "Chat message sent.");
        }

        private ServerCommandResult RunChatCommand(ServerCommandEnvelope command)
        {
            var text = (command.Text ?? string.Empty).Trim();
            if (!text.StartsWith("!", StringComparison.Ordinal))
                return CreateResult(command, false, "Commands start with !.");

            RecordConsoleLine("Quasar", text);
            if (!ConsoleCommandRunner.Run(text, RecordConsoleLine, out var replies, out var error))
            {
                RecordConsoleLine(ServerChatAuthorName, error);
                return CreateResult(command, false, error);
            }

            return CreateResult(command, true, replies.Count == 0 ? "Command ran." : string.Join("\n", replies));
        }

        // A Console line in the recent chat: shown on Quasar's Chat page, never relayed to Discord
        // (server-authored) or sent to the players.
        private void RecordConsoleLine(string author, string text)
        {
            var snapshot = new ChatMessageSnapshot
            {
                AuthorName = author ?? string.Empty,
                Content = text ?? string.Empty,
                Channel = ChatMessageChannel.Console,
                IsServerMessage = true,
            };

            lock (_chatSync)
            {
                snapshot.TimestampTicksUtc = Math.Max(DateTime.UtcNow.Ticks, _lastChatTimestampTicksUtc + 1);
                _lastChatTimestampTicksUtc = snapshot.TimestampTicksUtc;
                _recentChat.Enqueue(snapshot);
                while (_recentChat.Count > 100)
                    _recentChat.Dequeue();
            }
        }

        private ServerCommandResult SendWhisper(ServerCommandEnvelope command)
        {
            var text = (command.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text))
                return CreateResult(command, false, "Whisper message is empty.");
            if (!command.SteamId.HasValue || command.SteamId.Value <= 0)
                return CreateResult(command, false, "Whisper recipient is missing.");

            var session = MySession.Static;
            var multiplayer = MyMultiplayer.Static;
            if (session == null || multiplayer == null)
                return CreateResult(command, false, "Game session is not ready.");

            var identityId = session.Players.TryGetIdentityId((ulong)command.SteamId.Value);
            if (identityId == 0 || !session.Players.IsPlayerOnline(identityId))
                return CreateResult(command, false, "Whisper recipient is not online.");

            ServerChat.Send(multiplayer, text, ChatChannel.Private, identityId);
            return CreateResult(command, true, "Whisper sent.");
        }

        private ServerCommandResult OpenPlayerUrl(ServerCommandEnvelope command)
        {
            var url = (command.Text ?? string.Empty).Trim();
            if (!SteamOverlay.IsAllowed(url))
                return CreateResult(command, false, "Only steamcommunity.com links can open in the Steam overlay.");
            if (!command.SteamId.HasValue || command.SteamId.Value <= 0)
                return CreateResult(command, false, "Player is missing.");
            var session = MySession.Static;
            var identityId = session?.Players.TryGetIdentityId((ulong)command.SteamId.Value) ?? 0;
            if (identityId == 0 || !session.Players.IsPlayerOnline(identityId))
                return CreateResult(command, false, "Player is not online.");
            SteamOverlay.Open((ulong)command.SteamId.Value, url);
            return CreateResult(command, true, "Steam overlay link sent.");
        }

        private ServerCommandResult SendFactionChat(ServerCommandEnvelope command)
        {
            var text = (command.Text ?? string.Empty).Trim();
            var factionTag = (command.Payload ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text))
                return CreateResult(command, false, "Faction message is empty.");
            if (string.IsNullOrWhiteSpace(factionTag))
                return CreateResult(command, false, "Faction tag is missing.");

            var session = MySession.Static;
            var multiplayer = MyMultiplayer.Static;
            if (session == null || multiplayer == null)
                return CreateResult(command, false, "Game session is not ready.");

            var faction = session.Factions.TryGetFactionByTag(factionTag);
            if (faction == null)
                return CreateResult(command, false, $"Faction '{factionTag}' was not found.");

            var sent = 0;
            var customData = new ChatMessageCustomData($"Discord [{faction.Tag}]");
            foreach (var member in faction.Members.Values)
            {
                if (!session.Players.IsPlayerOnline(member.PlayerId))
                    continue;

                ServerChat.Send(multiplayer, text, ChatChannel.Private, member.PlayerId, customData);
                sent++;
            }

            return sent > 0
                ? CreateResult(command, true, $"Faction message sent to {sent} online member(s).")
                : CreateResult(command, false, $"Faction '{faction.Tag}' has no online members.");
        }

        private ServerCommandResult ListEntities(ServerCommandEnvelope command)
        {
            var filter = DeserializePayload<EntityListFilter>(command.Payload) ?? new EntityListFilter();
            var result = EntityInspector.Query(filter, _options.ClusterMode);
            var message = $"Returned {result.Entities.Count} of {result.TotalCount} matching ({result.TotalEntityCount} total).";
            return CreateResult(command, true, message, SerializePayload(result));
        }

        private ServerCommandResult ResolvePositionOwner(ServerCommandEnvelope command)
        {
            var request = DeserializePayload<PositionOwnerRequest>(command.Payload);
            if (request == null || request.RadiusMeters <= 0)
                return CreateResult(command, false, "Position owner request is missing a position or radius.");

            var result = EntityInspector.NearestOwned(request, _options.ClusterMode);
            return CreateResult(command, true,
                result.Found ? $"Nearest owned entity {result.EntityId} at {result.DistanceMeters:F0} m." : "No owned entity in range.",
                SerializePayload(result));
        }

        private ServerCommandResult DeleteEntity(ServerCommandEnvelope command)
        {
            var request = DeserializePayload<EntityDeleteRequest>(command.Payload);
            if (request == null || request.EntityId == 0)
                return CreateResult(command, false, "Delete request is missing an entity id.");

            if (_options.ClusterMode && EntityInspector.ClusterResidence(request.EntityId) != "Local")
                return CreateResult(command, false, "This node no longer owns the entity, or it is moving. Refresh the entity list and try again.");

            var success = EntityInspector.TryDelete(request.EntityId, out var message);
            return CreateResult(command, success, message);
        }

        private ServerCommandResult RunEntityAction(ServerCommandEnvelope command)
        {
            var request = DeserializePayload<EntityActionRequest>(command.Payload);
            if (request == null || request.EntityId == 0)
                return CreateResult(command, false, "Entity action request is missing an entity id.");

            if (_options.ClusterMode && EntityInspector.ClusterResidence(request.EntityId) != "Local")
                return CreateResult(command, false, "This node no longer owns the entity, or it is moving. Refresh the entity list and try again.");

            var success = EntityInspector.TryApply(request.EntityId, request.Action, out var message);
            return CreateResult(command, success, message);
        }

        private static string SerializePayload(object value)
        {
            return JsonConvert.SerializeObject(value, PayloadJsonSettings);
        }

        private static T DeserializePayload<T>(string payload) where T : class
        {
            return string.IsNullOrWhiteSpace(payload)
                ? null
                : JsonConvert.DeserializeObject<T>(payload, PayloadJsonSettings);
        }

        private int GetOnlinePlayerCount(MySession session)
        {
            try
            {
                return session?.Players?.GetOnlinePlayers()?.Count(player => IsHumanPlayer(session, player)) ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        private string GetPlayerFaction(MySession session, long identityId)
        {
            if (session == null || identityId == 0)
                return string.Empty;

            try
            {
                return session.Factions?.GetPlayerFaction(identityId)?.Tag ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private string GetPlayerServiceName(ulong steamId)
        {
            if (steamId == 0)
                return string.Empty;

            try
            {
                return MyMultiplayer.Static?.GetMemberServiceName(steamId) ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void LogLifecycleStop(ServerCommandEnvelope command)
        {
            if (string.IsNullOrWhiteSpace(command.Text))
                return;

            Log.Warning(
                command.Text.Trim(),
                new
                {
                    commandId = command.CommandId,
                    issuedAtUtc = command.IssuedAtUtc,
                });
        }

        private static MyPromoteLevel GetAdjacentPromoteLevel(ulong steamId, int direction)
        {
            var current = MySession.Static.GetUserPromoteLevel(steamId);
            var index = Array.IndexOf(PromoteLevels, current);
            if (index < 0)
                index = 0;

            return PromoteLevels[Math.Max(0, Math.Min(PromoteLevels.Length - 1, index + direction))];
        }

        private static bool TryParsePromoteLevel(string value, out MyPromoteLevel promoteLevel)
        {
            if (Enum.TryParse(value?.Trim() ?? string.Empty, ignoreCase: true, out promoteLevel) &&
                Array.IndexOf(PromoteLevels, promoteLevel) >= 0)
            {
                return true;
            }

            promoteLevel = MyPromoteLevel.None;
            return false;
        }

        private string GetServerName(MySession session)
        {
            // ConfigDedicated.ServerName is the configured server name shown in the
            // server browser. Do NOT fall back to session?.Name here: that is the
            // loaded world/save name (which matches the world template), not the server.
            var serverName = MySandboxGame.ConfigDedicated?.ServerName;
            if (!string.IsNullOrWhiteSpace(serverName))
            {
                return serverName;
            }

            return $"Space Engineers {_processId}";
        }

        private string GetWorldName(MySession session)
        {
            return session?.Name
                   ?? MySandboxGame.ConfigDedicated?.WorldName
                   ?? "Unknown World";
        }

        private sealed class WorldSaveCheckpoint
        {
            public DateTimeOffset? LastWorldSaveUtc { get; set; }

            public long? LastWorldSaveElapsedGameTicks { get; set; }
        }

        private sealed class WorldSaveTelemetry
        {
            public DateTimeOffset? LastWorldSaveUtc { get; set; }

            public long? UnsavedGameTimeSeconds { get; set; }
        }

        private static ServerCommandResult CreateResult(ServerCommandEnvelope command, bool success, string message, string payload = null)
        {
            return new ServerCommandResult
            {
                CommandId = command.CommandId,
                UniqueName = command.UniqueName,
                AgentId = command.AgentId,
                ServerId = command.ServerId,
                Success = success,
                Message = message,
                Payload = payload ?? string.Empty,
                CompletedAtUtc = DateTimeOffset.UtcNow,
            };
        }
    }
}

using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Magnetar.Protocol.Model;
using Magnetar.Protocol.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using PluginSdk;

namespace Quasar.Agent
{
    public class AgentConnection
    {
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Ignore,
        };

        private readonly GameBridge _bridge;
        private readonly WebServiceLocator _locator;
        private readonly AgentOptions _options;
        private readonly PluginLogOutbox _outbox;
        private readonly Random _rng = new Random();
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        // Companion plugin requests run beside the command loop, a few at a time, so a slow
        // plugin can't hold up lifecycle commands such as save and stop.
        private readonly SemaphoreSlim _companionSlots = new SemaphoreSlim(MaxConcurrentCompanionRequests, MaxConcurrentCompanionRequests);
        internal const int MaxConcurrentCompanionRequests = 4;
        private CancellationTokenSource _cancellation;
        private Task _runTask;
        private string _lastPluginConfigJson;
        private volatile ClientWebSocket _socket;

        // True once the agent has connected to Quasar at least once. The
        // standalone autonomous save-and-stop only arms after a prior connection.
        // Cluster nodes never auto-stop when Quasar is unavailable.
        private bool _hasConnected;

        // When the agent first noticed it had lost Quasar, used to measure how
        // long Quasar has been unreachable. Null while connected.
        private DateTime? _disconnectedSinceUtc;

        public AgentConnection(GameBridge bridge, WebServiceLocator locator, AgentOptions options, PluginLogOutbox outbox)
        {
            _bridge = bridge;
            _locator = locator;
            _options = options ?? AgentOptions.FromEnvironment();
            _outbox = outbox;
        }

        public void Start()
        {
            if (_runTask != null)
                return;

            _cancellation = new CancellationTokenSource();
            _runTask = Task.Run(() => RunAsync(_cancellation.Token));
            Log("Agent connection loop started.");
        }

        public void Stop()
        {
            if (_cancellation == null)
                return;

            CloseGracefully();
            try
            {
                _cancellation.Cancel();
                _runTask?.Wait(TimeSpan.FromSeconds(5));
            }
            catch
            {
            }
            finally
            {
                _cancellation.Dispose();
                _cancellation = null;
                _runTask = null;
            }

            Log("Agent connection loop stopped.");
        }

        // Cancelling the loops aborts the socket, and the reset can make Quasar
        // drop what it has not read yet, such as the admin-restart sent right
        // before a quit. Quasar answers a close frame only after handling every
        // message sent before it, so close first and wait for that answer.
        private void CloseGracefully()
        {
            var socket = _socket;
            if (socket == null || socket.State != WebSocketState.Open)
                return;

            try
            {
                if (!_sendLock.Wait(CloseTimeout))
                    return;
                try
                {
                    socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "agent stopping", CancellationToken.None)
                        .Wait(CloseTimeout);
                }
                finally
                {
                    _sendLock.Release();
                }

                // The receive loop reads Quasar's close frame, which closes the socket.
                var deadline = DateTime.UtcNow + CloseTimeout;
                while (socket.State == WebSocketState.CloseSent && DateTime.UtcNow < deadline)
                    Thread.Sleep(20);
            }
            catch (Exception exception)
            {
                Log($"Failed closing the connection to Quasar: {exception.Message}");
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var baseUri = await _locator.EnsureWebServiceAsync(cancellationToken).ConfigureAwait(false);
                    if (baseUri != null)
                    {
                        using (var socket = new ClientWebSocket())
                        {
                            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                            socket.Options.AddSubProtocol("quasar.agent.v1");
                            // Quasar.Host.Contract.V1.AgentSocketToken; Quasar or the cluster Host sets it at launch.
                            var agentToken = Environment.GetEnvironmentVariable("QUASAR_AGENT_TOKEN");
                            if (!string.IsNullOrWhiteSpace(agentToken))
                                socket.Options.SetRequestHeader("X-Quasar-Agent-Token", agentToken.Trim());

                            var socketUri = new UriBuilder(baseUri)
                            {
                                Scheme = baseUri.Scheme == "https" ? "wss" : "ws",
                                Path = baseUri.AbsolutePath.TrimEnd('/') + "/ws/agent",
                            }.Uri;

                            Log($"Connecting to {socketUri}");
                            await socket.ConnectAsync(socketUri, cancellationToken).ConfigureAwait(false);

                            // We are connected: arm the autonomous self-stop and clear
                            // any pending offline countdown from a previous outage.
                            _hasConnected = true;
                            _disconnectedSinceUtc = null;

                            _socket = socket;
                            _lastPluginConfigJson = null;

                            // Everything this connection started, including commands still queued for
                            // the game thread, ends with it: Quasar has already failed their waits.
                            using (var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                            try
                            {
                                var connectionToken = connection.Token;
                                await SendAsync(socket, new AgentWireMessage
                                {
                                    Kind = WireMessageKind.Hello,
                                    Hello = _bridge.GetHello(),
                                }, connectionToken).ConfigureAwait(false);

                                // Keep telemetry independent from optional config/log work.
                                var snapshotTask = SnapshotLoopAsync(socket, connectionToken);
                                var pluginConfigTask = Task.Run(
                                    () => PluginConfigLoopAsync(socket, connectionToken),
                                    connectionToken);
                                var pluginLogTask = Task.Run(
                                    () => PluginLogLoopAsync(socket, connectionToken),
                                    connectionToken);
                                var receiveTask = ReceiveLoopAsync(socket, connectionToken);
                                await Task.WhenAny(
                                    snapshotTask,
                                    pluginConfigTask,
                                    pluginLogTask,
                                    receiveTask).ConfigureAwait(false);
                                connection.Cancel();

                                if (socket.CloseStatus == WebSocketCloseStatus.PolicyViolation
                                    || socket.CloseStatus == WebSocketCloseStatus.MessageTooBig
                                    || socket.CloseStatus == WebSocketCloseStatus.InvalidPayloadData
                                    || socket.CloseStatus == WebSocketCloseStatus.InvalidMessageType)
                                    Log($"Quasar refused the connection: {socket.CloseStatusDescription}");
                            }
                            finally
                            {
                                _socket = null;
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception exception)
                {
                    Log($"Connection error: {exception.Message}");
                }

                if (!await HandleDisconnectedAndDelayAsync(cancellationToken).ConfigureAwait(false))
                    break;
            }
        }

        /// <summary>
        /// Called after the connection to Quasar dropped or could not be made.
        /// Once the agent has been connected at least once, it counts how long
        /// Quasar has been unreachable; when that exceeds the configured offline
        /// window (or that window is zero/negative, meaning "stop promptly") it
        /// saves the world and stops a standalone server autonomously — no command
        /// from Quasar required. Cluster nodes always keep running and reconnecting;
        /// their process lifecycle belongs to the Gateway and host executor.
        /// Returns false when the loop should stop (self-stop triggered or the
        /// agent is shutting down), true to keep reconnecting.
        /// </summary>
        private async Task<bool> HandleDisconnectedAndDelayAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
                return false;

            var now = DateTime.UtcNow;
            if (_disconnectedSinceUtc == null)
                _disconnectedSinceUtc = now;

            if (_hasConnected && _options.ShouldSelfStop(_disconnectedSinceUtc.Value, now))
            {
                var offline = now - _disconnectedSinceUtc.Value;
                Log($"Quasar has been unreachable for {offline.TotalSeconds:F0} second(s); saving the world and stopping the server.");
                try
                {
                    ServerControl.SaveAndQuit();
                }
                catch (Exception exception)
                {
                    Log($"Failed to save and stop the server: {exception.Message}");
                }

                return false;
            }

            try
            {
                await Task.Delay(NextReconnectDelay(), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            return true;
        }

        private TimeSpan NextReconnectDelay()
        {
            double seconds = _options.ReconnectIntervalSeconds;
            if (_options.ReconnectJitterSeconds > 0)
                seconds += (_rng.NextDouble() * 2.0 - 1.0) * _options.ReconnectJitterSeconds;

            if (seconds < 1.0)
                seconds = 1.0;

            return TimeSpan.FromSeconds(seconds);
        }

        /// <summary>
        /// Best-effort, synchronous signal sent when the server is shutting down
        /// because of an admin/console stop that Quasar did not request. Invoked
        /// on the game thread during session unload, while the socket is still
        /// open and before the process exits. Never hangs shutdown.
        /// </summary>
        public bool TrySendAdminStop()
        {
            return TrySendAdminSignal(WireMessageKind.AdminStop, "admin-stop");
        }

        /// <summary>
        /// Best-effort signal sent when an admin requested an in-game restart.
        /// Quasar keeps the goal state On and moves the server into Restarting
        /// before the process exits.
        /// </summary>
        public bool TrySendAdminRestart()
        {
            return TrySendAdminSignal(WireMessageKind.AdminRestart, "admin-restart");
        }

        /// <summary>
        /// Queues a player's <c>!ask</c> or <c>!authorize</c> for Quasar. Called on the game thread,
        /// so it never waits for the socket; false when Quasar is not connected.
        /// </summary>
        public bool TrySendPlayerRequest(PlayerRequest request)
        {
            var socket = _socket;
            if (request == null || socket == null || socket.State != WebSocketState.Open)
                return false;

            var message = new AgentWireMessage
            {
                Kind = WireMessageKind.PlayerRequest,
                PlayerRequest = request,
            };
            Task.Run(async () =>
            {
                try
                {
                    await SendAsync(socket, message, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Log($"Failed sending a player request: {exception.Message}");
                }
            });
            return true;
        }

        private bool TrySendAdminSignal(string kind, string label)
        {
            var socket = _socket;
            if (socket == null || socket.State != WebSocketState.Open)
                return false;

            try
            {
                return SendAsync(socket, new AgentWireMessage
                {
                    Kind = kind,
                }, CancellationToken.None).Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception exception)
            {
                Log($"Failed sending {label} signal: {exception.Message}");
                return false;
            }
        }

        private async Task SnapshotLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            // SE-2038: the first snapshot brings what the game thread recorded while there was no connection.
            var first = true;
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var snapshot = _bridge.GetSnapshot();
                await SendAsync(socket, new AgentWireMessage
                {
                    Kind = WireMessageKind.Snapshot,
                    Snapshot = snapshot,
                    MetricsBacklog = first ? _bridge.GetMetricsBacklog(snapshot) : null,
                }, cancellationToken).ConfigureAwait(false);
                first = false;

                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task PluginConfigLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            var force = true;

            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                await SendPluginConfigsAsync(socket, force, cancellationToken).ConfigureAwait(false);
                force = false;

                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task PluginLogLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                await FlushPluginLogsAsync(socket, cancellationToken).ConfigureAwait(false);

                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Ships any buffered plugin log lines to Quasar, draining the outbox in
        /// capped batches (so a large backlog accumulated while Quasar was down is
        /// flushed promptly on reconnect). On a send failure the batch is returned
        /// to the outbox and the error propagates so the connection is re-established.
        /// </summary>
        private async Task FlushPluginLogsAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            if (_outbox == null)
                return;

            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var batch = _outbox.DrainBatch();
                if (batch.Count == 0)
                    return;

                try
                {
                    await SendAsync(socket, new AgentWireMessage
                    {
                        Kind = WireMessageKind.PluginLogs,
                        PluginLogs = new PluginLogBatch { Lines = batch },
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Keep the lines so the next connection retries them.
                    _outbox.Requeue(batch);
                    throw;
                }
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var message = await ReceiveAsync(socket, cancellationToken).ConfigureAwait(false);
                if (message == null)
                    break;

                if (message.Kind == WireMessageKind.Command && message.Command != null
                    && message.Command.CommandType == ServerCommandType.PluginRequest)
                {
                    var command = message.Command;
                    _ = Task.Run(() => RunCompanionRequestAsync(socket, command, cancellationToken));
                }
                else if (message.Kind == WireMessageKind.Command && message.Command != null)
                {
                    // Queue it now, in arrival order, and answer whenever it finishes: the loop never
                    // waits for the game thread, so later commands, save and stop included, get queued
                    // at once and many can run in the same tick.
                    _ = ReplyWhenDoneAsync(socket, message.Command, StartCommand(message.Command, cancellationToken), cancellationToken);
                }
                else if (message.Kind == WireMessageKind.PluginConfigUpdate && message.PluginConfigUpdateRequest != null)
                {
                    var request = message.PluginConfigUpdateRequest;
                    if (_options.ClusterMode)
                    {
                        Log("Rejected per-node plugin configuration update for a managed cluster.");
                        continue;
                    }
                    // Like a command: the game thread answers only after the world has loaded, and the
                    // loop must keep receiving save and stop meanwhile.
                    _ = ApplyPluginConfigAsync(socket, request, cancellationToken);
                }
                else if (message.Kind == WireMessageKind.ChatCommands && message.ChatCommands != null)
                {
                    PlayerCommands.Offer(message.ChatCommands);
                }
                else if (message.Kind == WireMessageKind.Ping)
                {
                    await SendAsync(socket, new AgentWireMessage
                    {
                        Kind = WireMessageKind.Pong,
                        Message = "pong",
                    }, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private Task<ServerCommandResult> StartCommand(ServerCommandEnvelope command, CancellationToken cancellationToken)
        {
            try
            {
                return _bridge.ExecuteCommandAsync(command, cancellationToken);
            }
            catch (Exception exception)
            {
                return Task.FromException<ServerCommandResult>(exception);
            }
        }

        private async Task ReplyWhenDoneAsync(
            ClientWebSocket socket,
            ServerCommandEnvelope command,
            Task<ServerCommandResult> pending,
            CancellationToken cancellationToken)
        {
            try
            {
                var result = await pending.ConfigureAwait(false);
                await SendAsync(socket, new AgentWireMessage
                {
                    Kind = WireMessageKind.CommandResult,
                    CommandResult = result,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                Log($"Command {command.CommandType} failed: {exception.Message}");
            }
        }

        private async Task RunCompanionRequestAsync(ClientWebSocket socket, ServerCommandEnvelope command, CancellationToken cancellationToken)
        {
            try
            {
                await _companionSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                var result = await _bridge.ExecuteCommandAsync(command, cancellationToken).ConfigureAwait(false);
                await SendAsync(socket, new AgentWireMessage
                {
                    Kind = WireMessageKind.CommandResult,
                    CommandResult = result,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                Log($"Companion plugin request failed: {exception.Message}");
            }
            finally
            {
                _companionSlots.Release();
            }
        }

        private async Task ApplyPluginConfigAsync(ClientWebSocket socket, PluginConfigUpdateRequest request, CancellationToken cancellationToken)
        {
            try
            {
                var result = await _bridge.ApplyPluginConfigAsync(request).ConfigureAwait(false);

                // Push the post-apply state so the editor reflects exactly
                // what the plugin accepted (clamped / normalized values).
                await SendPluginConfigsAsync(socket, force: true, cancellationToken).ConfigureAwait(false);
                await SendAsync(socket, new AgentWireMessage
                {
                    Kind = WireMessageKind.PluginConfigUpdateResult,
                    PluginConfigUpdateResult = result,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The connection ended. Quasar asks again on the next one.
            }
            catch (Exception exception)
            {
                Log($"Failed answering a plugin configuration update: {exception.Message}");
            }
        }

        private async Task SendPluginConfigsAsync(ClientWebSocket socket, bool force, CancellationToken cancellationToken)
        {
            PluginConfigSnapshot configs;
            try
            {
                configs = _bridge.GetPluginConfigs();
            }
            catch (Exception exception)
            {
                Log($"Failed collecting plugin configs: {exception.Message}");
                return;
            }

            var serialized = JsonConvert.SerializeObject(configs, JsonSettings);
            if (!force && string.Equals(serialized, _lastPluginConfigJson, StringComparison.Ordinal))
                return;

            _lastPluginConfigJson = serialized;

            await SendAsync(socket, new AgentWireMessage
            {
                Kind = WireMessageKind.PluginConfigSnapshot,
                PluginConfigSnapshot = configs,
            }, cancellationToken).ConfigureAwait(false);
        }

        private async Task SendAsync(ClientWebSocket socket, AgentWireMessage message, CancellationToken cancellationToken)
        {
            var payload = SerializeMessage(message);

            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(
                    new ArraySegment<byte>(payload),
                    WebSocketMessageType.Text,
                    true,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        internal static byte[] SerializeMessage(AgentWireMessage message)
        {
            var json = JsonConvert.SerializeObject(message, JsonSettings);
            var maximumBytes = message.Kind == WireMessageKind.Hello
                ? AgentMessageLimits.HelloBytes : AgentMessageLimits.MessageBytes;
            var byteCount = Encoding.UTF8.GetByteCount(json);
            if (byteCount > maximumBytes && message.Kind == WireMessageKind.CommandResult && message.CommandResult != null)
            {
                // A large optional companion response must not take telemetry and lifecycle control offline.
                var result = message.CommandResult;
                message = new AgentWireMessage
                {
                    Kind = WireMessageKind.CommandResult,
                    CommandResult = new ServerCommandResult
                    {
                        CommandId = result.CommandId,
                        UniqueName = result.UniqueName,
                        AgentId = result.AgentId,
                        ServerId = result.ServerId,
                        CompletedAtUtc = result.CompletedAtUtc,
                        Success = false,
                        Message = $"Agent command response is too large ({byteCount} bytes; limit {maximumBytes} bytes).",
                    },
                };
                json = JsonConvert.SerializeObject(message, JsonSettings);
                byteCount = Encoding.UTF8.GetByteCount(json);
            }

            if (byteCount > maximumBytes)
                throw new InvalidDataException($"Agent message is too large ({byteCount} bytes; limit {maximumBytes} bytes).");

            return Encoding.UTF8.GetBytes(json);
        }

        internal static async Task<AgentWireMessage> ReceiveAsync(
            WebSocket socket,
            CancellationToken cancellationToken,
            int maximumBytes = AgentMessageLimits.MessageBytes)
        {
            if (maximumBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumBytes));

            var buffer = new byte[16 * 1024];
            using (var stream = new MemoryStream())
            {
                while (true)
                {
                    var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close)
                        return null;

                    if (result.MessageType != WebSocketMessageType.Text)
                    {
                        await socket.CloseOutputAsync(
                            WebSocketCloseStatus.InvalidMessageType,
                            "Quasar messages must use text frames.",
                            cancellationToken).ConfigureAwait(false);
                        throw new InvalidDataException("Quasar sent a non-text WebSocket message.");
                    }

                    if (result.Count > maximumBytes - stream.Length)
                    {
                        await socket.CloseOutputAsync(
                            WebSocketCloseStatus.MessageTooBig,
                            $"Quasar message exceeds {maximumBytes}-byte limit.",
                            cancellationToken).ConfigureAwait(false);
                        throw new InvalidDataException($"Quasar message exceeds {maximumBytes}-byte limit.");
                    }

                    stream.Write(buffer, 0, result.Count);
                    if (result.EndOfMessage)
                        break;
                }

                var json = Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
                return JsonConvert.DeserializeObject<AgentWireMessage>(json, JsonSettings);
            }
        }

        private static void Log(string message)
        {
            Console.WriteLine($"[Quasar.Agent] {message}");
        }
    }
}

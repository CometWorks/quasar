# Cluster Registry admin contract

Implementation-free DTOs for the versioned Cluster Registry admin API. Quasar,
Quasar.Host, Bootstrap and the packaged CLI consume this project without
referencing Registry implementation types. AdminProtocol exposes the URL prefix,
wire version and capability operation names.

Contract 0.12.0 adds expiring player access policies for Discord-based admission,
reserved joining and promotion leases. The new operation remains capability-gated
until the matching Cluster package is published and deployed.

The 0.11.0 base combines offline partition/profile/prediction/cache administration,
client diagnostics/rotation, revision-checked player moderation and existing
recovery, executor, deployment and handover contracts. HTTP wire v1 is retained.
The base sources come from one immutable public Cluster feature revision, with
the 0.12.0 player-access extension staged alongside its upstream implementation;
see [SOURCE.md](SOURCE.md) for provenance and checksums. Runtime
features remain capability-gated for older compatible Gateways.

The upstream directory is ClusterRegistry.AdminContract. The local project,
package ID and namespace retain ClusterGateway.AdminContract for compatibility.
No neighboring checkout or private package feed is required. Source pinning does
not publish a Cluster package or change Quasar's application version.

Package `0.13.0` adds `LobbyContract.cs` and capability `lobbyAnchor=v1` for reading the lobby and adopting or creating its station. Gateways advertising the additional `lobbyMove=v1` capability also accept a grid ID, partition and position together to relocate that station. Package `0.16.0` adds `lobbyPartition=v1`: a grid ID alone, or a blueprint, places the station in a new lobby-mode partition, and `position` becomes optional. It also adds `LobbyAnchor.Dedicated`, `PartitionSummary.Lobby` and `GET /admin/v1/lobby/site` (`LobbySite`).

Package `0.14.0` adds `RollContract.cs`, the optional `Revision` of a managed `NodePlan` and capability `roll=v1`:
`GET /admin/v1/roll`, `POST /admin/v1/roll` and `POST /admin/v1/roll/abort` start, follow and stop an online roll onto
a candidate revision (SE-2095). See "Roll" in the cluster repository's `Docs/Gateway/ManagedDeployment.md`.

Package `0.15.0` adds `kickDelaySeconds` to player access policies. Gateways
advertise support as `playerAccessGrace=v1` and restricted lobby sessions as `playerAccessLobby=v1`. The HTTP wire protocol remains v1.

Package `0.17.0` adds capability `lobbySpawn=v1`: `LobbySpawn` and `LobbySpawnBlock`, the optional
`LobbyStatus.Spawn`, and `spawn*` keys in the `PUT /admin/v1/lobby` operation result. Guests land at a working respawn
block on the lobby station; an administrator marks the primary one with `[lobby-spawn]` in its Custom Data.

Package `0.21.0` adds capability `units=v1`: `GET /admin/v1/units` (filtered by `node` and `state`),
`GET /admin/v1/units/{unit}` and `GET /admin/v1/units/at`, the unit counts in `ClusterCounts.Units`, the units each node simulates in `OperatorNode.Units`, and the player's
character and carrier unit in `ClientSummary`. With `lobbyUnit=v1`, `LobbyAnchor.Unit` names the unit that holds the
lobby station.

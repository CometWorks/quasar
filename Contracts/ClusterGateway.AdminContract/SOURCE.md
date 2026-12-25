# Cluster Registry contract source pin

The base admin contract 0.11.0 is mirrored from the public CometWorks/cluster
repository at commit `d33cd2fdc9a7c588e2d066a511fb1542f50aca7f`. HTTP wire protocol remains v1.
This feature revision combines offline compensation, client diagnostics, rotation
and player moderation with the current executor and deployment contracts.

Contract 0.12.0 staged a player-access extension on top of this pin:
`AdminContract.cs` adds `PUT /admin/v1/players/access` and
`PlayerAccessContract.cs` defines its expiring policy/status payloads. These two
files match the companion Cluster implementation prepared from the same base;
the extension has not yet acquired an immutable published upstream commit.
Keep it capability-gated until that package is published. Do not represent the
extended files as byte-for-byte copies from the base commit.

Source: https://github.com/CometWorks/cluster/tree/d33cd2fdc9a7c588e2d066a511fb1542f50aca7f

Build as a project reference. No private feed or neighboring checkout is required.
Refresh the DTO sources and wire fixtures together. Release and DTO package versions
are independent; this pin does not change the Quasar application version.

- Prior 0.12.0 `AdminContract.cs` from `ClusterRegistry.AdminContract/AdminContract.cs`: SHA-256 `6d3748e9cb77d35c28ef38dd0dacc94d3fc60fb9e51daf7150f911cee7e3fe2b`.
- New `PlayerAccessContract.cs` from `ClusterRegistry.AdminContract/PlayerAccessContract.cs`: SHA-256 `6f90c1efe8d4cee07b65c1cdf3620dab34b8022f304087afa9625b905f3739a5`.
- `ExecutorContract.cs` from `ClusterRegistry.AdminContract/ExecutorContract.cs`: SHA-256 `935b12c565216281a27a1ab0dc0a97aac7d7cd570b30ff9a4b3684ebe313bea4`.
- `OfflineContract.cs` from `ClusterRegistry.AdminContract/OfflineContract.cs`: SHA-256 `55ae39e90872b29285b56de25496701fc6ff7e4dd41e75f042475b834e31b21c`.
- `RotationContract.cs` from `ClusterRegistry.AdminContract/RotationContract.cs`: SHA-256 `846ff9b5bd50aa2347dc57e37130eaeaea16b9bb979fc63154a5e266731dca06`.
- `DiagnosticsModels.cs` from `Shared/Cluster/Diagnostics/Protocol/DiagnosticsModels.cs`: SHA-256 `bb7464f4f8b776b5504fb02b73b36af9bbeb2456739d1bf67ea99938a5a6d967`.
- `PlayerModerationContract.cs` from `ClusterRegistry.AdminContract/PlayerModerationContract.cs`: SHA-256 `73d996e804d165324f89d8141b82544951ccda9065efa0d6fa7ae907b7bacff1`.

## Lobby contract 0.13.0

The original lobby DTO source matched `CometWorks/cluster@acc16c44ca9b8da726ef9e7f73eb5ca0255a543d` byte for byte.
Its SHA-256 was `3f2fe2114a29c88f52a0199ef845158a7fa4a4971231c3b42989541f4fdd4b3a`. The operation list adds
`GET /admin/v1/lobby` and `PUT /admin/v1/lobby` to the existing Quasar contract.
The wire protocol is v1. Quasar discovers support through `lobbyAnchor=v1`
and the individual advertised operations.

[Upstream lobby DTOs](https://github.com/CometWorks/cluster/blob/acc16c44ca9b8da726ef9e7f73eb5ca0255a543d/ClusterRegistry.AdminContract/LobbyContract.cs)

The current `LobbyContract.cs` mirrors the companion Cluster feature commit
`aa9501e90112e47e6edab3885a8fd2b0f868755d`. Its SHA-256 is
`ca3803f5b6468622b0281dfb49bf06e8356710a9ed15f9ab24e1c330f7bf96f9`.
Gateways advertising `lobbyMove=v1` accept a destination for an existing grid.

## Roll contract 0.14.0

`RollContract.cs` matches `ClusterRegistry.AdminContract/RollContract.cs` of the cluster branch `se2095-roll-mode`
(SE-2095) byte for byte, SHA-256 `317426c8e890c52c25de866bb13cfb59dfaca6cdcaa9232fc26ee67c6e9fbadf`. `AdminContract.cs`
adds the three roll operations and the optional `NodePlan.Revision`. The branch has no merged upstream commit yet;
pin it here once it is merged. Quasar discovers support through `roll=v1`.

## Player access grace contract 0.15.0

`PlayerAccessContract.cs` adds the optional `KickDelaySeconds` field. It matches
the companion Cluster implementation at `d5d4e102a8c22cfdd3ff3a4e03527ed7470c2e57`.
Its SHA-256 is `2bdd87706ed7fa250382e82d5bd15320f8103755a0db17b6963e5183e8af4623`.
Quasar discovers the delay through `playerAccessGrace=v1` and guest admission through `playerAccessLobby=v1`.

## Lobby partition contract 0.16.0

`LobbyContract.cs` matches `ClusterRegistry.AdminContract/LobbyContract.cs` at
`CometWorks/cluster@733b98ba` (#289) byte for byte. Its SHA-256 is
`975d3da2367d06e3ec3c70ee90fec96b69c169633efc6bf5731eb87d12e55edb`.
It adds `LobbyAnchor.Dedicated` and `LobbySite`, makes the position optional and rejects in-place adoption.
`AdminContract.cs` adds `GET /admin/v1/lobby/site` and the trailing `PartitionSummary.Lobby` field.
Quasar discovers support through `lobbyPartition=v1`. With older Gateways it still sends the in-place and move forms.

[Upstream lobby DTOs](https://github.com/CometWorks/cluster/blob/733b98ba/ClusterRegistry.AdminContract/LobbyContract.cs)

## Lobby spawn contract 0.17.0

`LobbyContract.cs` matches `ClusterRegistry.AdminContract/LobbyContract.cs` at
`CometWorks/cluster@c63ea4534d8fb1c221daa89bf60f333f8a782b57` (#301, Cluster 0.3.49) byte for byte. Its SHA-256 is
`8494e0f6d94b5a156de594c9fc2ebf4a06e7003df2306f4f9977257edf7e5f34`.
It adds `LobbySpawn`, `LobbySpawnBlock` and the optional `LobbyStatus.Spawn`. `AdminContract.cs` is unchanged.
Quasar discovers support through `lobbySpawn=v1`; older Gateways omit `spawn`.

[Upstream lobby DTOs](https://github.com/CometWorks/cluster/blob/c63ea4534d8fb1c221daa89bf60f333f8a782b57/ClusterRegistry.AdminContract/LobbyContract.cs)

## Roll confirm and rollback contract 0.18.0

`RollContract.cs` matches `ClusterRegistry.AdminContract/RollContract.cs` of the cluster branch
`se-2097-online-rollback` (SE-2097) byte for byte, SHA-256 `8d13f041dc2701b051c846ba0af2044a403f68b09f1cb528e83ef181e8a96c0f`. It adds `RollState.RolledBack` and
`RollState.Confirmed` and the trailing `RollStatus.Back` and `RollStatus.From`. `AdminContract.cs` adds
`POST /admin/v1/roll/rollback` and `POST /admin/v1/roll/confirm`, and `WorldAuthoritySwapRequest` of the SE-2096 swap
as it is in the cluster's `AdminContract.cs`, for Quasar's `wa-swap` command. Quasar discovers support through
`rollBack=v1`.
Pin it here once the branch is merged.

## Units contract 0.21.0

The version follows the cluster package, which used 0.19.0 and 0.20.0 for changes Quasar does not mirror.
`UnitContract.cs` matches `ClusterRegistry.AdminContract/UnitContract.cs` of the cluster branch `SE-2946-delete-partitions`
at `CometWorks/cluster@a945fe5d0e02961e952369325335e2921b3163b1` (the units-only release) byte for byte, SHA-256
`c8bb2d7d9a823df0e0ef5372aaec4bfdb279726378482a2b47199ace7c98d471`. It defines `UnitState`, `UnitSummary`,
`UnitDetails`, `UnitAtPosition` and `UnitCounts`. `AdminContract.cs` adds `GET /admin/v1/units`,
`GET /admin/v1/units/at` and `GET /admin/v1/units/{unit}`, the trailing `ClientSummary.Character` and
`ClientSummary.CarrierUnit`, `ClusterCounts.Units` and `OperatorNode.Units`. `LobbyContract.cs` adds `LobbyAnchor.Unit`. Quasar discovers
support through `units=v1` and `lobbyUnit=v1`; older Gateways leave the new fields null or 0.
`AdminContract.cs` and `LobbyContract.cs` are not copies of that commit: they keep Quasar's own layout and the fields of
older Gateways, and differ from it in comments and formatting. The wire shapes of the unit and lobby DTOs are the same.
Move the pin to the merge commit once the branch is merged.

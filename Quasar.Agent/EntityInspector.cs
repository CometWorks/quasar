using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using PluginSdk.Clustering;
using Magnetar.Protocol.Model;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;

namespace Quasar.Agent
{
    /// <summary>
    /// Maps live <see cref="MyEntity"/> servers to transport-friendly
    /// <see cref="EntitySummary"/> DTOs and applies the admin entity filter.
    /// Every member must be called on the game thread.
    /// </summary>
    internal static class EntityInspector
    {
        private const int DefaultLimit = 500;
        private const int MaxLimit = 2000;

        public static EntityListResult Query(EntityListFilter filter, bool clusterMode = false) =>
            Query(MyEntities.GetEntities(), filter, clusterMode);

        internal static EntityListResult Query(IEnumerable<MyEntity> entities, EntityListFilter filter, bool clusterMode)
        {
            filter = filter ?? new EntityListFilter();

            var totalEntityCount = 0;

            var matches = new List<EntitySummary>();
            if (entities != null)
            {
                foreach (var entity in entities)
                {
                    // Projectors and mods register preview objects alongside live world entities.
                    if (entity == null || entity.IsPreview)
                        continue;

                    totalEntityCount++;
                    EntitySummary summary;
                    try
                    {
                        summary = TryMap(entity);
                    }
                    catch
                    {
                        summary = null;
                    }

                    if (summary == null)
                        continue;

                    if (clusterMode)
                        summary.ClusterResidence = ClusterResidence(summary.EntityId);

                    if (!MatchesType(summary, filter.TypeTag))
                        continue;

                    if (!MatchesSearch(summary, filter.Search))
                        continue;

                    matches.Add(summary);
                }
            }

            // Largest first — the entities an admin most likely cares about float to the top.
            matches.Sort((left, right) =>
            {
                var sizeOrder = right.SizeMeters.CompareTo(left.SizeMeters);
                return sizeOrder != 0 ? sizeOrder : left.EntityId.CompareTo(right.EntityId);
            });

            var offset = Math.Max(0, filter.Offset);
            var limit = filter.Limit <= 0 ? DefaultLimit : Math.Min(filter.Limit, MaxLimit);
            var page = matches.Skip(offset).Take(limit).ToList();

            return new EntityListResult
            {
                Entities = page,
                TotalCount = matches.Count,
                TotalEntityCount = totalEntityCount,
                CapturedAtUtc = DateTimeOffset.UtcNow,
            };
        }

        public static bool TryDelete(long entityId, out string message)
        {
            if (!MyEntities.TryGetEntityById(entityId, out var entity) || entity == null)
            {
                message = $"Entity {entityId} no longer exists.";
                return false;
            }

            var label = Describe(entity);
            entity.Close();
            message = $"Deleted {label}.";
            return true;
        }

        /// <summary>
        /// The Alt-F10 Entity List row actions with vanilla semantics: Stop, Depower and Power go through
        /// <see cref="MyEntityList.ProceedEntityAction"/>; Remove owner gives the blocks of the grid and its
        /// mechanically connected subgrids to nobody.
        /// </summary>
        public static bool TryApply(long entityId, EntityAction action, out string message)
        {
            if (!MyEntities.TryGetEntityById(entityId, out var entity) || entity == null || entity.MarkedForClose)
            {
                message = $"Entity {entityId} no longer exists.";
                return false;
            }

            var label = Describe(entity);
            var grid = entity as MyCubeGrid;
            switch (action)
            {
                case EntityAction.Stop:
                    if (entity.Physics == null)
                    {
                        message = $"{label} has no physics to stop.";
                        return false;
                    }
                    MyEntityList.ProceedEntityAction(entity, MyEntityList.EntityListAction.Stop);
                    message = $"Stopped {label}.";
                    return true;

                case EntityAction.Depower when grid != null:
                    MyEntityList.ProceedEntityAction(grid, MyEntityList.EntityListAction.Depower);
                    message = $"Depowered {label}.";
                    return true;

                case EntityAction.PowerOn when grid != null:
                    MyEntityList.ProceedEntityAction(grid, MyEntityList.EntityListAction.Power);
                    message = $"Powered on {label}.";
                    return true;

                case EntityAction.RemoveOwner when grid != null:
                    foreach (var node in MyCubeGridGroups.Static.GetGroups(GridLinkTypeEnum.Mechanical).GetGroupNodes(grid))
                        node.ChangeGridOwnership(0, MyOwnershipShareModeEnum.None);
                    message = $"Removed the owner of {label}.";
                    return true;

                case EntityAction.Depower:
                case EntityAction.PowerOn:
                case EntityAction.RemoveOwner:
                    message = $"{label} is not a grid.";
                    return false;

                default:
                    message = $"Unknown entity action '{action}'.";
                    return false;
            }
        }

        internal static string ClusterResidence(long entityId)
        {
            try { return ReadClusterResidence(entityId); }
            catch { return "Unknown"; }
        }

        // Keep missing/older SDK capabilities inside the guarded call. Never guess ownership.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string ReadClusterResidence(long entityId)
        {
            var provider = PluginCluster.Current;
            if (provider?.Context?.Available != true || !(provider is IPluginClusterViewProvider views))
                return "Unknown";
            return views.LocateEntity(entityId)?.Residence.ToString() ?? "Unknown";
        }

        private static EntitySummary TryMap(MyEntity entity)
        {
            if (entity == null || entity.MarkedForClose)
                return null;

            switch (entity)
            {
                case MyCubeGrid grid:
                    return MapGrid(grid);
                case MyCharacter character:
                    return MapCharacter(character);
                case MyFloatingObject floating:
                    return MapFloating(floating);
                case MyVoxelBase voxel:
                    return MapVoxel(voxel);
                default:
                    // Skip child/attached entities (subparts, seated occupants, …) so the
                    // catch-all bucket only ever lists standalone world roots.
                    return entity.Parent != null ? null : MapOther(entity);
            }
        }

        private static EntitySummary MapGrid(MyCubeGrid grid)
        {
            var summary = NewSummary(grid, "Grid");
            summary.DisplayName = FirstNonEmpty(grid.DisplayName, $"Grid {grid.EntityId}");
            summary.BlockCount = grid.BlocksCount;
            summary.Pcu = grid.BlocksPCU;

            var size = grid.GridSizeEnum == MyCubeSize.Large ? "Large" : "Small";
            summary.SubType = size + (grid.IsStatic ? "Static" : "Ship");

            var owners = grid.BigOwners;
            if (owners != null && owners.Count > 0)
            {
                ResolveOwner(owners[0], summary);
                summary.BigOwnerSteamIds = BigOwnerSteamIds(owners);
            }

            return summary;
        }

        private static EntitySummary MapCharacter(MyCharacter character)
        {
            var summary = NewSummary(character, "Character");
            summary.DisplayName = FirstNonEmpty(character.DisplayName, $"Character {character.EntityId}");

            string subType = "Character";
            try
            {
                if (character.IsDead)
                    subType = "Corpse";
                else if (character.IsBot)
                    subType = "Bot";
                else
                    subType = "Player";
            }
            catch
            {
            }

            summary.SubType = subType;

            try
            {
                var identityId = character.GetPlayerIdentityId();
                if (identityId != 0)
                    ResolveOwner(identityId, summary);
            }
            catch
            {
            }

            return summary;
        }

        private static EntitySummary MapFloating(MyFloatingObject floating)
        {
            var summary = NewSummary(floating, "Float");

            var itemName = "Item";
            try
            {
                summary.SubType = floating.Item.Content?.SubtypeName ?? string.Empty;
                itemName = FirstNonEmpty(floating.ItemDefinition?.DisplayNameText,
                    FirstNonEmpty(summary.SubType, itemName));
            }
            catch
            {
            }

            summary.DisplayName = itemName;

            try
            {
                summary.ItemAmount = (decimal)floating.Amount.Value;
            }
            catch
            {
            }

            return summary;
        }

        private static EntitySummary MapVoxel(MyVoxelBase voxel)
        {
            if (voxel.GetType().Name == "MyVoxelPhysics")
                return null;

            var summary = NewSummary(voxel, "Voxel");
            summary.DisplayName = FirstNonEmpty(voxel.StorageName, $"Voxel {voxel.EntityId}");
            summary.SubType = voxel.GetType().Name.IndexOf("Planet", StringComparison.OrdinalIgnoreCase) >= 0
                ? "Planet"
                : "Asteroid";
            return summary;
        }

        private static EntitySummary MapOther(MyEntity entity)
        {
            var summary = NewSummary(entity, "Other");
            var typeName = entity.GetType().Name;
            summary.DisplayName = FirstNonEmpty(entity.DisplayName, typeName);
            summary.SubType = typeName;
            return summary;
        }

        private static EntitySummary NewSummary(MyEntity entity, string typeTag)
        {
            var summary = new EntitySummary
            {
                EntityId = entity.EntityId,
                TypeTag = typeTag,
            };

            try
            {
                var position = entity.PositionComp.GetPosition();
                summary.PositionX = position.X;
                summary.PositionY = position.Y;
                summary.PositionZ = position.Z;

                var aabb = entity.PositionComp.WorldAABB;
                summary.AabbMinX = aabb.Min.X;
                summary.AabbMinY = aabb.Min.Y;
                summary.AabbMinZ = aabb.Min.Z;
                summary.AabbMaxX = aabb.Max.X;
                summary.AabbMaxY = aabb.Max.Y;
                summary.AabbMaxZ = aabb.Max.Z;

                var sizeVector = aabb.Max - aabb.Min;
                summary.SizeMeters = Math.Max(sizeVector.X, Math.Max(sizeVector.Y, sizeVector.Z));

            }
            catch
            {
            }

            return summary;
        }

        private static void ResolveOwner(long identityId, EntitySummary summary)
        {
            var players = MySession.Static?.Players;
            if (players == null || identityId == 0)
                return;

            var identity = players.TryGetIdentity(identityId);
            if (identity != null && !string.IsNullOrEmpty(identity.DisplayName))
                summary.OwnerName = identity.DisplayName;

            if (players.TryGetPlayerId(identityId, out var playerId) && playerId.SteamId != 0)
                summary.OwnerSteamId = playerId.SteamId;
        }

        private static List<ulong> BigOwnerSteamIds(List<long> owners)
        {
            var result = new List<ulong>();
            var players = MySession.Static?.Players;
            if (players == null)
                return result;

            foreach (var identityId in owners)
            {
                if (players.TryGetPlayerId(identityId, out var playerId) && playerId.SteamId != 0
                    && !result.Contains(playerId.SteamId))
                    result.Add(playerId.SteamId);
            }

            return result;
        }

        /// <summary>
        /// The nearest grid or character this process owns within the radius. On a cluster only
        /// entities in this node's partitions count (<c>Local</c>), so the nodes can be compared.
        /// </summary>
        public static PositionOwnerResult NearestOwned(PositionOwnerRequest request, bool clusterMode)
        {
            var center = new VRageMath.Vector3D(request.X, request.Y, request.Z);
            var candidates = new List<KeyValuePair<double, long>>();
            var entities = MyEntities.GetEntities();
            foreach (var entity in entities ?? Enumerable.Empty<MyEntity>())
            {
                if (entity == null || entity.MarkedForClose || !(entity is MyCubeGrid || entity is MyCharacter))
                    continue;

                var distance = VRageMath.Vector3D.Distance(entity.PositionComp.GetPosition(), center);
                if (distance <= request.RadiusMeters)
                    candidates.Add(new KeyValuePair<double, long>(distance, entity.EntityId));
            }

            foreach (var candidate in candidates.OrderBy(pair => pair.Key))
            {
                if (clusterMode && ClusterResidence(candidate.Value) != "Local")
                    continue;

                return new PositionOwnerResult { Found = true, DistanceMeters = candidate.Key, EntityId = candidate.Value };
            }

            return new PositionOwnerResult();
        }

        private static bool MatchesType(EntitySummary summary, string typeTag)
        {
            if (string.IsNullOrWhiteSpace(typeTag) ||
                string.Equals(typeTag, "All", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(summary.TypeTag, typeTag, StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesSearch(EntitySummary summary, string search)
        {
            search = search?.Trim();
            if (string.IsNullOrEmpty(search))
                return true;

            return (summary.DisplayName?.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                   || (summary.OwnerName?.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                   || summary.EntityId.ToString().IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string Describe(MyEntity entity)
        {
            var name = FirstNonEmpty(entity.DisplayName, entity.GetType().Name);
            return $"{name} (#{entity.EntityId})";
        }

        private static string FirstNonEmpty(string value, string fallback)
        {
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }
    }
}

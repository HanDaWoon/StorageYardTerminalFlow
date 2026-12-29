using Game.Common;
using Game.Objects;
using Game.Pathfind;
using Game.Tools;
using Game.Vehicles;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using CarData = Game.Prefabs.CarData;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace StorageYardTerminalFlow
{
    public sealed partial class Flow
    {
        private struct Counters
        {
            public int Ends, YardTicks, SameDestination, Native, Stable, PrivateLane, AtPoint, Spawn, Slow, Changed, Returning;
            public int ZoneYard, ZoneRail, NoClearance;
        }

        [BurstCompile]
        private partial struct ArrivalJob : IJobChunk
        {
            public FixedList128Bytes<Entity> Allowed;
            public bool Zones, Coordinated, Diagnostics;
            public NativeArray<Counters> Stats;
            public NativeList<Entity> Serviced;
            public ComponentTypeHandle<CarCurrentLane> Lanes;
            [ReadOnly] public ComponentTypeHandle<DeliveryTruck> Truck;
            [ReadOnly] public ComponentTypeHandle<PathOwner> Paths;
            [ReadOnly] public ComponentTypeHandle<PathInformation> Info;
            [ReadOnly] public ComponentTypeHandle<Target> Targets;
            [ReadOnly] public ComponentTypeHandle<Moving> Moves;
            [ReadOnly] public ComponentLookup<Transform> Positions;
            [ReadOnly] public ComponentLookup<SpawnLocation> Spawn;
            [ReadOnly] public ComponentLookup<Game.Net.CarLane> Roads;
            [ReadOnly] public ComponentTypeHandle<CarNavigation> Navigation;
            [ReadOnly] public BufferTypeHandle<CarNavigationLane> Upcoming;
            [ReadOnly] public EntityTypeHandle Ids;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<CarData> Data;
            [ReadOnly] public ComponentLookup<Owner> Owners;
            [ReadOnly] public ComponentLookup<Deleted> Deleted;
            [ReadOnly] public ComponentLookup<Temp> Temp;

            private const DeliveryTruckFlags Skip = DeliveryTruckFlags.DummyTraffic |
                DeliveryTruckFlags.TransactionCancelled | DeliveryTruckFlags.UpkeepDelivery;

            public bool IsYard(Entity id)
            {
                if (!Prefabs.TryGetComponent(id, out var p)) return false;
                for (int j = 0; j < Allowed.Length; j++)
                    if (Allowed[j] == p.m_Prefab) return !Deleted.HasComponent(id) && !Temp.HasComponent(id);
                return false;
            }

            public void Execute(in ArchetypeChunk chunk, int chunkIndex, bool useEnabledMask, in v128 enabledMask)
            {
                var rows = new ChunkEntityEnumerator(useEnabledMask, enabledMask, chunk.Count);
                var lanes = chunk.GetNativeArray(ref Lanes);
                var trucks = chunk.GetNativeArray(ref Truck);
                var targets = chunk.GetNativeArray(ref Targets);
                var infos = chunk.GetNativeArray(ref Info);
                var paths = chunk.GetNativeArray(ref Paths);
                var moves = chunk.GetNativeArray(ref Moves);
                var nav = chunk.GetNativeArray(ref Navigation);
                var upcoming = chunk.GetBufferAccessor(ref Upcoming);
                var ids = chunk.GetNativeArray(Ids);
                var stats = Stats[0];
                while (rows.NextEntityIndex(out int i))
                {
                    var lane = lanes[i];
                    var state = trucks[i].m_State;
                    if ((state & Skip) != 0) continue;
                    bool atEnd = (lane.m_LaneFlags & CarLaneFlags.EndOfPath) != 0;
                    var tail = upcoming[i];
                    if (!atEnd)
                    {
                        // Cheap rejection before any entity lookups. Most trucks
                        // in town have no final bay in the navigation buffer.
                        if (!Zones || !Candidate(state, tail, moves[i].m_Velocity)) continue;
                    }
                    else stats.Ends++;
                    Entity yard = targets[i].m_Target;
                    if (!IsYard(yard)) continue;
                    stats.YardTicks++;
                    if (infos[i].m_Destination != yard) continue;
                    stats.SameDestination++;
                    if ((lane.m_LaneFlags & CarLaneFlags.EndReached) != 0) { stats.Native++; continue; }
                    if ((lane.m_LaneFlags & Reject) != 0 || lane.m_ChangeLane != Entity.Null ||
                        (paths[i].m_State & ~(PathFlags.Debug | PathFlags.WantsEvent)) != 0 ||
                        (atEnd && tail.Length != 0)) continue;
                    stats.Stable++;
                    if (!Inside(lane.m_Lane, yard)) continue;
                    stats.PrivateLane++;
                    if (!PassRules.Forward(nav[i].m_MaxSpeed) || !Prefabs.TryGetComponent(ids[i], out var prefab) ||
                        !Data.TryGetComponent(prefab.m_Prefab, out var data)) continue;
                    if (!atEnd)
                    {
                        if (!LoadingZone(ids[i], yard, lane, tail, moves[i].m_Velocity, ref stats)) continue;
                    }
                    else
                    {
                        bool inbound = (state & DeliveryTruckFlags.Returning) == 0;
                        bool transformStop = (lane.m_LaneFlags & CarLaneFlags.TransformTarget) != 0;
                        // Only the coordinator may authorize an early inbound
                        // bay arrival. Its direct rig-pair test is independent
                        // of stale lane and moving-object spatial indices.
                        if (inbound && Coordinated && Improved && transformStop) continue;
                        if (inbound && ((lane.m_LaneFlags & Invalid) != 0 || !EligibleDelivery(ids[i]) ||
                            (transformStop && !Bay(lane.m_Lane, yard, out _, out _)))) continue;
                        // At a checked bay use the same tolerance as the dock scan.
                        float3 endpoint;
                        if ((lane.m_LaneFlags & CarLaneFlags.TransformTarget) != 0)
                        {
                            if (!Spawn.HasComponent(lane.m_Lane) ||
                                !Positions.TryGetComponent(lane.m_Lane, out var bay)) continue;
                            endpoint = bay.m_Position;
                            stats.Spawn++;
                        }
                        else
                        {
                            if (!Roads.HasComponent(lane.m_Lane) ||
                                !(math.abs(lane.m_CurvePosition.x - lane.m_CurvePosition.z) <= 0.0001f)) continue;
                            endpoint = nav[i].m_TargetPosition;
                        }
                        stats.AtPoint++;
                        if (!(math.lengthsq(moves[i].m_Velocity) <= 2.2f * 2.2f)) continue;
                        stats.Slow++;
                        var transform = Positions[ids[i]];
                        float pivot = data.m_PivotOffset;
                        float3 origin = transform.m_Position;
                        if (pivot < 0) origin += math.rotate(transform.m_Rotation, new float3(0, 0, pivot));
                        bool dock = Coordinated && inbound && transformStop;
                        float radius = (dock ? 3.5f : 2.5f) + math.min(math.abs(pivot), 5f);
                        if (!(math.distancesq(origin, endpoint) <= radius * radius)) continue;
                        if ((Zones || Coordinated) && !SpaceAvailable(ids[i], lane.m_Lane)) { stats.NoClearance++; continue; }
                    }
                    lane.m_LaneFlags |= CarLaneFlags.EndOfPath | CarLaneFlags.EndReached;
                    lanes[i] = lane;
                    stats.Changed++;
                    if ((trucks[i].m_State & DeliveryTruckFlags.Returning) != 0) stats.Returning++;
                    if (Diagnostics) Serviced.Add(yard);
                }
                if (Diagnostics) Stats[0] = stats;
            }
        }
    }
}

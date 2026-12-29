using Game.Buildings;
using Game.Objects;
using Game.Simulation;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using RoadFlags = Game.Net.CarLaneFlags;
using Curve = Game.Net.Curve;

namespace StorageYardTerminalFlow
{
    public sealed partial class Flow
    {
        private partial struct ArrivalJob
        {
            public Entity Terminal, Transfer;
            public bool Improved;
            [ReadOnly] public ComponentLookup<Curve> Curves;
            [ReadOnly] public BufferLookup<SpawnLocationElement> Bays;
            [ReadOnly] public BufferLookup<ServiceDispatch> Dispatch;
            [ReadOnly] public ComponentLookup<Unspawned> Hidden;

            private const CarLaneFlags Reject = CarLaneFlags.ParkingSpace | CarLaneFlags.Waypoint |
                CarLaneFlags.Obsolete | CarLaneFlags.IsBlocked | CarLaneFlags.Interruption |
                CarLaneFlags.Area | CarLaneFlags.ResetSpeed;
            private const CarLaneFlags BayEnd = CarLaneFlags.EndOfPath | CarLaneFlags.TransformTarget;
            private const CarLaneFlags UnsafeApproach = Reject | BayEnd | CarLaneFlags.EndReached |
                CarLaneFlags.ClearedForPathfind | CarLaneFlags.TurnLeft | CarLaneFlags.TurnRight |
                CarLaneFlags.EnteringRoad | CarLaneFlags.Roundabout | CarLaneFlags.IgnoreBlocker |
                CarLaneFlags.PushBlockers | CarLaneFlags.Connection;
            private const RoadFlags UnsafeRoad = RoadFlags.Forbidden | RoadFlags.LevelCrossing |
                RoadFlags.Highway | RoadFlags.PublicOnly | RoadFlags.TrafficLights | RoadFlags.Roundabout |
                RoadFlags.UTurnLeft | RoadFlags.UTurnRight;

            private static bool Candidate(DeliveryTruckFlags state, DynamicBuffer<CarNavigationLane> tail, float3 velocity)
                => (state & DeliveryTruckFlags.Returning) == 0 && tail.Length >= 1 && tail.Length <= 5 &&
                   tail[tail.Length-1].m_Flags == BayEnd && math.lengthsq(velocity) <= 2.2f * 2.2f;

            public bool Inside(Entity lane, Entity yard)
            {
                for (int n = 0; n < 5 && lane != Entity.Null; n++)
                {
                    if (Deleted.HasComponent(lane) || Temp.HasComponent(lane)) return false;
                    if (lane == yard) return true;
                    if (!Owners.TryGetComponent(lane, out var owner)) break;
                    lane = owner.m_Owner;
                }
                return false;
            }

            public bool Bay(Entity id, Entity yard, out SpawnLocation stop, out Transform pose)
            {
                pose = default;
                return Spawn.TryGetComponent(id, out stop) && stop.m_Flags == SpawnLocationFlags.AllowEnter &&
                    stop.m_AccessRestriction == yard &&
                    Roads.HasComponent(stop.m_ConnectedLane1) && Owners.TryGetComponent(id, out var owner) &&
                    owner.m_Owner == yard && !Deleted.HasComponent(id) && !Temp.HasComponent(id) &&
                    Positions.TryGetComponent(id, out pose);
            }

            private bool InRow(Entity yard, Entity end, in Approach approach)
            {
                if (!Bays.HasBuffer(yard)) return false;
                var entries = Bays[yard];
                for (int k = 0; k < entries.Length; k++)
                {
                    var item = entries[k];
                    if (item.m_Type != SpawnLocationType.SpawnLocation || item.m_SpawnLocation == end) continue;
                    if (Bay(item.m_SpawnLocation, yard, out var stop, out var pose) &&
                        Inside(stop.m_ConnectedLane1, yard) && approach.BetweenStops(pose.m_Position)) return true;
                }
                return false;
            }

            private bool OnAisle(Entity yard, Entity id, float2 span, in Approach approach,
                                 bool first, ref float3 previous)
            {
                if (!(span.x >= 0f && span.y >= span.x && span.y <= 1f) ||
                    !Roads.TryGetComponent(id, out var road) || road.m_AccessRestriction != yard ||
                    (road.m_Flags & UnsafeRoad) != 0 || !Inside(id, yard) ||
                    !Curves.TryGetComponent(id, out var curve)) return false;
                var section = Colossal.Mathematics.MathUtils.Cut(curve.m_Bezier, span);
                if (!first && !(math.distancesq(previous, section.a) <= 0.75f * 0.75f)) return false;
                previous = section.d;
                return approach.Segment(section.a, section.b, section.c, section.d);
            }

            public bool EligibleDelivery(Entity car) =>
                !Hidden.HasComponent(car) && Owners.TryGetComponent(car, out var home) &&
                Prefabs.HasComponent(home.m_Owner) && !Deleted.HasComponent(home.m_Owner) &&
                !Temp.HasComponent(home.m_Owner) && (!Dispatch.HasBuffer(car) || Dispatch[car].Length == 0);

            // A truck can hand off cargo from its own physical lane. Never
            // borrow another truck's target or clear the remaining navigation.
            public bool LoadingZone(Entity car, Entity yard, CarCurrentLane lane,
                DynamicBuffer<CarNavigationLane> nav, float3 velocity, ref Counters counts)
            {
                if ((lane.m_LaneFlags & UnsafeApproach) != 0 || !EligibleDelivery(car)) return false;

                // The tail must end at an unreserved, actual truck spawn of
                // this exact building. Only the native AI chooses the target.
                int last = nav.Length - 1;
                Entity bay = nav[last].m_Lane;
                if (!Bay(bay, yard, out var stop, out var pose)) return false;
                var cab = Positions[car];
                float3 heading = math.rotate(cab.m_Rotation, new float3(0f, 0f, 1f));
                var prefab = Prefabs[yard].m_Prefab;
                if (!Approach.TryCreate(cab.m_Position, heading, pose.m_Position,
                        math.lengthsq(velocity), out var approach, Coordinated && last == 0 && prefab == Terminal,
                        Coordinated && last == 0 && math.distancesq(cab.m_Position, pose.m_Position) <= 1.6f * 1.6f,
                        Improved && Coordinated && last == 0 && prefab != Transfer &&
                            lane.m_Lane == stop.m_ConnectedLane1)) return false;
                bool rail = prefab == Terminal || prefab == Transfer;
                // Long straight rail fingers allow staging only after turning
                // into the assigned finger. Splayed transfer bays may have
                // only a very short final segment, so also check the lead-in.
                if (rail)
                {
                    if (prefab == Terminal ? last != 0 : (last > 2 || (!approach.Near && last != 0))) return false;
                }
                else if (!approach.Near && !InRow(yard, bay, approach)) return false;

                Entity physical = lane.m_Lane;
                float2 span = lane.m_CurvePosition.xz;
                float3 previous = default;
                if (!OnAisle(yard, physical, span, approach, true, ref previous)) return false;
                for (int j = 0; j < last; j++)
                {
                    var segment = nav[j];
                    if ((segment.m_Flags & UnsafeApproach) != 0) return false;
                    physical = segment.m_Lane;
                    span = segment.m_CurvePosition;
                    if (!OnAisle(yard, physical, span, approach, false, ref previous)) return false;
                }
                // Small yards can have a second (bicycle) connection. Only the
                // primary truck connection is valid, even when both meet here.
                if (physical != stop.m_ConnectedLane1 ||
                    !(math.abs(span.y - stop.m_CurvePosition1) <= 0.001f) ||
                    !(math.distancesq(previous, pose.m_Position) <= 2.25f)) return false;
                if (!SpaceAvailable(car, lane.m_Lane)) { counts.NoClearance++; return false; }
                if (rail) counts.ZoneRail++; else counts.ZoneYard++;
                return true;
            }
        }
    }
}

using System.Collections.Generic;
using Game.Common;
using Game.Objects;
using Game.Pathfind;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Debug = UnityEngine.Debug;

namespace StorageYardTerminalFlow
{
    public sealed partial class Flow
    {
        private const CarLaneFlags Arrival = CarLaneFlags.EndOfPath | CarLaneFlags.EndReached;
        private const CarLaneFlags Endpoint = CarLaneFlags.EndOfPath | CarLaneFlags.TransformTarget;
        private const CarLaneFlags Invalid = CarLaneFlags.Waypoint | CarLaneFlags.ParkingSpace |
            CarLaneFlags.Obsolete | CarLaneFlags.Interruption | CarLaneFlags.Area | CarLaneFlags.Connection |
            CarLaneFlags.ResetSpeed | CarLaneFlags.ClearedForPathfind | CarLaneFlags.IsBlocked;
        private const DeliveryTruckFlags Ineligible = DeliveryTruckFlags.DummyTraffic |
            DeliveryTruckFlags.Returning | DeliveryTruckFlags.TransactionCancelled | DeliveryTruckFlags.UpkeepDelivery;

        private struct Visit
        {
            public Entity Car, Yard, Bay;
            public uint Group;
            public float Distance;
            public int Remaining;
            public bool Rail, Transfer, Ready, AtEnd, Finger, Single, Final, Moving;
        }
        private struct Plan
        {
            public Entity Car, Yard, Bay;
            public uint Group;
            public bool Hold;
            public float Limit;
        }
        private struct Undo
        {
            public Entity Car, Lane;
            public UpdateFrame Group;
            public CarLaneFlags Original;
            public bool Moved, Held;
        }
        private struct Wait
        {
            public Entity Bay;
            public uint First, Seen;
        }

        private readonly List<Visit> visits = new List<Visit>(64);
        private readonly List<Plan> plans = new List<Plan>(16);
        private readonly List<Visit> selected = new List<Visit>(8);
        private readonly List<Undo> undo = new List<Undo>(8);
        private readonly Dictionary<Entity,Wait> waiting = new Dictionary<Entity,Wait>();
        private readonly List<Entity> expired = new List<Entity>();
        private bool dockFault;
        private int yardBatches, railBatches, held, timedOut, served, failed, aligned;
        private uint dockReport;

        private void ResetDocks()
        {
            undo.Clear(); visits.Clear(); selected.Clear(); plans.Clear(); waiting.Clear(); expired.Clear();
            dockFault = false;
            yardBatches = railBatches = held = timedOut = served = failed = aligned = 0;
            dockReport = 0;
        }

        // Run after the single native delivery tick and before movement. No
        // entity query views, lookups or buffers survive a shared-group change.
        internal void RestoreGroups()
        {
            if (undo.Count == 0) return;
            var em = EntityManager;
            for (int i = undo.Count - 1; i >= 0; --i)
            {
                var u = undo[i];
                if (!em.Exists(u.Car)) { undo.RemoveAt(i); continue; }
                if (u.Moved && em.HasComponent<UpdateFrame>(u.Car))
                    em.SetSharedComponent(u.Car, u.Group);
                if (em.HasComponent<DeliveryTruck>(u.Car))
                {
                    var state = em.GetComponentData<DeliveryTruck>(u.Car).m_State;
                    if ((state & DeliveryTruckFlags.Returning) != 0)
                    {
                        if (!u.Held && (state & DeliveryTruckFlags.TransactionCancelled) == 0) served++;
                    }
                    else if (em.HasComponent<CarCurrentLane>(u.Car))
                    {
                        if (!u.Held) failed++;
                        var lane = em.GetComponentData<CarCurrentLane>(u.Car);
                        if (lane.m_Lane == u.Lane)
                        {
                            lane.m_LaneFlags = (lane.m_LaneFlags & ~Arrival) | (u.Original & Arrival);
                            em.SetComponentData(u.Car, lane);
                        }
                    }
                }
                undo.RemoveAt(i);
            }
        }

        private void DockStep(uint frame, ref ArrivalJob job)
        {
            if (dockFault) return;
            try
            {
                bool scan = (frame & 7u) == 0;
                if (scan)
                {
                    CompleteDependency();
                    trucks.ResetFilter();
                    Gather(ref job);
                    PlanDocks(frame);
                }
                if (scan && selected.Count > 0) DispatchTogether(frame);
                for (int i = 0; i < plans.Count; ++i)
                {
                    var plan = plans[i];
                    if (plan.Group != (frame & 15u)) continue;
                    if (!scan) CompleteDependency();
                    ApplyPlan(plan);
                }
                if (dockReport == 0) dockReport = frame;
                if (Mod.Diagnostics && frame - dockReport >= 2048)
                {
                    Debug.Log($"[DockSync] frame={frame} yardBatches={yardBatches} railBatches={railBatches} served={served} failed={failed} holds={held} expired={timedOut} aligned={aligned}");
                    dockReport = frame;
                    yardBatches = railBatches = held = timedOut = served = failed = aligned = 0;
                }
            }
            catch (System.Exception ex)
            {
                dockFault = true;
                RestoreGroups();
                Debug.LogError("[DockSync] coordination disabled for this load: " + ex);
            }
        }

        private void Gather(ref ArrivalJob job)
        {
            job.Improved = Mod.Improved;
            visits.Clear();
            var em = EntityManager;
            using (var ids = trucks.ToEntityArray(Allocator.Temp))
            using (var states = trucks.ToComponentDataArray<DeliveryTruck>(Allocator.Temp))
            using (var targets = trucks.ToComponentDataArray<Target>(Allocator.Temp))
            using (var lanes = trucks.ToComponentDataArray<CarCurrentLane>(Allocator.Temp))
            {
                for (int i = 0; i < ids.Length; ++i)
                {
                    if ((states[i].m_State & Ineligible) != 0) continue;
                    var lane = lanes[i];
                    if ((lane.m_LaneFlags & Invalid) != 0 || lane.m_ChangeLane != Entity.Null) continue;
                    Entity car = ids[i], yard = targets[i].m_Target;
                    if (!job.IsYard(yard) || !job.Inside(lane.m_Lane, yard) || !job.EligibleDelivery(car) ||
                        !PassRules.Forward(em.GetComponentData<CarNavigation>(car).m_MaxSpeed) ||
                        em.GetComponentData<PathInformation>(car).m_Destination != yard ||
                        (em.GetComponentData<PathOwner>(car).m_State & ~(PathFlags.Debug | PathFlags.WantsEvent)) != 0) continue;
                    var tail = em.GetBuffer<CarNavigationLane>(car, true);
                    bool atEnd = (lane.m_LaneFlags & Endpoint) == Endpoint && tail.Length == 0;
                    if (!atEnd && (tail.Length == 0 || tail.Length > 10 ||
                        tail[tail.Length - 1].m_Flags != Endpoint || (lane.m_LaneFlags & Endpoint) != 0)) continue;
                    Entity bay = atEnd ? lane.m_Lane : tail[tail.Length - 1].m_Lane;
                    if (!job.Bay(bay, yard, out var stop, out var pose)) continue;
                    var prefab = job.Prefabs[yard].m_Prefab;
                    bool rail = prefab == terminal || prefab == transfer;
                    var cab = job.Positions[car];
                    float distance = math.distance(pose.m_Position, cab.m_Position);
                    if (!(distance <= (rail ? 42f : 29f))) continue;
                    float speed2 = math.lengthsq(em.GetComponentData<Moving>(car).m_Velocity);
                    bool finalLane = !atEnd && tail.Length == 1 && lane.m_Lane == stop.m_ConnectedLane1;
                    // Start the native return request on the final braking step,
                    // before a snapped stop incurs an extra departure wait.
                    bool lastStep = job.Improved && finalLane && prefab != transfer
                        ? distance <= Approach.HandoffDistance && speed2 <= math.square(Approach.FinalSpeed(prefab == terminal, distance * distance))
                        : distance <= 1.6f && speed2 <= 3.6f * 3.6f && (atEnd || finalLane);
                    bool ready = false;
                    // A passing cab is never a ready truck. The physical-lane
                    // case validates the entire remaining route, not a radius.
                    if (atEnd)
                    {
                        if (!job.Prefabs.TryGetComponent(car, out var p) ||
                            !job.Data.TryGetComponent(p.m_Prefab, out var data)) continue;
                        float limit = 3.5f + math.min(5f, math.abs(data.m_PivotOffset));
                        ready = distance <= limit && (lastStep || speed2 <= 2.2f * 2.2f) && job.SpaceAvailable(car, lane.m_Lane);
                    }
                    else if (tail.Length <= 5 && (lastStep || speed2 <= 2.2f * 2.2f))
                    {
                        Counters scratch = default;
                        ready = job.LoadingZone(car, yard, lane, tail, em.GetComponentData<Moving>(car).m_Velocity, ref scratch);
                    }
                    visits.Add(new Visit { Car=car, Yard=yard, Bay=bay, Distance=distance, AtEnd=atEnd,
                        Transfer=prefab==transfer, Moving=speed2 >= 0.25f,
                        Final=(lastStep || (prefab==transfer && distance<=3.5f && tail.Length<=2) ||
                              (job.Improved && atEnd && distance<=3.5f) ||
                              (job.Improved && prefab==terminal && finalLane && distance<=9.6f)) &&
                              (lane.m_LaneFlags & CarLaneFlags.EndReached)==0,
                        Remaining=tail.Length, Finger=prefab==terminal && tail.Length==1 && lane.m_Lane==stop.m_ConnectedLane1,
                        Group=em.GetSharedComponent<UpdateFrame>(car).m_Index, Rail=rail, Ready=ready });
                }
            }
            for (int i = 0; i < visits.Count; ++i)
            {
                var a = visits[i];
                if (!a.Ready) continue;
                for (int j = i+1; j < visits.Count; ++j)
                {
                    var b = visits[j];
                    if (!b.Ready || a.Yard != b.Yard || job.PairClear(a.Car, b.Car)) continue;
                    a.Ready = b.Ready = false;
                    visits[i] = a;
                    visits[j] = b;
                    break;
                }
            }
        }

        private static bool Closing(in Visit v, in Visit b)
        {
            if (!v.Rail) return b.Remaining <= 2 && b.Distance <= 7f;
            if (b.Remaining > 5 || b.Distance > (b.Remaining <= 2 ? 32f : 23f)) return false;
            if (b.Ready) return true;
            if (!v.Transfer) return !Mod.Improved || b.Moving || b.Distance <= 6f;
            // The transfer station loop doubles back within range of its own
            // bays. Never pace the final metres for a cab still on that loop
            // or one that is stuck behind a queue outside the loading area.
            if (v.Distance <= 6.2f && b.Remaining >= 5 && b.Distance >= 18f) return false;
            return b.Moving || b.Distance <= 6f;
        }

        private void PlanDocks(uint frame)
        {
            plans.Clear(); selected.Clear();
            foreach (var v in visits)
            {
                bool partner = false, close = false;
                foreach (var b in visits)
                {
                    if (v.Yard != b.Yard || v.Car == b.Car) continue;
                    // The same physical stop can be shared only when the
                    // second cab is already safely on its own part of the row.
                    if (v.Ready && b.Ready) { partner = true; break; }
                    if (v.Bay == b.Bay) continue;
                    if (Closing(v,b)) close = true;
                }
                if (v.Ready && partner)
                {
                    selected.Add(v);
                    waiting.Remove(v.Car);
                    continue;
                }
                if (!close || (!v.Rail && v.Final && !v.AtEnd))
                {
                    // A truck making its last braking step at its own stop
                    // can make the handoff on this scan. No change to its pose.
                    if (v.Ready && v.Final)
                    {
                        var one = v;
                        one.Single = true;
                        selected.Add(one);
                        waiting.Remove(v.Car);
                    }
                    continue;
                }
                // Only stage a truck already at its destination. Never hold a
                // queue on an entry bend, a public road or a through lane.
                // A native arrival can be signalled between consecutive scans.
                // Arm the terminal stop early, but only hold at the actual bay.
                bool hold = v.AtEnd && (v.Ready || (v.Rail && v.Distance <= 10f));
                if (hold)
                {
                    if (!waiting.TryGetValue(v.Car, out var w) || w.Bay != v.Bay)
                        w = new Wait { Bay=v.Bay, First=frame };
                    w.Seen = frame;
                    waiting[v.Car] = w;
                    uint maxWait = v.Rail ? 96u : 8u;
                    if (frame - w.First >= maxWait)
                    {
                        if (frame - w.First == maxWait) timedOut++;
                        continue;
                    }
                }
                // A terminal's short angled approaches and its long rail
                // fingers use different radii than an inline yard.
                float slowStart = v.Rail ? 21f : 4.5f;
                if (!hold && v.Distance > slowStart) continue;
                float cap = hold && v.Ready ? 0f : v.Rail ?
                    math.sqrt(3.24f + 8f * math.max(0f, v.Distance - (v.Finger ? 10f : 7f))) :
                    math.sqrt(4f + 12f * math.max(0f, v.Distance - 2f));
                plans.Add(new Plan { Car=v.Car, Yard=v.Yard, Bay=v.Bay, Group=v.Group, Hold=hold, Limit=cap });
            }
            expired.Clear();
            foreach (var pair in waiting) if (frame - pair.Value.Seen > 32u) expired.Add(pair.Key);
            foreach (var id in expired) waiting.Remove(id);
        }

        private void ApplyPlan(Plan plan)
        {
            var em = EntityManager;
            if (!em.HasComponent<DeliveryTruck>(plan.Car) || em.HasComponent<Deleted>(plan.Car) ||
                em.HasComponent<Temp>(plan.Car) || em.HasComponent<TripSource>(plan.Car) ||
                em.HasComponent<Unspawned>(plan.Car) || em.HasComponent<OutOfControl>(plan.Car) ||
                !em.HasComponent<CarCurrentLane>(plan.Car) || !em.HasComponent<UpdateFrame>(plan.Car) ||
                em.GetSharedComponent<UpdateFrame>(plan.Car).m_Index != plan.Group ||
                !em.HasComponent<PathInformation>(plan.Car) ||
                em.GetComponentData<PathInformation>(plan.Car).m_Destination != plan.Yard ||
                (em.HasBuffer<ServiceDispatch>(plan.Car) && em.GetBuffer<ServiceDispatch>(plan.Car, true).Length != 0) ||
                !em.HasComponent<CarNavigation>(plan.Car) || !em.HasComponent<Target>(plan.Car) ||
                em.GetComponentData<Target>(plan.Car).m_Target != plan.Yard ||
                (em.GetComponentData<DeliveryTruck>(plan.Car).m_State & Ineligible) != 0 ||
                !em.HasComponent<PathOwner>(plan.Car) ||
                (em.GetComponentData<PathOwner>(plan.Car).m_State & ~(PathFlags.Debug | PathFlags.WantsEvent)) != 0) return;
            var lane = em.GetComponentData<CarCurrentLane>(plan.Car);
            if (!PassRules.Forward(em.GetComponentData<CarNavigation>(plan.Car).m_MaxSpeed)) return;
            if ((lane.m_LaneFlags & Invalid) != 0 || lane.m_ChangeLane != Entity.Null) return;
            if (!em.HasBuffer<CarNavigationLane>(plan.Car)) return;
            var tail = em.GetBuffer<CarNavigationLane>(plan.Car, true);
            if ((tail.Length == 0 ? lane.m_Lane : tail[tail.Length - 1].m_Lane) != plan.Bay) return;
            if (plan.Hold)
            {
                if (tail.Length != 0 || lane.m_Lane != plan.Bay || (lane.m_LaneFlags & Endpoint) != Endpoint) return;
                if ((lane.m_LaneFlags & CarLaneFlags.EndReached) != 0)
                {
                    undo.Add(new Undo { Car=plan.Car, Lane=lane.m_Lane, Original=lane.m_LaneFlags, Held=true });
                    lane.m_LaneFlags &= ~CarLaneFlags.EndReached;
                    em.SetComponentData(plan.Car, lane);
                    held++;
                }
            }
            var nav = em.GetComponentData<CarNavigation>(plan.Car);
            if (nav.m_MaxSpeed > plan.Limit)
            {
                nav.m_MaxSpeed = plan.Limit;
                em.SetComponentData(plan.Car, nav);
            }
        }

        private void DispatchTogether(uint frame)
        {
            var em = EntityManager;
            for (int i=0; i<selected.Count; i++)
            {
                var v = selected[i];
                var lane = em.GetComponentData<CarCurrentLane>(v.Car);
                var group = em.GetSharedComponent<UpdateFrame>(v.Car);
                bool move = group.m_Index != (frame & 15u);
                undo.Add(new Undo { Car=v.Car, Lane=lane.m_Lane, Group=group, Original=lane.m_LaneFlags, Moved=move });
                if (move) em.SetSharedComponent(v.Car, new UpdateFrame(frame & 15u));
                lane.m_LaneFlags |= Arrival;
                em.SetComponentData(v.Car, lane);
                if (v.Single) { aligned++; continue; }
                bool first = true;
                for (int k=0; k<i; ++k) if (selected[k].Yard == v.Yard) { first=false; break; }
                if (first) { if (v.Rail) railBatches++; else yardBatches++; }
                if (Mod.Diagnostics)
                    Debug.Log($"[DockPair] frame={frame} yard={v.Yard.Index} rail={v.Rail} truck={v.Car.Index} bay={v.Bay.Index} distance={v.Distance:F2}");
            }
        }
    }
}

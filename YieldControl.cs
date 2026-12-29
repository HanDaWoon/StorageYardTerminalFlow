using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Objects;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Debug = UnityEngine.Debug;
using PrefabRef = Game.Prefabs.PrefabRef;
using PrefabSystem = Game.Prefabs.PrefabSystem;
using Geometry = Game.Prefabs.ObjectGeometryData;

namespace StorageYardTerminalFlow
{
    // A spawn target does not necessarily have a LaneObject buffer. Keep a
    // short-lived list of physical trucks per facility, including returning
    // trucks, and read their actual transforms at the moving truck's tick.
    public sealed partial class YieldControl : GameSystemBase
    {
        private EntityQuery all, group, buildings;
        private SimulationSystem sim;
        private PrefabSystem prefabs;
        private FixedList128Bytes<Entity> allowed;
        private NativeParallelMultiHashMap<Entity, Entity> traffic;
        private NativeArray<Lease> leases;
        private NativeArray<Counts> stats;
        private uint lastScan, lastLog;
        private bool fresh;

        private struct Counts { public int Seen, In, Out, Released, Clearing, Other, Approach, Egress, Bypass; }
        private struct Lease { public Entity Car; public uint First, Last; }

        protected override void OnCreate()
        {
            base.OnCreate();
            sim = World.GetOrCreateSystemManaged<SimulationSystem>();
            prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            buildings = GetEntityQuery(ComponentType.ReadOnly<Game.Prefabs.BuildingData>(),
                ComponentType.ReadOnly<Game.Prefabs.CargoTransportStationData>());
            var none = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                ComponentType.ReadOnly<TripSource>(), ComponentType.ReadOnly<Unspawned>(),
                ComponentType.ReadOnly<OutOfControl>() };
            all = GetEntityQuery(new EntityQueryDesc { None = none, All = new[] {
                ComponentType.ReadOnly<DeliveryTruck>(), ComponentType.ReadOnly<Car>(),
                ComponentType.ReadOnly<CarCurrentLane>(), ComponentType.ReadOnly<Transform>() } });
            group = GetEntityQuery(new EntityQueryDesc { None = none, All = new[] {
                ComponentType.ReadOnly<DeliveryTruck>(), ComponentType.ReadOnly<Car>(),
                ComponentType.ReadOnly<CarCurrentLane>(), ComponentType.ReadOnly<Transform>(),
                ComponentType.ReadOnly<UpdateFrame>(), ComponentType.ReadWrite<CarNavigation>() } });
            JobChunkExtensions.EarlyJobInit<Gather>();
            JobChunkExtensions.EarlyJobInit<Pace>();
            traffic = new NativeParallelMultiHashMap<Entity, Entity>(1024, Allocator.Persistent);
            leases = new NativeArray<Lease>(4096, Allocator.Persistent);
            stats = new NativeArray<Counts>(1, Allocator.Persistent);
            fresh = true;
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            CompleteDependency();
            fresh = true;
            allowed.Clear();
            traffic.Clear();
            stats[0] = default;
            for (int i = 0; i < leases.Length; i++) leases[i] = default;
        }

        protected override void OnDestroy()
        {
            CompleteDependency();
            if (traffic.IsCreated) traffic.Dispose();
            if (leases.IsCreated) leases.Dispose();
            if (stats.IsCreated) stats.Dispose();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            if (Mod.Level < 3 || !Game.SceneFlow.GameManager.instance.gameMode.IsGame())
            { fresh = true; return; }
            uint frame = sim.frameIndex;
            if (fresh)
            {
                allowed.Clear();
                using (var list = buildings.ToEntityArray(Allocator.Temp))
                foreach (var id in list)
                {
                    string name = prefabs.GetPrefabName(id);
                    if (name == "ContainerYard01" || name == "ContainerYard02" || name == "ContainerYard03" ||
                        name == "CargoTrainTerminal01" || name == "CargoTrainTerminal02")
                        if (allowed.Length < allowed.Capacity) allowed.Add(id);
                }
                lastLog = frame;
                fresh = false;
                lastScan = unchecked(frame - 16u);
            }
            if (allowed.Length == 0) return;
            if (Mod.Diagnostics && unchecked(frame - lastLog) >= 2048u)
            {
                CompleteDependency();
                var s = stats[0];
                Debug.Log($"[DockYield] frame={frame} checked={s.Seen} inbound={s.In} outbound={s.Out} released={s.Released} clearing={s.Clearing} other={s.Other} approach={s.Approach} egress={s.Egress} bypass={s.Bypass}");
                stats[0] = default;
                lastLog = frame;
            }
            var lookup = new Facilities {
                Allowed = allowed, Prefabs = GetComponentLookup<PrefabRef>(true),
                Owners = GetComponentLookup<Owner>(true), Roads = GetComponentLookup<Game.Net.CarLane>(true),
                Stops = GetComponentLookup<SpawnLocation>(true), Deleted = GetComponentLookup<Deleted>(true),
                Temporary = GetComponentLookup<Temp>(true)
            };
            var ids = GetEntityTypeHandle();
            var lanes = GetComponentTypeHandle<CarCurrentLane>(true);
            if (unchecked(frame - lastScan) >= 16u)
            {
                Dependency = new Reset { Traffic = traffic }.Schedule(Dependency);
                Dependency = new Gather { Sites = lookup, IDs = ids, Lanes = lanes, Traffic = traffic }
                    .Schedule(all, Dependency);
                lastScan = frame;
            }
            group.SetSharedComponentFilter(new UpdateFrame(frame & 15u));
            Dependency = new Pace {
                Sites = lookup, IDs = ids, Lanes = lanes, Traffic = traffic, Frame = frame,
                Profile=Mod.Profile>=9?9:Mod.Profile, Ignore=Mod.IgnoreInternalCollisions, Improved=Mod.Improved,
                Navs = GetComponentTypeHandle<CarNavigation>(false), Stats = stats, Leases = leases,
                Targets = GetComponentLookup<Target>(true), Trucks = GetComponentLookup<DeliveryTruck>(true),
                Tenants=GetComponentLookup<Game.Buildings.PropertyRenter>(true),
                Signals=GetComponentLookup<Game.Net.LaneSignal>(true),
                Connections=GetComponentLookup<Game.Net.ConnectionLane>(true),
                Path=GetBufferLookup<CarNavigationLane>(true),
                Poses = GetComponentLookup<Transform>(true), Geometry = GetComponentLookup<Geometry>(true),
                Layout = GetBufferLookup<LayoutElement>(true), Moves = GetComponentLookup<Moving>(true),
                Hidden = GetComponentLookup<Unspawned>(true), Current = GetComponentLookup<CarCurrentLane>(true)
            }.Schedule(group, Dependency);
        }

        internal struct Facilities
        {
            public FixedList128Bytes<Entity> Allowed;
            [ReadOnly] public ComponentLookup<PrefabRef> Prefabs;
            [ReadOnly] public ComponentLookup<Owner> Owners;
            [ReadOnly] public ComponentLookup<Game.Net.CarLane> Roads;
            [ReadOnly] public ComponentLookup<SpawnLocation> Stops;
            [ReadOnly] public ComponentLookup<Deleted> Deleted;
            [ReadOnly] public ComponentLookup<Temp> Temporary;

            public Entity Site(Entity lane)
            {
                Entity site;
                if (Roads.TryGetComponent(lane, out var road)) site = road.m_AccessRestriction;
                else if (Stops.TryGetComponent(lane, out var stop)) site = stop.m_AccessRestriction;
                else return Entity.Null;
                if (site == Entity.Null || !Prefabs.TryGetComponent(site, out var prefab) ||
                    Deleted.HasComponent(site) || Temporary.HasComponent(site)) return Entity.Null;
                bool found = false;
                for (int i = 0; i < Allowed.Length; ++i) if (Allowed[i] == prefab.m_Prefab) { found = true; break; }
                if (!found) return Entity.Null;
                // Access restrictions also occur on the public entrance road.
                for (int i = 0; i < 4 && Owners.TryGetComponent(lane, out var owner); ++i)
                {
                    if (Deleted.HasComponent(lane) || Temporary.HasComponent(lane)) break;
                    lane = owner.m_Owner;
                    if (lane == site) return site;
                }
                return Entity.Null;
            }

            // Access-restricted public approaches are excluded by Site().
            public bool Interior(in CarCurrentLane current, Entity site)
            {
                const CarLaneFlags boundary = CarLaneFlags.EnteringRoad | CarLaneFlags.Connection |
                    CarLaneFlags.TransformTarget | CarLaneFlags.ResetSpeed | CarLaneFlags.Area |
                    CarLaneFlags.EndReached | CarLaneFlags.EndOfPath | CarLaneFlags.ParkingSpace |
                    CarLaneFlags.Interruption | CarLaneFlags.Obsolete | CarLaneFlags.ClearedForPathfind |
                    CarLaneFlags.Roundabout | CarLaneFlags.Waypoint | CarLaneFlags.Queue | CarLaneFlags.QueueReached;
                return site!=Entity.Null && current.m_ChangeLane==Entity.Null &&
                    (current.m_LaneFlags & boundary)==0 && InnerRoad(current.m_Lane,site);
            }
            public bool InnerRoad(Entity lane, Entity site)
            {
                const Game.Net.CarLaneFlags special = Game.Net.CarLaneFlags.SideConnection |
                    Game.Net.CarLaneFlags.LevelCrossing | Game.Net.CarLaneFlags.TrafficLights |
                    Game.Net.CarLaneFlags.Yield | Game.Net.CarLaneFlags.Stop | Game.Net.CarLaneFlags.Roundabout;
                return site!=Entity.Null && Roads.TryGetComponent(lane,out var road) &&
                    (road.m_Flags & special)==0 && !Stops.HasComponent(lane) && Site(lane)==site;
            }
        }

        private struct Reset : IJob
        {
            public NativeParallelMultiHashMap<Entity, Entity> Traffic;
            public void Execute() => Traffic.Clear();
        }

        private struct Gather : IJobChunk
        {
            public Facilities Sites;
            [ReadOnly] public EntityTypeHandle IDs;
            [ReadOnly] public ComponentTypeHandle<CarCurrentLane> Lanes;
            public NativeParallelMultiHashMap<Entity, Entity> Traffic;
            public void Execute(in ArchetypeChunk chunk, int index, bool masked, in v128 mask)
            {
                var ids = chunk.GetNativeArray(IDs);
                var lanes = chunk.GetNativeArray(ref Lanes);
                var rows = new ChunkEntityEnumerator(masked, mask, chunk.Count);
                while (rows.NextEntityIndex(out int i))
                {
                    Entity site = Sites.Site(lanes[i].m_Lane);
                    if (site != Entity.Null) Traffic.Add(site, ids[i]);
                }
            }
        }

        private struct Pace : IJobChunk
        {
            public Facilities Sites;
            [ReadOnly] public EntityTypeHandle IDs;
            [ReadOnly] public ComponentTypeHandle<CarCurrentLane> Lanes;
            [ReadOnly] public NativeParallelMultiHashMap<Entity, Entity> Traffic;
            [ReadOnly] public ComponentLookup<Target> Targets;
            [ReadOnly] public ComponentLookup<Game.Buildings.PropertyRenter> Tenants;
            [ReadOnly] public ComponentLookup<Game.Net.LaneSignal> Signals;
            [ReadOnly] public ComponentLookup<Game.Net.ConnectionLane> Connections;
            [ReadOnly] public BufferLookup<CarNavigationLane> Path;
            [ReadOnly] public ComponentLookup<DeliveryTruck> Trucks;
            [ReadOnly] public ComponentLookup<CarCurrentLane> Current;
            [ReadOnly] public ComponentLookup<Transform> Poses;
            [ReadOnly] public ComponentLookup<Geometry> Geometry;
            [ReadOnly] public ComponentLookup<Moving> Moves;
            [ReadOnly] public ComponentLookup<Unspawned> Hidden;
            [ReadOnly] public BufferLookup<LayoutElement> Layout;
            public ComponentTypeHandle<CarNavigation> Navs;
            public NativeArray<Lease> Leases;
            public NativeArray<Counts> Stats;
            public uint Frame;
            public int Profile;
            public bool Ignore, Improved;

            // Unknown targets should not receive departure priority.
            private int Direction(Entity car, Entity site)
            {
                if (Trucks.TryGetComponent(car,out var t) && (t.m_State & DeliveryTruckFlags.Returning)!=0) return 1;
                if (!Targets.TryGetComponent(car,out var dest) || dest.m_Target==Entity.Null) return 0;
                if (dest.m_Target==site ||
                    (Tenants.TryGetComponent(dest.m_Target,out var tenant) && tenant.m_Property==site)) return -1;
                return 1;
            }

            private bool CanPass(Entity car, in CarCurrentLane lane, Entity site)
            {
                if(!Sites.Interior(lane,site) || Signals.HasComponent(lane.m_Lane) ||
                    Connections.HasComponent(lane.m_Lane) || !Path.HasBuffer(car)) return false;
                var path=Path[car];
                if(path.Length==0) return false;
                var next=path[0];
                return PassRules.Through(next.m_Flags) && !Signals.HasComponent(next.m_Lane) &&
                    !Connections.HasComponent(next.m_Lane) && Sites.InnerRoad(next.m_Lane,site);
            }

            private bool Box(Entity id, out Footprint box)
            {
                box = default;
                return !Hidden.HasComponent(id) && !Sites.Deleted.HasComponent(id) &&
                    Poses.TryGetComponent(id, out var pose) && Sites.Prefabs.TryGetComponent(id, out var prefab) &&
                    Geometry.TryGetComponent(prefab.m_Prefab, out var g) &&
                    Footprint.TryCreate(pose.m_Position, pose.m_Rotation, g.m_Bounds.min, g.m_Bounds.max, out box);
            }

            // A cab on its return path may still be physically at the bay.
            // Use the movement of the actual part rather than the cab's
            // target lane, which can already be on the road leading out.
            private void Protect(in Footprint cab, Entity part, bool priority, bool approachingExit, bool leaving, ref float speed)
            {
                if (!Box(part, out var obstacle)) return;
                float2 delta = obstacle.Centre.xz - cab.Centre.xz;
                if (!(math.dot(delta,cab.Forward) > 0f)) return;
                float facing = math.dot(cab.Forward,obstacle.Forward);
                if (facing < -0.65f) return;
                float2 velocity = Moves.TryGetComponent(part, out var move) ? move.m_Velocity.xz : default;
                // Give a moving return truck precedence at a crossing. A
                // stationary truck cannot yield or clear the crossing for us.
                if (priority && facing < 0.55f && math.lengthsq(velocity) > 0.25f) return;
                if (leaving || approachingExit)
                {
                    // Skimming the corner of an angled trailer should not
                    // hold a whole exit queue. The transaction check still
                    // uses the full boxes, including the 25 cm margin.
                    if (!cab.ClearOf(obstacle, 0f)) return;
                    var core = cab;
                    core.Half.x *= 0.93f;
                    obstacle.Half.x *= 0.93f;
                    speed = SweptClearance.SafeSpeed(core, obstacle, velocity, speed,
                        approachingExit && math.lengthsq(velocity) <= 400f);
                    return;
                }
                speed = SweptClearance.SafeSpeed(cab, obstacle, velocity, speed);
            }

            // A bounded pause with a native-only interval breaks mutual waits.
            // A hash collision defers to the game instead of displacing a lease.
            private bool CanYield(Entity car, bool leaving)
            {
                int i = car.Index & (Leases.Length - 1);
                var l = Leases[i];
                if (l.Car != car && l.Car != Entity.Null && unchecked(Frame-l.Last) < 64u) return false;
                uint grace = leaving ? 16u : Profile == 6 ? 96u : 48u;
                uint retry = grace + 32u;
                if (l.Car != car || unchecked(Frame-l.Last) > 64u || unchecked(Frame-l.First) >= retry)
                    l = new Lease { Car = car, First = Frame };
                l.Last = Frame;
                Leases[i] = l;
                return unchecked(Frame-l.First) < grace;
            }

            public void Execute(in ArchetypeChunk chunk, int index, bool masked, in v128 mask)
            {
                var rows = new ChunkEntityEnumerator(masked, mask, chunk.Count);
                var ids = chunk.GetNativeArray(IDs);
                var lanes = chunk.GetNativeArray(ref Lanes);
                var nav = chunk.GetNativeArray(ref Navs);
                Counts counts = Stats[0];
                while (rows.NextEntityIndex(out int i))
                {
                    var current = nav[i];
                    float speed = current.m_MaxSpeed;
                    if (!(speed > 0f && speed <= 20f) || lanes[i].m_ChangeLane != Entity.Null) continue;
                    if (Profile==9 && (lanes[i].m_LaneFlags & (CarLaneFlags.Connection | CarLaneFlags.ResetSpeed))!=0) continue;
                    var site = Sites.Site(lanes[i].m_Lane);
                    if (site == Entity.Null || !Traffic.TryGetFirstValue(site, out var other, out var it)) continue;
                    Entity car = ids[i];
                    if (!Box(car, out var cab)) continue;
                    counts.Seen++;
                    int direction=Direction(car,site);
                    bool outbound = direction>0;
                    bool pass = Ignore && (!Improved || PassRules.Available(lanes[i].m_LaneFlags)) &&
                        CanPass(car,lanes[i], site);
                    bool leaving = Profile == 9 && outbound;
                    bool entering = Profile == 9 && direction<0;
                    bool clearing = false;
                    do
                    {
                        if (other == car || !Poses.TryGetComponent(other, out var origin) ||
                            math.distancesq(origin.m_Position, cab.Centre) > 65f * 65f ||
                            !Current.TryGetComponent(other, out var terms) || Sites.Site(terms.m_Lane) != site) continue;
                        if (pass && CanPass(other,terms,site) &&
                            (!Improved || (Moves.TryGetComponent(other,out var motion) && PassRules.Rolling(motion.m_Velocity))))
                        { counts.Bypass++; continue; }
                        bool exits = Direction(other, site)>0;
                        bool approach = entering && exits;
                        bool priority = outbound == exits ? car.Index < other.Index : outbound;
                        float previous = speed;
                        Protect(cab, other, priority, approach, leaving, ref speed);
                        if (speed > 0f && Layout.HasBuffer(other))
                        {
                            var rig = Layout[other];
                            for (int j=0; j<rig.Length && speed>0f; ++j)
                                if (rig[j].m_Vehicle!=other) Protect(cab,rig[j].m_Vehicle,priority,approach,leaving,ref speed);
                        }
                        if (exits && speed < previous) clearing = true;
                    } while (speed > 0f && Traffic.TryGetNextValue(out other, ref it));
                    if (!(speed < current.m_MaxSpeed)) continue;
                    if (!CanYield(car, leaving)) { counts.Released++; if (leaving) counts.Egress++; continue; }
                    else if (outbound) counts.Out++; else counts.In++;
                    if (entering && clearing) counts.Approach++;
                    if (clearing) counts.Clearing++; else counts.Other++;
                    current.m_MaxSpeed = speed;
                    nav[i] = current;
                }
                Stats[0] = counts;
            }
        }
    }
}

using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Objects;
using Game.Pathfind;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Debug = UnityEngine.Debug;
using CarData = Game.Prefabs.CarData;
using PrefabRef = Game.Prefabs.PrefabRef;
using PrefabSystem = Game.Prefabs.PrefabSystem;

namespace StorageYardTerminalFlow
{
    // Runs immediately before the native delivery AI for the same update group.
    // Coordinated trucks share one delivery tick, then regain their update
    // group. DeliveryTruckAISystem handles all transfers and return routing.
    public sealed partial class Flow : GameSystemBase
    {
        private SimulationSystem simulation;
        private PrefabSystem prefabs;
        private Game.Objects.SearchSystem movingSearch;
        private Game.Net.SearchSystem laneSearch;
        private Entity terminal, transfer;
        private EntityQuery trucks, yardPrefabs;
        private FixedList128Bytes<Entity> allowed;
        private NativeArray<Counters> counters;
        private NativeList<Entity> serviced;
        private uint lastReport;
        private bool initialized;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            movingSearch = World.GetOrCreateSystemManaged<Game.Objects.SearchSystem>();
            laneSearch = World.GetOrCreateSystemManaged<Game.Net.SearchSystem>();
            yardPrefabs = GetEntityQuery(ComponentType.ReadOnly<Game.Prefabs.BuildingData>(),
                ComponentType.ReadOnly<Game.Prefabs.CargoTransportStationData>());
            trucks = GetEntityQuery(new EntityQueryDesc {
                All = new[] {
                    ComponentType.ReadOnly<DeliveryTruck>(), ComponentType.ReadOnly<Car>(),
                    ComponentType.ReadOnly<UpdateFrame>(), ComponentType.ReadOnly<Target>(),
                    ComponentType.ReadOnly<PathOwner>(), ComponentType.ReadOnly<PathInformation>(),
                    ComponentType.ReadOnly<CarNavigationLane>(), ComponentType.ReadOnly<CarNavigation>(),
                    ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<Moving>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadWrite<CarCurrentLane>()
                },
                None = new[] {
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<TripSource>(), ComponentType.ReadOnly<OutOfControl>()
                }
            });
            RequireForUpdate(trucks);
            JobChunkExtensions.EarlyJobInit<ArrivalJob>();
            counters = new NativeArray<Counters>(1, Allocator.Persistent);
            serviced = new NativeList<Entity>(128, Allocator.Persistent);
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            CompleteDependency();
            initialized = false;
            ResetDocks();
            allowed.Clear();
            terminal = transfer = Entity.Null;
            serviced.Clear();
            counters[0] = default;
        }

        protected override void OnDestroy()
        {
            CompleteDependency();
            if (serviced.IsCreated) serviced.Dispose();
            if (counters.IsCreated) counters.Dispose();
            base.OnDestroy();
        }

        private void FindYards()
        {
            // Ports and airports also have StorageCompany. Only stock container
            // yards and the truck side of cargo train terminals are eligible.
            using (var ids = yardPrefabs.ToEntityArray(Allocator.Temp))
            {
                foreach (var id in ids)
                {
                    string name = prefabs.GetPrefabName(id);
                    if (name == "CargoTrainTerminal01") terminal = id;
                    if (name == "CargoTrainTerminal02") transfer = id;
                    if ((name == "ContainerYard01" || name == "ContainerYard02" || name == "ContainerYard03"
                        || name == "CargoTrainTerminal01" || name == "CargoTrainTerminal02")
                        && allowed.Length < allowed.Capacity) allowed.Add(id);
                }
            }
            initialized = true;
            lastReport = simulation.frameIndex;
            Debug.Log($"[StorageYardTerminalFlow] Ready, {allowed.Length} yard and terminal prefabs.");
        }

        protected override void OnUpdate()
        {
            RestoreGroups();
            if (Mod.Level < 3 && plans.Count > 0) ResetDocks();
            if (!Mod.Enabled || !Game.SceneFlow.GameManager.instance.gameMode.IsGame()) return;
            if (!initialized) FindYards();
            if (allowed.Length == 0) return;
            uint frame = simulation.frameIndex;
            if (Mod.Diagnostics && unchecked(frame - lastReport) >= 2048)
            {
                CompleteDependency();
                var counts = counters[0];
                var sites = new Dictionary<Entity, int>();
                foreach (var id in serviced) sites[id] = sites.TryGetValue(id, out int n) ? n + 1 : 1;
                var siteText = new System.Text.StringBuilder();
                foreach (var pair in sites) siteText.Append($" {pair.Key.Index}={pair.Value}");
                Debug.Log($"[StorageYardTerminalFlow] frame={frame} level={Mod.Level} endTicks={counts.Ends} " +
                    $"yardTicks={counts.YardTicks} sameDest={counts.SameDestination} native={counts.Native} " +
                    $"stable={counts.Stable} private={counts.PrivateLane} point={counts.AtPoint} spawn={counts.Spawn} slow={counts.Slow} " +
                    $"changed={counts.Changed} returning={counts.Returning} zoneYard={counts.ZoneYard} " +
                    $"zoneRail={counts.ZoneRail} noClearance={counts.NoClearance} sites:{siteText}");
                counters[0] = default;
                serviced.Clear();
                lastReport = frame;
            }
            trucks.SetSharedComponentFilter(new UpdateFrame(frame % 16u));
            var job = new ArrivalJob {
                Allowed = allowed, Zones = Mod.Level == 2, Coordinated = Mod.Level >= 3, Diagnostics = Mod.Diagnostics,
                Improved = Mod.Improved,
                Terminal = terminal, Transfer = transfer,
                Curves = GetComponentLookup<Game.Net.Curve>(true),
                Bays = GetBufferLookup<Game.Buildings.SpawnLocationElement>(true),
                Dispatch = GetBufferLookup<ServiceDispatch>(true),
                Hidden = GetComponentLookup<Unspawned>(true),
                Layouts = GetBufferLookup<LayoutElement>(true),
                LaneObjects = GetBufferLookup<Game.Net.LaneObject>(true),
                Vehicles = GetComponentLookup<Vehicle>(true),
                Geometry = GetComponentLookup<Game.Prefabs.ObjectGeometryData>(true),
                LaneTree = laneSearch.GetLaneSearchTree(true, out var lanesReady),
                MovingTree = movingSearch.GetMovingSearchTree(true, out var movingReady),
                Stats = counters, Serviced = serviced,
                Truck = GetComponentTypeHandle<DeliveryTruck>(true),
                Lanes = GetComponentTypeHandle<CarCurrentLane>(false),
                Paths = GetComponentTypeHandle<PathOwner>(true),
                Info = GetComponentTypeHandle<PathInformation>(true),
                Targets = GetComponentTypeHandle<Target>(true),
                Moves = GetComponentTypeHandle<Moving>(true),
                Positions = GetComponentLookup<Transform>(true),
                Spawn = GetComponentLookup<SpawnLocation>(true),
                Roads = GetComponentLookup<Game.Net.CarLane>(true),
                Navigation = GetComponentTypeHandle<CarNavigation>(true),
                Upcoming = GetBufferTypeHandle<CarNavigationLane>(true),
                Ids = GetEntityTypeHandle(),
                Prefabs = GetComponentLookup<PrefabRef>(true),
                Data = GetComponentLookup<CarData>(true),
                Owners = GetComponentLookup<Owner>(true),
                Deleted = GetComponentLookup<Deleted>(true),
                Temp = GetComponentLookup<Temp>(true)
            };
            // Single job for the small 1/16 group. Avoid blocking and per-truck
            // structural changes, and keep the diagnostic counters race-free.
            Dependency = job.Schedule(trucks, JobHandle.CombineDependencies(Dependency, lanesReady, movingReady));
            laneSearch.AddLaneSearchTreeReader(Dependency);
            movingSearch.AddMovingSearchTreeReader(Dependency);
            if (Mod.Level >= 3) DockStep(frame, ref job);
        }

    }
}

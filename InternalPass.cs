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

namespace StorageYardTerminalFlow
{
    // The game's lane iterator treats IgnoreBlocker as a request to pass
    // one particular object. Never replace the blocker or raise final speed.
    public sealed partial class InternalPass : GameSystemBase
    {
        private EntityQuery group, buildings;
        private SimulationSystem sim;
        private Game.Prefabs.PrefabSystem prefabs;
        private FixedList128Bytes<Entity> allowed;
        internal NativeList<Entity> borrowed;
        internal NativeArray<int> counts;
        internal JobHandle fence;
        internal bool pending;
        private uint last;
        private bool disabled;

        private void Recover()
        {
            if(!pending) return;
            fence.Complete();
            CompleteDependency();
            new Change { Current=GetComponentLookup<CarCurrentLane>(false),
                Selected=borrowed, Totals=counts, Restore=true }.Run();
            pending=false;
            disabled=true;
            Debug.LogWarning("[DockPass] Late cleanup. Disabled until next load.");
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            sim=World.GetOrCreateSystemManaged<SimulationSystem>();
            prefabs=World.GetOrCreateSystemManaged<Game.Prefabs.PrefabSystem>();
            buildings=GetEntityQuery(ComponentType.ReadOnly<Game.Prefabs.BuildingData>(),
                ComponentType.ReadOnly<Game.Prefabs.CargoTransportStationData>());
            group=GetEntityQuery(new EntityQueryDesc {
                All=new[]{ComponentType.ReadOnly<UpdateFrame>(),ComponentType.ReadOnly<DeliveryTruck>(),
                    ComponentType.ReadOnly<Car>(),ComponentType.ReadOnly<Blocker>(),ComponentType.ReadOnly<CarCurrentLane>(),
                    ComponentType.ReadOnly<CarNavigation>()},
                None=new[]{ComponentType.ReadOnly<Temp>(),ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<TripSource>(),ComponentType.ReadOnly<Unspawned>(),ComponentType.ReadOnly<OutOfControl>()}
            });
            JobChunkExtensions.EarlyJobInit<Find>();
            borrowed=new NativeList<Entity>(64,Allocator.Persistent);
            counts=new NativeArray<int>(5,Allocator.Persistent);
        }
        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose,mode);
            Recover();
            fence.Complete();
            borrowed.Clear();
            allowed.Clear();
            for(int i=0;i<counts.Length;i++) counts[i]=0;
            pending=false;
            disabled=false;
        }
        protected override void OnDestroy()
        {
            Recover();
            fence.Complete();
            if(borrowed.IsCreated) borrowed.Dispose();
            if(counts.IsCreated) counts.Dispose();
            base.OnDestroy();
        }
        protected override void OnUpdate()
        {
            Recover();
            if(disabled || !Mod.IgnoreInternalCollisions || !Game.SceneFlow.GameManager.instance.gameMode.IsGame()) return;
            uint frame=sim.frameIndex;
            if(allowed.Length==0)
            {
                using(var ids=buildings.ToEntityArray(Allocator.Temp))
                foreach(var id in ids)
                {
                    string p=prefabs.GetPrefabName(id);
                    if((p=="ContainerYard01" || p=="ContainerYard02" || p=="ContainerYard03" ||
                        p=="CargoTrainTerminal01" || p=="CargoTrainTerminal02") && allowed.Length<allowed.Capacity)
                        allowed.Add(id);
                }
                last=frame;
                if(allowed.Length==0) return;
            }
            if(Mod.Diagnostics && unchecked(frame-last)>=2048u)
            {
                fence.Complete();
                Debug.Log($"[DockPass] frame={frame} blocked={counts[0]} private={counts[1]} applied={counts[2]} restored={counts[3]} nativeCleared={counts[4]}");
                for(int i=0;i<counts.Length;i++) counts[i]=0;
                last=frame;
            }
            var sites=new YieldControl.Facilities {
                Allowed=allowed, Prefabs=GetComponentLookup<PrefabRef>(true), Owners=GetComponentLookup<Owner>(true),
                Roads=GetComponentLookup<Game.Net.CarLane>(true), Stops=GetComponentLookup<SpawnLocation>(true),
                Deleted=GetComponentLookup<Deleted>(true),Temporary=GetComponentLookup<Temp>(true)
            };
            group.SetSharedComponentFilter(new UpdateFrame(frame & 15u));
            var find=new Find {
                Ids=GetEntityTypeHandle(), Blocks=GetComponentTypeHandle<Blocker>(true),
                Sites=sites, Cars=GetComponentLookup<DeliveryTruck>(true), Drivers=GetComponentLookup<Controller>(true),
                Current=GetComponentLookup<CarCurrentLane>(true), Nav=GetComponentLookup<CarNavigation>(true),
                Next=GetBufferLookup<CarNavigationLane>(true), Signals=GetComponentLookup<Game.Net.LaneSignal>(true),
                Connections=GetComponentLookup<Game.Net.ConnectionLane>(true), Hidden=GetComponentLookup<Unspawned>(true),
                Paths=GetComponentLookup<Game.Pathfind.PathOwner>(true), Moving=GetComponentLookup<Moving>(true),
                Crashed=GetComponentLookup<OutOfControl>(true), Trips=GetComponentLookup<TripSource>(true),
                Positions=GetComponentLookup<Transform>(true), Selected=borrowed, Totals=counts, Improved=Mod.Improved
            };
            var found=find.Schedule(group,JobHandle.CombineDependencies(Dependency,fence));
            fence=Dependency=new Change {
                Current=GetComponentLookup<CarCurrentLane>(false), Selected=borrowed, Totals=counts
            }.Schedule(found);
            pending=true;
        }

        internal struct Find : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Ids;
            [ReadOnly] public ComponentTypeHandle<Blocker> Blocks;
            public YieldControl.Facilities Sites;
            [ReadOnly] public ComponentLookup<DeliveryTruck> Cars;
            [ReadOnly] public ComponentLookup<Controller> Drivers;
            [ReadOnly] public ComponentLookup<CarCurrentLane> Current;
            [ReadOnly] public ComponentLookup<CarNavigation> Nav;
            [ReadOnly] public BufferLookup<CarNavigationLane> Next;
            [ReadOnly] public ComponentLookup<Game.Net.LaneSignal> Signals;
            [ReadOnly] public ComponentLookup<Game.Net.ConnectionLane> Connections;
            [ReadOnly] public ComponentLookup<Unspawned> Hidden;
            [ReadOnly] public ComponentLookup<Game.Pathfind.PathOwner> Paths;
            [ReadOnly] public ComponentLookup<Moving> Moving;
            [ReadOnly] public ComponentLookup<OutOfControl> Crashed;
            [ReadOnly] public ComponentLookup<TripSource> Trips;
            [ReadOnly] public ComponentLookup<Transform> Positions;
            public bool Improved;
            public NativeList<Entity> Selected;
            public NativeArray<int> Totals;

            private bool Visible(Entity id) => id!=Entity.Null && !Hidden.HasComponent(id) &&
                !Sites.Deleted.HasComponent(id) && !Sites.Temporary.HasComponent(id);

            private bool Protected(Entity lane) => Signals.HasComponent(lane) || Connections.HasComponent(lane);

            private bool Inside(Entity id, Entity site)
            {
                if(!Visible(id) || Crashed.HasComponent(id) || Trips.HasComponent(id) || !Moving.HasComponent(id) ||
                    !Paths.TryGetComponent(id,out var owner) ||
                    (owner.m_State & ~(Game.Pathfind.PathFlags.Debug|Game.Pathfind.PathFlags.WantsEvent))!=0 ||
                    !Cars.HasComponent(id) || !Current.TryGetComponent(id,out var lane) ||
                    !Sites.Interior(lane,site) || Protected(lane.m_Lane) ||
                    !Nav.TryGetComponent(id,out var nav) || !PassRules.Forward(nav.m_MaxSpeed) ||
                    !Next.HasBuffer(id)) return false;
                var path=Next[id];
                if(path.Length==0) return false;
                var next=path[0];
                return PassRules.Through(next.m_Flags) &&
                    !Protected(next.m_Lane) && Sites.InnerRoad(next.m_Lane,site);
            }

            public void Execute(in ArchetypeChunk chunk, int index, bool masked, in v128 mask)
            {
                var ids=chunk.GetNativeArray(Ids);
                var blocks=chunk.GetNativeArray(ref Blocks);
                var rows=new ChunkEntityEnumerator(masked,mask,chunk.Count);
                while(rows.NextEntityIndex(out int i))
                {
                    var block=blocks[i];
                    Entity self=ids[i], other=block.m_Blocker;
                    if(!PassRules.Candidate(self, block) || !Current.TryGetComponent(self,out var lane) ||
                        !PassRules.Available(lane.m_LaneFlags)) continue;
                    var site=Sites.Site(lane.m_Lane);
                    if(site==Entity.Null || !Visible(other)) continue;
                    Totals[0]++;
                    // The engine compares the actual part. Only resolve its
                    // controller to establish eligibility and ownership.
                    if(Drivers.TryGetComponent(other,out var driver) && driver.m_Controller!=Entity.Null)
                        other=driver.m_Controller;
                    if(other==self || !Cars.HasComponent(other) || !Current.TryGetComponent(other,out var remote) ||
                        Sites.Site(remote.m_Lane)!=site || !Positions.TryGetComponent(self,out var a) ||
                        !Positions.TryGetComponent(other,out var b) ||
                        !(math.distancesq(a.m_Position,b.m_Position)<=65f*65f)) continue;
                    Totals[1]++;
                    if(Inside(self,site) && Inside(other,site) &&
                        (!Improved || PassRules.Rolling(Moving[other].m_Velocity))) Selected.Add(self);
                }
            }
        }

        internal struct Change : IJob
        {
            public ComponentLookup<CarCurrentLane> Current;
            public NativeList<Entity> Selected;
            public NativeArray<int> Totals;
            public bool Restore;
            public void Execute()
            {
                for(int i=0;i<Selected.Length;i++)
                {
                    Entity id=Selected[i];
                    if(id==Entity.Null) continue;
                    if(!Current.TryGetComponent(id,out var lane))
                    { if(Restore) Totals[4]++; else Selected[i]=Entity.Null; continue; }
                    if(!Restore && !PassRules.Available(lane.m_LaneFlags)) { Selected[i]=Entity.Null; continue; }
                    var flags=PassRules.Change(lane.m_LaneFlags,Restore);
                    if(flags==lane.m_LaneFlags) { if(Restore) Totals[4]++; continue; }
                    lane.m_LaneFlags=flags;
                    Current[id]=lane;
                    Totals[Restore?3:2]++;
                }
                if(Restore) Selected.Clear();
            }
        }
    }

    // Restore unconditionally, even if the option was changed after Find.
    public sealed partial class RestorePass : GameSystemBase
    {
        private InternalPass before;
        protected override void OnCreate()
        {
            base.OnCreate();
            before=World.GetOrCreateSystemManaged<InternalPass>();
        }
        protected override void OnUpdate()
        {
            if(!before.pending) return;
            before.fence=Dependency=new InternalPass.Change {
                Current=GetComponentLookup<CarCurrentLane>(false), Selected=before.borrowed,
                Totals=before.counts, Restore=true
            }.Schedule(JobHandle.CombineDependencies(Dependency,before.fence));
            before.pending=false;
        }
    }
}

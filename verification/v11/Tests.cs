using System;
using Game.Common;
using Game.Objects;
using Game.Vehicles;
using Game.Pathfind;
using Game.Tools;
using Game.Simulation;
using Game.Buildings;
using Game.Net;
using Colossal.Mathematics;
using Unity.Entities;
using Unity.Mathematics;
using CarLaneFlags = Game.Vehicles.CarLaneFlags;
using PrefabRef = Game.Prefabs.PrefabRef;
using CarData = Game.Prefabs.CarData;
using GeometryData = Game.Prefabs.ObjectGeometryData;

namespace StorageYardTerminalFlow
{
    public sealed partial class Flow
    {
        private static int checks;
        private static void Assert(bool value, string label)
        {
            if (!value) throw new InvalidOperationException("Failed: " + label);
            ++checks;
        }
        private static Entity Id(int n) => new Entity { Index=n, Version=1 };
        private static readonly Entity Yard = Id(1), Home = Id(2), Cab = Id(3);
        private static readonly Entity[] Cars = { Id(10), Id(11) };
        private static Transform At(float x, float z) => new Transform { m_Position=new float3(x,0,z), m_Rotation=quaternion.identity };
        private static Curve Straight(float x, float start, float end)
        {
            var a=new float3(x,0,start); var b=new float3(x,0,end);
            return new Curve { m_Bezier = new Bezier4x3(a,math.lerp(a,b,1f/3f),math.lerp(a,b,2f/3f),b) };
        }
        // Two cabs from one update group. The same aisle can serve separate
        // positions and the same terminal can serve separate loading fingers.
        private static ArrivalJob Pair(int kind=0)
        {
            var j=new ArrivalJob {
                Zones=true, Diagnostics=true, Stats=new(), Serviced=new(), Lanes=new CarCurrentLane[2],
                Truck=new DeliveryTruck[2], Targets=new Target[2], Info=new PathInformation[2],
                Paths=new PathOwner[2], Moves=new Moving[2], Navigation=new CarNavigation[2],
                Prefabs=new(), Spawn=new(), Positions=new(), Roads=new(), Data=new(), Owners=new(),
                Temp=new(), Deleted=new(), Curves=new(), Bays=new(), Hidden=new(), Dispatch=new(),
                LaneTree=new(), MovingTree=new(), Vehicles=new(), Geometry=new(), Layouts=new(), LaneObjects=new(),
                Upcoming=new BufferTypeHandle<CarNavigationLane> { Rows=new DynamicBuffer<CarNavigationLane>[2] },
                Terminal=Id(201), Transfer=Id(202)
            };
            j.Allowed.Add(Id(200+kind));
            j.Prefabs[Yard]=new PrefabRef { m_Prefab=Id(200+kind) };
            j.Prefabs[Home]=new PrefabRef { m_Prefab=Id(399) };
            j.Data[Cab]=default;
            var shape=new GeometryData();
            shape.m_Bounds.min=new float3(-1.2f,0,-3);
            shape.m_Bounds.max=new float3(1.2f,3,3);
            j.Geometry[Cab]=shape;
            j.Bays[Yard]=new();
            for (int k=0;k<2;k++)
            {
                Entity car=Cars[k], road=Id(20+k), bay=Id(30+k), behind=Id(40+k);
                float x=kind==0 ? 0 : 14*k;
                float z=kind==0 ? 24*k : 0;
                float end=z+(kind==2 ? 2 : 15);
                j.Owners[car]=new Owner {m_Owner=Home};
                j.Prefabs[car]=new PrefabRef {m_Prefab=Cab};
                j.Positions[car]=At(x,z);
                j.Vehicles[car]=default;
                j.Truck[k].m_State=DeliveryTruckFlags.Loaded;
                j.Targets[k].m_Target=Yard;
                j.Info[k].m_Destination=Yard;
                j.Lanes[k]=new CarCurrentLane {m_Lane=road,m_CurvePosition=new float3(0,0,1),
                    m_LaneFlags=CarLaneFlags.Reserved|CarLaneFlags.FixedLane};
                j.Roads[road]=new CarLane {m_AccessRestriction=Yard};
                j.Curves[road]=Straight(x,z+1,end);
                j.Owners[road]=new Owner {m_Owner=Yard};
                j.LaneTree.Add(road);
                j.LaneObjects[road]=new(new LaneObject {m_LaneObject=car});
                foreach(var b in new[]{bay,behind})
                {
                    j.Spawn[b]=new SpawnLocation {m_AccessRestriction=Yard,m_Flags=SpawnLocationFlags.AllowEnter,
                        m_ConnectedLane1=road,m_CurvePosition1=1};
                    j.Owners[b]=new Owner {m_Owner=Yard};
                    j.Positions[b]=At(x,b==bay ? end : end-24);
                    if(kind==0) j.Bays[Yard].Add(new SpawnLocationElement {m_SpawnLocation=b,m_Type=SpawnLocationType.SpawnLocation});
                }
                j.Upcoming.Rows[k]=new(new CarNavigationLane {m_Lane=bay,m_Flags=CarLaneFlags.EndOfPath|CarLaneFlags.TransformTarget});
            }
            return j;
        }
        private static void Run(ArrivalJob j, int mask, string label)
        {
            var before = new[] {j.Lanes[0],j.Lanes[1]};
            j.Execute(new ArchetypeChunk {Ids=Cars}, 0, false, default);
            for (int k=0;k<2;k++)
            {
                var expected=before[k];
                if ((mask & (1<<k))!=0) expected.m_LaneFlags |= CarLaneFlags.EndOfPath|CarLaneFlags.EndReached;
                Assert(j.Lanes[k].Equals(expected), label+" cab "+k);
            }
        }
        private static void Shapes()
        {
            float3 min=new float3(-1,-1,-3), max=-min;
            Footprint Box(float x, float y, float z, quaternion q)
            {
                if(!Footprint.TryCreate(new float3(x,y,z),q,min,max,out var b)) throw new Exception("invalid box");
                return b;
            }
            var a=Box(0,0,0,quaternion.identity);
            Assert(a.ClearOf(Box(0,0,6.26f,quaternion.identity)), "longitudinal gap");
            Assert(!a.ClearOf(Box(0,0,6.24f,quaternion.identity)), "gap under 25 cm");
            Assert(a.ClearOf(Box(2.26f,0,0,quaternion.identity)), "two lanes");
            Assert(!a.ClearOf(Box(3.9f,0,0,quaternion.RotateY(1.57f))), "crossing");
            Assert(a.ClearOf(Box(0,4,0,quaternion.identity)), "grade separation");
            Assert(!a.ClearOf(Box(0,2.5f,0,quaternion.RotateX(0.3f))), "pitched trailer");
            Assert(!Footprint.TryCreate(default,quaternion.identity,min,min,out _), "bad geometry");
            Assert(!Footprint.TryCreate(default,default,min,max,out _), "invalid rotation");
        }
        private static void SavedApproaches()
        {
            Assert(Approach.TryCreate(new float3(-3357.4624f,513.508f,2899.3296f),new float3(.00127765f,0,.999999f),
                new float3(-3357.439f,513.5078f,2913.679f),0,out var first) &&
                first.BetweenStops(new float3(-3357.46875f,513.5078f,2889.679f)), "87122 row");
            Assert(Approach.TryCreate(new float3(-3357.4954f,513.5078f,2870.418f),new float3(.0020753f,0,.999998f),
                new float3(-3357.46875f,513.5078f,2889.679f),0,out var second) &&
                second.BetweenStops(new float3(-3357.4985f,513.5078f,2865.679f)), "87741 row");
            var tail=new Bezier4x3(new float3(-3357.439f,513.5078f,2913.679f),new float3(-3357.4336f,513.5081f,2918.089f),
                new float3(-3361.021f,513.5078f,2921.683f),new float3(-3365.429f,513.5078f,2921.689f));
            var cut=Colossal.Mathematics.MathUtils.Cut(tail,new float2(0,0));
            Assert(first.Segment(cut.a,cut.b,cut.c,cut.d) && !first.Segment(tail.a,tail.b,tail.c,tail.d), "unused exit");
        }
        public static string RunTests()
        {
            checks=0;
            Run(Pair(),3,"two inline storage trucks");
            Run(Pair(1),3,"two rail fingers");
            Run(Pair(2),3,"two transfer bays");
            var j=Pair(); j.Zones=false; Run(j,0,"legacy mode");
            // Two vehicles aiming for the same point with ten metres between
            // their cabs. Both remain at their own curve positions.
            j=Pair(); j.Positions[Cars[1]]=At(0,10);
            j.Lanes[1].m_Lane=Id(20); j.Lanes[1].m_CurvePosition.x=10f/14f;
            j.Upcoming.Rows[1][0]=j.Upcoming.Rows[0][0];
            j.LaneObjects[Id(20)].Add(new LaneObject {m_LaneObject=Cars[1]});
            Run(j,3,"shared bay, separated trucks");
            j=Pair(); j.Positions[Cars[1]]=At(0,5);
            j.Lanes[1].m_Lane=Id(20); j.Lanes[1].m_CurvePosition.x=5f/14f;
            j.Upcoming.Rows[1][0]=j.Upcoming.Rows[0][0];
            j.LaneObjects[Id(20)].Add(new LaneObject {m_LaneObject=Cars[1]});
            Run(j,0,"shared bay, bodies overlap");
            j=Pair(2); var stop=j.Spawn[Id(30)]; stop.m_ConnectedLane2=stop.m_ConnectedLane1;
            stop.m_CurvePosition2=1; stop.m_ConnectedLane1=Id(21); j.Spawn[Id(30)]=stop;
            Run(j,2,"secondary connection only");
            j=Pair(); j.Truck[0].m_State=DeliveryTruckFlags.Returning; Run(j,2,"return");
            j=Pair(); j.Truck[0].m_State=DeliveryTruckFlags.TransactionCancelled; Run(j,2,"cancelled");
            j=Pair(); j.Paths[0].m_State=PathFlags.Pending; Run(j,2,"pending");
            j=Pair(); j.Info[0].m_Destination=Home; Run(j,2,"wrong destination");
            j=Pair(); j.Moves[0].m_Velocity.z=.66f; Run(j,2,"fast at 15 m");
            j=Pair(); j.Moves[0].m_Velocity.z=float.NaN; Run(j,2,"NaN");
            j=Pair(); j.Positions[Cars[0]]=At(2,0); Run(j,2,"wrong aisle");
            j=Pair(); j.Positions[Cars[0]]=At(0,-6); Run(j,2,"too far");
            j=Pair(); j.Bays[Yard].Clear(); Run(j,0,"no previous bay");
            j=Pair(); j.Hidden[Cars[0]]=default; Run(j,2,"hidden");
            j=Pair(); j.Dispatch[Cars[0]]=new(default(ServiceDispatch)); Run(j,2,"next dispatch");
            j=Pair(); j.Owners[Id(20)]=new Owner{m_Owner=Home}; Run(j,2,"public lane");
            j=Pair(); j.Owners[Id(30)]=new Owner{m_Owner=Home}; Run(j,2,"wrong bay owner");
            j=Pair(); j.Lanes[0].m_ChangeLane=Id(21); Run(j,2,"changing lanes");
            j=Pair(); j.Lanes[0].m_LaneFlags|=CarLaneFlags.ClearedForPathfind; Run(j,2,"route rebuilding");
            j=Pair(); j.Lanes[0].m_LaneFlags|=CarLaneFlags.TurnRight; Run(j,2,"corner");
            j=Pair(); j.Lanes[0].m_CurvePosition.z=.8f; Run(j,2,"not connected");
            j=Pair(); var last=j.Upcoming.Rows[0][0]; last.m_Flags|=CarLaneFlags.Reserved;
            j.Upcoming.Rows[0][0]=last; Run(j,2,"reserved final spawn");
            j=Pair(); j.Lanes[0].m_CurvePosition.z=.5f;
            j.Upcoming.Rows[0].Insert(0,new CarNavigationLane {m_Lane=Id(20),m_CurvePosition=new float2(.5f,1),m_Flags=CarLaneFlags.FixedLane});
            Run(j,3,"connected partial segments");
            j=Pair(); var bend=j.Curves[Id(20)]; bend.m_Bezier.b.x=5; j.Curves[Id(20)]=bend; Run(j,2,"bend");
            j=Pair(); j.Lanes[0].m_Lane=Id(30); j.Lanes[0].m_LaneFlags=CarLaneFlags.EndOfPath|CarLaneFlags.TransformTarget;
            j.Positions[Cars[0]]=At(0,14); j.Upcoming.Rows[0].Clear(); j.Zones=false; Run(j,1,"legacy endpoint");
            j=Pair(); var trailer=Id(77); var other=Id(78);
            j.Layouts[Cars[0]]=new(new LayoutElement {m_Vehicle=Cars[0]},new LayoutElement {m_Vehicle=trailer});
            j.Vehicles[trailer]=j.Vehicles[other]=default;
            j.Prefabs[trailer]=j.Prefabs[other]=j.Prefabs[Cars[0]];
            j.Positions[trailer]=At(0,-6); j.Positions[other]=At(0,-9);
            j.LaneObjects[Id(20)].Add(new LaneObject { m_LaneObject=trailer });
            j.MovingTree.Add(other); Run(j,2,"own trailer versus free moving truck");
            j=Pair(); j.Vehicles[other]=default; j.Prefabs[other]=j.Prefabs[Cars[0]];
            j.Positions[other]=At(1,1); j.LaneObjects[Id(21)].Add(new LaneObject {m_LaneObject=other});
            Run(j,2,"overlap from adjacent lane");
            Shapes(); SavedApproaches();
            return $"PASS: {checks} offline assertions. Synthetic ECS, real game component types and production arrival job.";
        }
    }
}

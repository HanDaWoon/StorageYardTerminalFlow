using System;
using Game.Common;
using Game.Objects;
using Game.Vehicles;
using Unity.Entities;
using Unity.Mathematics;
using Geometry=Game.Prefabs.ObjectGeometryData;
using PrefabRef=Game.Prefabs.PrefabRef;

namespace StorageYardTerminalFlow
{
    public sealed partial class YieldControl
    {
        private static Entity Id(int i) => new Entity {Index=i,Version=1};
        private static readonly Entity A=Id(10), B=Id(11), Road=Id(20), Site=Id(30), Body=Id(40);
        private static int checks;
        private static void Expect(bool pass,string label)
        {
            if(!pass) throw new InvalidOperationException("Yield regression: "+label);
            ++checks;
        }
        private static Transform At(float z,float x=0,float y=0) =>
            new Transform {m_Position=new float3(x,y,z),m_Rotation=quaternion.identity};
        private static Pace Traffic(float ahead)
        {
            var site=new Facilities {Prefabs=new(),Owners=new(),Roads=new(),Stops=new(),Deleted=new(),Temporary=new()};
            site.Allowed.Add(Id(31));
            site.Prefabs[Site]=new PrefabRef {m_Prefab=Id(31)};
            site.Prefabs[A]=site.Prefabs[B]=new PrefabRef {m_Prefab=Body};
            site.Owners[Road]=new Owner {m_Owner=Site};
            site.Roads[Road]=new Game.Net.CarLane {m_AccessRestriction=Site};
            var g=new Geometry();
            g.m_Bounds.min=new float3(-1,-1,-3);
            g.m_Bounds.max=new float3(1,1,3);
            var lane=new CarCurrentLane {m_Lane=Road};
            var p=new Pace {
                Sites=site, Lanes=new[]{lane}, Navs=new CarNavigation[1],
                Traffic=new(), Current=new(), Trucks=new(), Poses=new(), Geometry=new(),
                Targets=new(), Moves=new(), Hidden=new(), Layout=new(), Stats=new(1), Leases=new(4096),
                Tenants=new(), Signals=new(), Connections=new(), Path=new(),
                Profile=6
            };
            p.Current[A]=p.Current[B]=lane;
            p.Poses[A]=At(0); p.Poses[B]=At(ahead);
            p.Geometry[Body]=g;
            var gather=new Gather {Sites=site,Lanes=new[]{lane,lane},Traffic=p.Traffic};
            gather.Execute(new ArchetypeChunk {Ids=new[]{A,B}},0,false,default);
            return p;
        }
        private static float Speed(ref Pace job,uint tick=16,float speed=10f,Entity? id=null,float forward=0f,float side=0f)
        {
            job.Frame=tick;
            job.Navs[0]=new CarNavigation {m_MaxSpeed=speed,m_TargetPosition=new float3(side,0,forward)};
            job.Execute(new ArchetypeChunk {Ids=new[]{id??A}},0,false,default);
            return job.Navs[0].m_MaxSpeed;
        }

        private static void PrivateLaneProtection()
        {
            var p=Traffic(7);
            p.Profile=6;
            p.Trucks[B]=new DeliveryTruck {m_State=DeliveryTruckFlags.Returning};
            Expect(math.abs(Speed(ref p)-3.7125f)<0.001f,"follow a truck pulling out of a bay");
            Expect(p.Stats[0].Clearing==1,"count actual restrictions");
            p.Moves[B]=new Moving {m_Velocity=new float3(0,0,10)};
            Expect(Speed(ref p)==10,"allow an opening gap");
            p.Moves[B]=default;
            p.Poses[B]=At(5.8f);
            Expect(Speed(ref p)==10,"do not freeze an existing overlap");
            p.Poses[B]=At(7f,2.4f);
            Expect(Speed(ref p)==10,"no effect on parallel lanes");
            p.Poses[B]=At(7f);
            p.Trucks[A]=p.Trucks[B]; p.Trucks[B]=default;
            Expect(Speed(ref p)<4,"cannot run through a stopped truck even with priority");
            p.Trucks[A]=default;
            p.Lanes[0].m_ChangeLane=Id(77);
            Expect(Speed(ref p)==10,"preserve lane changes");
            p=Traffic(24);
            p.Profile=6;
            var trailer=Id(90);
            p.Sites.Prefabs[trailer]=new PrefabRef {m_Prefab=Body};
            p.Poses[trailer]=At(7f);
            p.Layout[B]=new(new LayoutElement {m_Vehicle=B},new LayoutElement {m_Vehicle=trailer});
            for(uint i=0;i<9;i++)
            {
                var v=Speed(ref p,unchecked(uint.MaxValue-31u+16*i));
                Expect((i<6 || i==8)?v<4:v==10,"trailer pause and release "+i);
            }
            Expect(p.Stats[0].Released==2,"two native turns");
            p=Traffic(7);
            Expect(Speed(ref p,16)<4,"lease begins");
            var collision=Id(A.Index+4096);
            p.Poses[collision]=At(0); p.Sites.Prefabs[collision]=p.Sites.Prefabs[A];
            Expect(Speed(ref p,32,10,collision)==10,"lease collision must defer to game");
            Expect(Speed(ref p,48)<4,"lease collision must not evict original truck");
            p=Traffic(7f);
            p.Profile=7;
            for(uint n=0;n<6;n++)
                Expect((n<3 || n==5)?Speed(ref p,n*16)<4:Speed(ref p,n*16)==10,"short release interval "+n);
            p=Traffic(7);
            var opposite=At(7);
            opposite.m_Rotation=new quaternion(0,1,0,0);
            p.Poses[B]=opposite;
            Expect(Speed(ref p)==10,"leave opposing traffic to native path following");
            p=Traffic(40f); float native=5f;
            Expect(Speed(ref p,speed:native,forward:18)==native,"no speculative acceleration");
        }
        private static void GateAndApproach()
        {
            var p=Traffic(9.5f);
            p.Profile=9;
            p.Targets[A]=new Target {m_Target=Site};
            p.Trucks[B]=new DeliveryTruck {m_State=DeliveryTruckFlags.Returning};
            Expect(math.abs(Speed(ref p)-8.725f)<0.001f,"anticipate the returning truck for 24 frames");
            Expect(p.Stats[0].Approach==1,"record a real approach restriction");
            p.Targets[A]=new Target {m_Target=Id(999)};
            Expect(Speed(ref p)==10,"do not anticipate a second departing truck");
            p.Targets[A]=new Target {m_Target=Site};
            p.Poses[B]=At(7,1.92f);
            Expect(Speed(ref p)==10,"a shallow side brush does not stop the entrance");
            p.Poses[B]=At(7,1.7f);
            Expect(Speed(ref p)<3,"conflicting body paths still yield");
            p.Poses[B]=At(5.95f,1.95f);
            Expect(Speed(ref p)==10,"both trucks free to resolve existing contact");
            p.Poses[B]=At(6.1f);
            Expect(Speed(ref p)<0.3f,"a small positive gap still permits braking");
            p.Lanes[0].m_LaneFlags=CarLaneFlags.Connection;
            Expect(Speed(ref p)==10,"native connection movement");
            p.Lanes[0].m_LaneFlags=CarLaneFlags.ResetSpeed;
            Expect(Speed(ref p)==10,"native reset movement");
            p=Traffic(7f);
            p.Profile=9;
            p.Trucks[A]=new DeliveryTruck {m_State=DeliveryTruckFlags.Returning};
            for(uint i=0;i<7;i++)
            {
                float speed=Speed(ref p,unchecked(uint.MaxValue-31u+16*i));
                Expect(i%3==0?speed<4:speed==10,"outgoing gap release and wrap "+i);
            }
            Expect(p.Stats[0].Egress==4,"native egress turns");
            Expect(Speed(ref p,96,0)==0,"never override a game hold");
            Expect(Speed(ref p,96,-2)==-2,"never override a reverse direction");
            p=Traffic(7);
            p.Profile=9;
            p.Sites.Owners[Road]=new Owner {m_Owner=Id(88)};
            Expect(Speed(ref p)==10,"public street excluded in the release");
        }
        private static void InternalOption()
        {
            foreach(BlockerType kind in Enum.GetValues(typeof(BlockerType)))
            {
                bool allowed=kind==BlockerType.Continuing || kind==BlockerType.Crossing;
                var b=new Blocker {m_Blocker=B,m_Type=kind};
                Expect(PassRules.Candidate(A,b)==allowed,"blocker "+kind);
                b.m_Blocker=A;
                Expect(!PassRules.Candidate(A,b),"self "+kind);
                b.m_Blocker=Entity.Null;
                Expect(!PassRules.Candidate(A,b),"no entity "+kind);
            }
            foreach(var speed in new[]{-0f,-2f,float.NegativeInfinity,float.PositiveInfinity,float.NaN})
                Expect(!PassRules.Forward(speed),"reverse or invalid "+speed);
            Expect(PassRules.Forward(0) && PassRules.Forward(9),"forward direction");
            Expect(!PassRules.Available(CarLaneFlags.IgnoreBlocker),"native ignore bit");
            Expect(!PassRules.Available(CarLaneFlags.IsBlocked),"native blocked reroute");
            var saved=CarLaneFlags.FixedLane|CarLaneFlags.Reserved;
            var temporary=PassRules.Change(saved,false);
            Expect(temporary==(saved|CarLaneFlags.IgnoreBlocker),"set a single bit");
            Expect(PassRules.Change(temporary|CarLaneFlags.Checked,true)==(saved|CarLaneFlags.Checked),"preserve new native flags");
            Expect(PassRules.Change(saved,true)==saved,"native already cleared the bit");
            var p=Traffic(7f);
            p.Profile=9;
            p.Path[A]=new(new CarNavigationLane {m_Lane=Road});
            p.Path[B]=new(new CarNavigationLane {m_Lane=Road});
            Expect(Speed(ref p)<4,"default braking");
            p.Ignore=true;
            Expect(Speed(ref p)==10,"opt-in pair");
            p.Ignore=false;
            Expect(Speed(ref p)<4,"off restores braking");
            p.Ignore=true;
            p.Signals[Road]=default;
            Expect(Speed(ref p)<4,"signal remains protected");
            p.Signals.Clear();
            p.Connections[Road]=default;
            Expect(Speed(ref p)<4,"connection remains protected");
            p.Connections.Clear();
            p.Path[B]=new(new CarNavigationLane {m_Lane=Id(902)});
            Expect(Speed(ref p)<4,"public road next");
            p.Path[B]=new(new CarNavigationLane {m_Lane=Road,m_Flags=CarLaneFlags.TransformTarget});
            Expect(Speed(ref p)<4,"bay next");
            foreach(var boundary in new[]{CarLaneFlags.Connection,CarLaneFlags.EndOfPath,CarLaneFlags.Queue,
                    CarLaneFlags.ParkingSpace,CarLaneFlags.Interruption,CarLaneFlags.ResetSpeed,CarLaneFlags.EnteringRoad})
                Expect(!p.Sites.Interior(new CarCurrentLane {m_Lane=Road,m_LaneFlags=boundary},Site),"exclude "+boundary);
            p=Traffic(9.5f);
            p.Profile=9;
            p.Targets[A]=new Target {m_Target=Id(900)};
            p.Trucks[B]=new DeliveryTruck {m_State=DeliveryTruckFlags.Returning};
            p.Tenants[Id(900)]=new Game.Buildings.PropertyRenter {m_Property=Site};
            Expect(Speed(ref p)<10,"on-site tenant is an arrival");
            p.Targets[A]=new Target {m_Target=Entity.Null};
            p.Poses[B]=At(7f);
            Expect(Speed(ref p)<4 && p.Stats[0].Out==0,"null target is not departing");
        }
        public static string RunYieldTests()
        {
            checks=0;
            var p=Traffic(6.2f);
            Expect(Speed(ref p)<1,"near-contact braking");
            p=Traffic(7f);
            float speed=Speed(ref p);
            Expect(speed>0 && speed<10 && speed*(16f/60f)<=1.0001f,"next step preserves front gap");
            p=Traffic(7f);
            p.Moves[B]=new Moving {m_Velocity=new float3(0,0,2)};
            speed=Speed(ref p);
            Expect(speed>=2 && (speed-2)*(16f/60f)<=1.0001f,"moving lead truck");
            p=Traffic(6.2f);
            p.Poses[B]=At(6.2f,4); Expect(Speed(ref p)==10,"neighbouring lane");
            p.Poses[B]=At(6.2f,0,4); Expect(Speed(ref p)==10,"different elevations");
            p.Poses[B]=At(-6.2f); Expect(Speed(ref p)==10,"truck behind");
            p.Poses[B]=At(6.2f); p.Hidden[B]=default; Expect(Speed(ref p)==10,"hidden vehicle");
            p=Traffic(6.2f); p.Sites.Owners[Road]=new Owner {m_Owner=Id(88)};
            Expect(Speed(ref p)==10,"public road carrying a site access restriction");
            p=Traffic(6.2f); p.Lanes[0].m_ChangeLane=Id(9); Expect(Speed(ref p)==10,"lane change");
            p=Traffic(6.2f); Expect(Speed(ref p,16,0)==0,"never release another system's hold");
            Expect(Speed(ref p,16,-1.25f)==-1.25f,"never rewrite a reverse instruction");
            Expect(math.asuint(Speed(ref p,16,-0f))==0x80000000u,"preserve the native reverse sign on a standstill");
            Expect(float.IsNaN(Speed(ref p,16,float.NaN)),"do not convert invalid speed into movement");
            p=Traffic(10f);
            p.Moves[B]=new Moving {m_Velocity=new float3(0,0,5)};
            speed=Speed(ref p);
            Expect(speed>5 && (speed-5)*(16f/60f)<3.6f,"follow moving vehicle without closing gap");
            // A crossing outside the next 16/60 s no longer pre-emptively
            // slows a truck. Once close, predict actual lateral occupation.
            p=Traffic(12f);
            p.Poses[B]=At(12,1.5f);
            p.Moves[B]=new Moving {m_Velocity=new float3(4,0,0)};
            speed=Speed(ref p);
            Expect(speed==10,"no extra braking for a distant crossing");
            p.Poses[B]=At(12,4f);
            Expect(Speed(ref p)==10,"release after the trailer clears the crossing");
            p.Poses[B]=At(12,1.5f);
            p.Moves[B]=new Moving {m_Velocity=new float3(-4,0,0)};
            Expect(Speed(ref p)==10,"a distant approaching trailer cannot yet cross");
            p.Poses[B]=At(8.5f,1.5f);
            speed=Speed(ref p);
            Expect(speed>0 && speed<10,"approaching trailer still has priority");
            p.Moves[B]=new Moving {m_Velocity=new float3(4,0,0)};
            Expect(Speed(ref p)==10,"trailer has already cleared when cab arrives");
            p.Poses[B]=At(7f,1.5f);
            Expect(Speed(ref p)<10,"yield when the trailer is still in the conflict area");
            PrivateLaneProtection();
            GateAndApproach();
            InternalOption();
            return $"PASS: {checks} yield checks. Distance, trailer, public road, leases and recovery.";
        }
    }
}

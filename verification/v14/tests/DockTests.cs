using System;
using Game.Common;
using Game.Objects;
using Game.Pathfind;
using Game.Simulation;
using Game.Vehicles;
using Unity.Entities;
using Unity.Mathematics;

namespace StorageYardTerminalFlow
{
    public sealed partial class Flow
    {
        private static Flow Docks(ArrivalJob j, uint a=3, uint b=11)
        {
            var dock = new Flow {terminal=j.Terminal, transfer=j.Transfer};
            var em = dock.EntityManager;
            for (int k=0;k<Cars.Length;++k)
            {
                Entity id = Cars[k];
                em.SetComponentData(id,j.Truck[k]);
                em.SetComponentData(id,j.Lanes[k]);
                em.SetComponentData(id,j.Targets[k]);
                em.SetComponentData(id,j.Navigation[k]);
                em.SetComponentData(id,j.Info[k]);
                em.SetComponentData(id,j.Paths[k]);
                em.SetComponentData(id,j.Moves[k]);
                em.SetComponentData(id,j.Upcoming.Rows[k]);
                em.SetComponentData(id,new UpdateFrame(k==0 ? a : b));
            }
            return dock;
        }
        private static void AtBay(ref ArrivalJob job, int k)
        {
            Entity bay = Id(30+k);
            job.Lanes[k] = new CarCurrentLane {m_Lane=bay, m_LaneFlags=Endpoint | CarLaneFlags.EndReached};
            job.Upcoming.Rows[k].Clear();
            job.Positions[Cars[k]]=job.Positions[bay];
            job.Navigation[k].m_MaxSpeed=6;
        }

        private static void HoldLimit(int kind,uint maxWait,uint start,uint firstGroup = 3)
        {
            // A cab is at a real bay while a second cab has not stopped yet.
            // Each scan can stage a hold. Only the original group may apply it.
            var j=Pair(kind);
            AtBay(ref j,0);
            j.Moves[1].m_Velocity = new float3(0,0,4);
            j.Positions[Cars[1]] = j.Positions[Id(31)];
            var pose=j.Positions[Cars[1]];
            pose.m_Position.z-=kind==0?1f:4f;
            j.Positions[Cars[1]]=pose;
            var d=Docks(j,firstGroup,11);
            var em=d.EntityManager;
            var origin=j.Lanes[0];
            int heldTicks=0;
            for (uint i=0;i<maxWait+32;++i)
            {
                uint frame=unchecked(start+i);
                d.DockStep(frame,ref j);
                bool expected=i<maxWait && (frame & 15u)==firstGroup;
                var lane=em.GetComponentData<CarCurrentLane>(Cars[0]);
                bool blocked=(lane.m_LaneFlags & CarLaneFlags.EndReached)==0;
                Assert(!d.dockFault && expected==blocked,$"kind {kind}, hold boundary +{i}");
                if (blocked)
                {
                    ++heldTicks;
                    Assert(em.GetComponentData<CarNavigation>(Cars[0]).m_MaxSpeed==0,"a held truck must wait");
                }
                d.RestoreGroups();
                Assert(em.GetComponentData<CarCurrentLane>(Cars[0]).Equals(origin),"release original lane flags");
                Assert(d.undo.Count==0 && em.Moves==0,"holding cannot move the truck to another group");
            }
            uint firstTick = unchecked(firstGroup-start)&15u;
            uint expectedTicks = firstTick>=maxWait ? 0 : 1+(maxWait-firstTick-1)/16;
            Assert(heldTicks==expectedTicks && d.timedOut==1,"bounded hold, one expiry, no immediate rearm");
            d.visits.Clear();
            d.PlanDocks(unchecked(start+maxWait+72));
            Assert(d.waiting.Count==0,"stale waits expire");
        }

        private static void Groups(int kind,uint frame,uint first,uint second)
        {
            var j=Pair(kind);
            var d=Docks(j,first,second);
            var em=d.EntityManager;
            d.DockStep(frame,ref j);
            Assert(!d.dockFault && d.selected.Count==2 && d.undo.Count==2,"two eligible trucks in a batch");
            for (int k=0;k<2;++k)
            {
                Entity car=Cars[k];
                Assert(em.GetSharedComponent<UpdateFrame>(car).m_Index==(frame&15u),"same effective update frame");
                var marked=j.Lanes[k]; marked.m_LaneFlags|=Arrival;
                Assert(em.GetComponentData<CarCurrentLane>(car).Equals(marked),"only arrival bits changed");
                Assert(em.GetComponentData<DeliveryTruck>(car).Equals(j.Truck[k]),"no manual cargo edit");
            }
            // Simulate a confirmed native return for A and no transaction for B.
            var success=j.Truck[0]; success.m_State|=DeliveryTruckFlags.Returning;
            em.SetComponentData(Cars[0],success);
            var next=j.Lanes[0]; next.m_Lane=Id(57);
            em.SetComponentData(Cars[0],next);
            var pending=em.GetComponentData<CarCurrentLane>(Cars[1]);
            pending.m_LaneFlags|=CarLaneFlags.HighBeams;
            em.SetComponentData(Cars[1],pending);
            d.RestoreGroups(); d.RestoreGroups();
            Assert(em.GetSharedComponent<UpdateFrame>(Cars[0]).m_Index==first &&
                   em.GetSharedComponent<UpdateFrame>(Cars[1]).m_Index==second,"restore both original groups");
            int expectedMoves=2*((first==(frame&15u)?0:1)+(second==(frame&15u)?0:1));
            Assert(em.Moves==expectedMoves,"no structural work for a group already active");
            Assert(d.failed==1 && d.served==1 && d.undo.Count==0,"restore exactly once");
            Assert(em.GetComponentData<CarCurrentLane>(Cars[0]).Equals(next),"preserve completed route");
            var expected=j.Lanes[1]; expected.m_LaneFlags|=CarLaneFlags.HighBeams;
            Assert(em.GetComponentData<CarCurrentLane>(Cars[1]).Equals(expected),"rollback only synthetic bits");
        }

        private static void Faults()
        {
            var j=Pair(1);
            var d=Docks(j);
            d.EntityManager.FailAt=2;
            d.DockStep(32,ref j);
            Assert(d.dockFault && d.undo.Count==0 && UnityEngine.Debug.LastError.Contains("Injected group"),
                   "second group move failure must disable coordination and unwind");
            for (int k=0;k<2;++k)
            {
                var em=d.EntityManager;
                Assert(em.GetSharedComponent<UpdateFrame>(Cars[k]).m_Index==(k==0 ? 3u:11u),"restore after exception");
                Assert(em.GetComponentData<CarCurrentLane>(Cars[k]).Equals(j.Lanes[k]),"restore flags after exception");
            }
            d=Docks(j);
            d.DockStep(32,ref j);
            d.EntityManager.Delete(Cars[0]);
            var replacement = new Entity {Index=Cars[0].Index,Version=Cars[0].Version+1};
            d.EntityManager.SetComponentData(replacement,new UpdateFrame(7));
            d.RestoreGroups();
            Assert(d.undo.Count==0 && d.EntityManager.GetSharedComponent<UpdateFrame>(replacement).m_Index==7,
                   "do not modify a recycled entity index");
        }

        private static void Invalidation()
        {
            var j=Pair(1); AtBay(ref j,0);
            var d=Docks(j);
            var car=Cars[0];
            var p=new Plan { Car=car, Yard=Yard, Bay=Id(30), Group=3, Hold=true, Limit=0f };
            foreach (var change in new Action<MemoryWorld>[] {
                em=>em.SetComponentData(car,new UpdateFrame(5)),
                em=>em.SetComponentData(car,new PathOwner {m_State=PathFlags.Pending}),
                em=>em.SetComponentData(car,new Target {m_Target=Home}),
                em=>em.SetComponentData(car,new PathInformation {m_Destination=Home}),
                em=>em.SetComponentData(car,new DynamicBuffer<ServiceDispatch>(default(ServiceDispatch))),
                em=>em.SetComponentData(car,new DeliveryTruck {m_State=DeliveryTruckFlags.Returning}),
                em=>em.SetComponentData(car,new DynamicBuffer<CarNavigationLane>(new CarNavigationLane {m_Lane=Id(31)})),
                em=>em.SetComponentData(car,new Unspawned()),
            })
            {
                d=Docks(j); change(d.EntityManager);
                d.ApplyPlan(p);
                Assert(d.undo.Count==0 && d.EntityManager.GetComponentData<CarNavigation>(car).m_MaxSpeed==6,
                       "reject stale hold");
            }
            d.visits.Add(new Visit {Car=car,Yard=Yard,Bay=Id(30),AtEnd=true,Ready=true});
            d.visits.Add(new Visit {Car=Cars[1],Yard=Home,Bay=Id(31),AtEnd=true,Ready=true});
            d.PlanDocks(64);
            Assert(d.plans.Count==0 && d.selected.Count==0,"never pair or hold across sites");
            d=Docks(j);
            d.EntityManager.SetComponentData(car,new CarNavigation {m_MaxSpeed=-1f});
            d.ApplyPlan(p);
            Assert(d.undo.Count==0 && d.EntityManager.GetComponentData<CarCurrentLane>(car).Equals(j.Lanes[0]),
                   "do not suppress an arrival if the truck has since started reversing");
        }

        private static void PhysicalSeparation()
        {
            foreach (float distance in new[]{5f,6.24f,6.26f,10f})
            {
                var j=Pair();
                j.Positions[Cars[1]]=At(0,distance);
                j.Lanes[1].m_Lane=Id(20);
                j.Lanes[1].m_CurvePosition.x=distance/14;
                j.Upcoming.Rows[1][0]=j.Upcoming.Rows[0][0];
                // Deliberately omit the neighbouring cab from both indices.
                j.LaneObjects.Clear(); j.LaneTree.Clear(); j.MovingTree.Clear();
                var d=Docks(j);
                d.DockStep(32,ref j);
                Assert(!d.dockFault && d.selected.Count==(distance>=6.25f?2:0),"25 cm full body clearance");
                d.RestoreGroups();
            }
            var rig=Pair(1);
            var trailer=Id(90);
            rig.Layouts[Cars[0]]=new(new LayoutElement {m_Vehicle=Cars[0]},new LayoutElement {m_Vehicle=trailer});
            Assert(!rig.PairClear(Cars[0],Cars[1]),"no pair when trailer geometry is missing");
            rig.Prefabs[trailer]=rig.Prefabs[Cars[0]];
            rig.Positions[trailer]=At(14,-6.24f);
            Assert(!rig.PairClear(Cars[0],Cars[1]) && !rig.PairClear(Cars[1],Cars[0]),"trailer violates clearance");
            rig.Positions[trailer]=At(14,-6.26f);
            Assert(rig.PairClear(Cars[0],Cars[1]) && rig.PairClear(Cars[1],Cars[0]),"trailer clears by 26 cm");
            Assert(!rig.PairClear(Cars[0],Cars[0]),"never pair an entity with itself");
        }

        private static void InterruptedHold()
        {
            var j=Pair(1);
            AtBay(ref j,0);
            j.Moves[1].m_Velocity=new float3(0,0,4);
            var d=Docks(j,0,5);
            d.DockStep(32,ref j);
            Assert(d.held==1 && d.selected.Count==0,"do not serve a passing truck");
            d.RestoreGroups();
            d.EntityManager.Delete(Cars[1]);
            d.DockStep(40,ref j);
            Assert(d.plans.Count==0 && d.selected.Count==0,"do not hold for a missing partner");
            d.DockStep(48,ref j);
            Assert(d.held==1 && d.undo.Count==0,"no hold on the next active tick after partner left");
            d=Docks(j,0,5);
            d.DockStep(32,ref j);
            d.RestoreGroups();
            d.EntityManager.SetComponentData(Cars[1], default(Moving));
            d.DockStep(40,ref j);
            Assert(d.selected.Count==2 && d.waiting.Count==0,"ready partner supersedes hold");
            d.RestoreGroups();
            Assert(d.EntityManager.GetSharedComponent<UpdateFrame>(Cars[1]).m_Index==5,"partner group restored");
        }
        private static void UnpairedArrival()
        {
            // The other truck drives towards its own stop, but cannot possibly
            // reach it on this scan. Never wait for a distant partner.
            for(int kind=0;kind<3;++kind)
            {
                var j=Pair(kind);
                j.Zones=false; j.Coordinated=true;
                AtBay(ref j,0);
                var target=j.Positions[Id(31)];
                target.m_Position.z-=kind==0 ? 11.5f : 41.5f;
                j.Positions[Cars[1]]=target;
                j.Moves[1].m_Velocity=new float3(0,0,5);
                var d=Docks(j,0,5);
                d.DockStep(32,ref j);
                var em=d.EntityManager;
                Assert(!d.dockFault && d.waiting.Count==0 && d.undo.Count==0 && d.held==0,
                    $"no wait for a distant partner, site {kind}");
                Assert(em.GetComponentData<CarCurrentLane>(Cars[0]).Equals(j.Lanes[0]) &&
                    em.GetComponentData<CarNavigation>(Cars[0]).m_MaxSpeed==6,
                    "native arrival stays untouched");
                d.RestoreGroups();
            }
        }

        private static void CandidateValidation()
        {
            foreach (var change in new Action<MemoryWorld>[] {
                em=>em.SetComponentData(Cars[1],new PathOwner {m_State=PathFlags.Pending}),
                em=>em.SetComponentData(Cars[1],new PathInformation {m_Destination=Home}),
                em=>em.SetComponentData(Cars[1],new DeliveryTruck {m_State=DeliveryTruckFlags.TransactionCancelled}),
                em=>em.SetComponentData(Cars[1],new DeliveryTruck {m_State=DeliveryTruckFlags.Returning}),
                em=>em.SetComponentData(Cars[1],new CarNavigation {m_MaxSpeed=-1f}),
                em=>em.SetComponentData(Cars[1],new CarNavigation {m_MaxSpeed=float.NaN}),
                em=>em.SetComponentData(Cars[1],new Moving {m_Velocity=new float3(0,0,float.NaN)}),
                em=>em.SetComponentData(Cars[1],new Moving {m_Velocity=new float3(0,0,12)}),
            })
            {
                var j=Pair(1);
                j.Zones=false; j.Coordinated=true;
                var d=Docks(j,0,7);
                change(d.EntityManager);
                d.DockStep(32,ref j);
                Assert(!d.dockFault && d.selected.Count==0 && d.EntityManager.Moves==0,
                    "ineligible partner cannot trigger synchronization");
                d.RestoreGroups();
            }
        }
        private static void RemainingLanes()
        {
            // Straight-line proximity alone must not hold the first arrival
            // when the next truck still has a long approach route.
            foreach(var x in new (bool rail,int lanes,float distance,bool wait)[]{
                (false,2,7f,true), (false,2,7.01f,false), (false,3,1f,false),
                (true,2,32f,true), (true,2,32.01f,false), (true,3,25f,false),
                (true,5,23f,true), (true,5,23.01f,false), (true,6,1f,false)
            })
            {
                var d=new Flow();
                d.visits.Add(new Visit {Car=Cars[0],Yard=Yard,Bay=Id(30),AtEnd=true,Ready=true,Rail=x.rail});
                d.visits.Add(new Visit {Car=Cars[1],Yard=Yard,Bay=Id(31),Rail=x.rail,
                    Remaining=x.lanes,Distance=x.distance});
                d.PlanDocks(64);
                Assert(d.waiting.ContainsKey(Cars[0])==x.wait,"arrival preview "+x);
                Assert(d.selected.Count==0,"do not synchronize before the other cab is ready");
            }
        }

        private static void TerminalFingers()
        {
            foreach (int kind in new[]{0,1,2})
            foreach (float speed in new[]{1.25f,1.89f,1.91f})
            {
                var j=Pair(kind);
                j.Coordinated=true; j.Zones=false;
                for (int i=0;i<2;i++)
                {
                    var point=j.Positions[Id(30+i)].m_Position;
                    j.Positions[Cars[i]]=At(point.x,point.z-10f);
                    j.Curves[Id(20+i)]=Straight(point.x,point.z-10f,point.z);
                    j.Moves[i].m_Velocity=new float3(0,0,speed);
                }
                var d=Docks(j,0,5);
                d.DockStep(32,ref j);
                bool expected=(kind==1 && speed<=1.9f) || speed<=1.25f;
                Assert(!d.dockFault && d.selected.Count==(expected?2:0),
                    $"10m limit for site {kind} at {speed}m/s");
                d.RestoreGroups();
            }
        }
        private static void ApproachControl()
        {
            var j=Pair(1);
            j.Coordinated=true; j.Zones=false;
            for (int i=0;i<2;++i)
            {
                float z=i==0 ? 13f : 10f;
                j.Positions[Cars[i]]=At(14*i,z);
                j.Curves[Id(20+i)]=Straight(14*i,z,15);
                j.Moves[i].m_Velocity=new float3(0,0,i==0?1.5f:4f);
                j.Navigation[i].m_MaxSpeed=5;
            }
            var d=Docks(j,0,7);
            d.DockStep(32,ref j);
            Assert(!d.dockFault && d.waiting.Count==0 && d.selected.Count==0,"no stop on the approach");
            float limit=d.EntityManager.GetComponentData<CarNavigation>(Cars[0]).m_MaxSpeed;
            Assert(limit>0 && limit<5,"approaching terminal trucks keep moving slowly");
            Assert(d.undo.Count==0,"no synthetic arrival on the approach");
            d.EntityManager.SetComponentData(Cars[1],new Moving {m_Velocity=new float3(0,0,1.5f)});
            d.DockStep(40,ref j);
            Assert(d.selected.Count==2 && d.waiting.Count==0,"two slow trucks on parallel terminal lanes");
            d.RestoreGroups();
            Run(j,0,"no solo terminal approach");
            var yard=Pair();
            yard.Coordinated=true; yard.Zones=false;
            Run(yard,0,"no single-truck early arrival on the approach before coordination");
        }
        private static void FinalApproach()
        {
            foreach (int kind in new[]{0,1,2})
            foreach (var test in new (float distance,float speed,bool accepted)[] {
                (1f,3.5f,true), (1f,3.61f,false), (1.61f,3.5f,false), (0.5f,1.8f,true) })
            {
                var j=Pair(kind);
                j.Coordinated=true; j.Zones=false;
                var target=j.Positions[Id(30)].m_Position;
                j.Positions[Cars[0]]=At(target.x,target.z-test.distance);
                j.Curves[Id(20)]=Straight(target.x,target.z-test.distance,target.z);
                j.Moves[0].m_Velocity=new float3(0,0,test.speed);
                var d=Docks(j,3,5);
                d.EntityManager.Delete(Cars[1]);
                d.DockStep(32,ref j);
                Assert(!d.dockFault && (d.selected.Count==1)==test.accepted,"last braking step only");
                Assert(d.railBatches==0 && d.yardBatches==0 && d.aligned==(test.accepted?1:0),
                    "lone truck is never counted as a coordinated pair");
                d.RestoreGroups();
                Assert(d.EntityManager.GetSharedComponent<UpdateFrame>(Cars[0]).m_Index==3 &&
                    d.EntityManager.GetComponentData<CarCurrentLane>(Cars[0]).Equals(j.Lanes[0]),
                    "restore group and flags after an unconfirmed approach");
            }
        }
        private static void TransferLoop()
        {
            // Cover a close partner and a vehicle still on the outer loop.
            foreach (var x in new (float own,int remaining,float distance,bool moving,bool respond)[] {
                (6.2f,5,18f,true,false), (6.11f,4,17.52f,true,true),
                (6.1f,5,17.9f,true,true), (6.3f,5,18f,true,true),
                (2f,2,10f,false,false), (2f,2,6f,false,true), (2f,1,32.1f,true,false)
            })
            {
                var first = new Visit { Rail=true,Transfer=true,Distance=x.own };
                var next = new Visit { Rail=true,Transfer=true,Distance=x.distance,
                                       Remaining=x.remaining,Moving=x.moving };
                Assert(Closing(first,next)==x.respond, "transfer loop eligibility "+x);
                first.Transfer=false;
                Assert(Closing(first,next)==(x.distance<=32f),"train terminal rules unchanged "+x);
            }
            foreach (var kind in new[] {0,1,2})
            foreach (var x in new (float distance,float speed)[] {(3.4f,2.1f),(3.6f,2.1f),(3.4f,2.3f)})
            {
                var j=Pair(kind);
                j.Coordinated=true; j.Zones=false;
                AtBay(ref j,0);
                j.Lanes[0].m_LaneFlags=Endpoint;
                var pt=j.Positions[Id(30)].m_Position;
                j.Positions[Cars[0]]=At(pt.x,pt.z-x.distance);
                j.Moves[0].m_Velocity=new float3(0,0,x.speed);
                var d=Docks(j);
                d.EntityManager.Delete(Cars[1]);
                d.DockStep(32,ref j);
                bool accept=kind==2 && x.distance<=3.5f && x.speed<=2.2f;
                Assert(!d.dockFault && d.selected.Count==(accept?1:0),"single short approach "+x);
                d.RestoreGroups();
            }
        }
        public static string RunDockTests()
        {
            checks=0;
            Groups(0,32,0,11); Groups(1,40,3,11); Groups(2,32,0,0);
            Faults(); Invalidation(); PhysicalSeparation(); InterruptedHold(); ApproachControl();
            UnpairedArrival(); CandidateValidation(); RemainingLanes(); TerminalFingers(); FinalApproach(); TransferLoop();
            // The 8-tick yard wait can contain either one or zero native turns.
            HoldLimit(0,8,32); HoldLimit(0,8,32,10); HoldLimit(0,8,uint.MaxValue-7u,15);
            HoldLimit(1,96,32); HoldLimit(2,96,uint.MaxValue-15u);
            return $"PASS: {checks} dock checks. Holds 8/96 ticks, rollback, group restoration and rig separation.";
        }
    }
}

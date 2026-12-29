using Game.Common;
using Game.Objects;
using Game.Pathfind;
using Game.Simulation;
using Game.Vehicles;
using Unity.Mathematics;

namespace StorageYardTerminalFlow
{
    public sealed partial class Flow
    {
        // Pair() constructs a valid straight lane, a bay and a second truck.
        // Move the cab and trim its lane together so the path really ends at
        // the chosen stop, then remove the partner from the active ECS query.
        private static ArrivalJob ApproachAt(int kind, float distance, float speed)
        {
            var j = Pair(kind);
            j.Coordinated = true;
            j.Zones = false;
            for (int i=0; i<2; i++)
            {
                var point = j.Positions[Id(30+i)].m_Position;
                j.Positions[Cars[i]] = At(point.x, point.z-distance);
                j.Curves[Id(20+i)] = Straight(point.x, point.z-distance, point.z);
                j.Moves[i].m_Velocity = new float3(0,0,speed);
            }
            return j;
        }

        private static void Single(ArrivalJob j, bool accept, string label)
        {
            var d = Docks(j,3,7);
            var em = d.EntityManager;
            em.Delete(Cars[1]);
            d.DockStep(32,ref j);
            Assert(!d.dockFault && d.selected.Count==(accept?1:0) && d.aligned==(accept?1:0), label);
            Assert(d.railBatches==0 && d.yardBatches==0 && d.held==0, "no fake partner "+label);
            var expected = j.Lanes[0];
            if (accept) expected.m_LaneFlags |= Arrival;
            Assert(em.GetComponentData<CarCurrentLane>(Cars[0]).Equals(expected), "arrival flags "+label);
            Assert(em.GetComponentData<DeliveryTruck>(Cars[0]).Equals(j.Truck[0]) &&
                   em.GetComponentData<CarNavigation>(Cars[0]).Equals(j.Navigation[0]) &&
                   math.all(math.asuint(em.GetComponentData<Moving>(Cars[0]).m_Velocity) ==
                            math.asuint(j.Moves[0].m_Velocity)), "native cargo and speed "+label);
            d.RestoreGroups();
            Assert(em.GetSharedComponent<UpdateFrame>(Cars[0]).m_Index==3 &&
                   em.GetComponentData<CarCurrentLane>(Cars[0]).Equals(j.Lanes[0]) &&
                   d.undo.Count==0, "restore unconfirmed delivery "+label);
        }

        private static void LastLane()
        {
            Assert(Approach.FinalSpeed(true,1.6f*1.6f)==5.5f &&
                   Approach.FinalSpeed(false,1.6f*1.6f)==4.2f, "terminal handoff boundary");
            foreach (var kind in new[]{0,1,2})
            {
                bool extended = Mod.Improved && kind!=2;
                string site = $"profile {Mod.Profile} site {kind} ";
                Single(ApproachAt(kind,1.5f,3.6f),true,site+"original final step");
                Single(ApproachAt(kind,2.5f,4.2f),extended,site+"extended final step");
                Single(ApproachAt(kind,2.51f,4.2f),false,site+"outside final step");
                Single(ApproachAt(kind,2.5f,4.21f),false,site+"above speed bound");
                Single(ApproachAt(kind,1f,4.1f),extended,site+"short rolling handoff");
                Single(ApproachAt(kind,1.59f,5.5f),Mod.Improved && kind==1,site+"terminal final step");
                Single(ApproachAt(kind,1.61f,5.5f),false,site+"outside terminal final step");
                Single(ApproachAt(kind,1f,5.51f),false,site+"above terminal speed bound");
                Single(ApproachAt(kind,9.6f,1.9f),Mod.Improved && kind==1,site+"straight finger");
                Single(ApproachAt(kind,9.61f,1.9f),false,site+"distant finger");
                Single(ApproachAt(kind,9.5f,1.91f),false,site+"fast finger");
                var atBay = ApproachAt(kind,2.5f,4.1f);
                AtBay(ref atBay,0);
                atBay.Lanes[0].m_LaneFlags = Endpoint;
                Single(atBay,false,site+"old limit on transform target");
            }
            var terminal = new Visit {Rail=true};
            var next = new Visit {Rail=true,Remaining=1,Distance=6.01f};
            Assert(Closing(terminal,next)==!Mod.Improved,"waiting for a stopped train terminal partner");
            next.Distance = 6f;
            Assert(Closing(terminal,next),"stopped within six metres");
            next.Distance = 9f;
            next.Moving = true;
            Assert(Closing(terminal,next),"rolling partner");
            next.Moving = false;
            next.Ready = true;
            Assert(Closing(terminal,next),"ready partner can pair when stopped");
        }

        private static void LastLaneGuards(int kind)
        {
            var j = ApproachAt(kind,2.4f,4.1f);
            var d = Docks(j,3,7);
            d.DockStep(32,ref j);
            Assert(!d.dockFault && d.selected.Count==2 && d.aligned==0 &&
                   d.yardBatches+d.railBatches==1, "preserve simultaneous deliveries");
            d.RestoreGroups();
            j = ApproachAt(kind,2.4f,4.1f);
            j.Lanes[0].m_LaneFlags |= CarLaneFlags.TurnRight;
            Single(j,false,"turn retained");
            j = ApproachAt(kind,2.4f,4.1f);
            j.Paths[0].m_State = PathFlags.Pending;
            Single(j,false,"pending path");
            j = ApproachAt(kind,2.4f,4.1f);
            j.Truck[0].m_State |= DeliveryTruckFlags.Returning;
            Single(j,false,"outbound cab");
            j = ApproachAt(kind,2.4f,4.1f);
            j.Owners[Id(20)] = new Owner {m_Owner=Home};
            Single(j,false,"foreign lane");
            j = ApproachAt(kind,2.4f,4.1f);
            j.Upcoming.Rows[0].Insert(0,new CarNavigationLane {m_Lane=Id(20)});
            Single(j,false,"additional lane");
            j = ApproachAt(kind,2.4f,4.1f);
            var stop = j.Spawn[Id(30)];
            stop.m_ConnectedLane1 = Id(21);
            j.Spawn[Id(30)] = stop;
            Single(j,false,"wrong connecting lane");
            j = ApproachAt(kind,2.4f,4.1f);
            j.Positions[Cars[1]] = j.Positions[Cars[0]];
            j.MovingTree.Add(Cars[1]);
            Single(j,false,"occupied dock");
            j = ApproachAt(kind,2.4f,float.NaN);
            Single(j,false,"invalid speed");
        }

        private static void NavigationDirection()
        {
            // The sign bit selects reverse even at a standstill. Check all
            // three consumers of the speed, including a stale scheduled hold.
            foreach (float limit in new[]{0f,-0f,-1f,float.PositiveInfinity,float.NegativeInfinity})
            {
                bool forward = math.asuint(limit)==0;
                string label = "navigation speed bits "+math.asuint(limit);
                var j = ApproachAt(0,2.4f,4.1f);
                j.Navigation[0].m_MaxSpeed = limit;
                Single(j,forward,label);

                j = Pair();
                j.Zones = false;
                AtBay(ref j,0);
                j.Lanes[0].m_LaneFlags = Endpoint;
                j.Navigation[0].m_MaxSpeed = limit;
                Run(j,forward?1:0,"endpoint "+label);

                j = Pair();
                AtBay(ref j,0);
                j.Navigation[0].m_MaxSpeed = limit;
                var d = Docks(j);
                var em = d.EntityManager;
                d.ApplyPlan(new Plan {Car=Cars[0],Yard=Yard,Bay=Id(30),Group=3,Hold=true,Limit=0});
                Assert(d.held==(forward?1:0) && d.undo.Count==d.held,"revalidate hold "+label);
                Assert(math.asuint(em.GetComponentData<CarNavigation>(Cars[0]).m_MaxSpeed)==math.asuint(limit),
                       "preserve sign and magnitude "+label);
                d.RestoreGroups();
                Assert(em.GetComponentData<CarCurrentLane>(Cars[0]).Equals(j.Lanes[0]),"restore hold "+label);
            }
        }

        public static string RunFlowTests()
        {
            checks = 0;
            int old = Mod.Profile;
            try
            {
                foreach (int profile in new[]{9,10,11,12})
                {
                    Mod.Profile = profile;
                    LastLane();
                    if (!Mod.Improved) continue;
                    LastLaneGuards(0);
                    LastLaneGuards(1);
                    NavigationDirection();
                }
            }
            finally { Mod.Profile=old; }
            return $"PASS: {checks} final approach, terminal finger, partner and rollback checks.";
        }
    }

    // The older fixture provides one counter slot only. Find and Change
    // share five different counters and a growable, ordered selection.
    public sealed partial class InternalPass
    {
        internal sealed class NativeArray<T>
        {
            private readonly T[] counters = new T[5];
            public ref T this[int i] => ref counters[i];
        }
        internal sealed class NativeList<T> : System.Collections.Generic.List<T>
        {
            public int Length => Count;
        }
    }

    public sealed partial class YieldControl
    {
        private static InternalPass.Find FindBlocker(bool improved, float speed)
        {
            var p = Traffic(7f);
            var f = new InternalPass.Find {
                Blocks=new[]{new Blocker {m_Blocker=B, m_Type=BlockerType.Continuing}},
                Sites=p.Sites, Current=p.Current, Positions=p.Poses, Moving=p.Moves,
                Cars=p.Trucks, Next=p.Path, Hidden=p.Hidden, Signals=p.Signals,
                Connections=p.Connections, Paths=new(), Nav=new(), Crashed=new(), Trips=new(),
                Drivers=new(), Selected=new(), Totals=new(), Improved=improved
            };
            foreach (var id in new[]{A,B})
            {
                f.Cars[id]=default;
                f.Paths[id]=default;
                f.Next[id]=new(new CarNavigationLane {m_Lane=Road});
                f.Nav[id]=new CarNavigation {m_MaxSpeed=5f};
                f.Moving[id]=new Moving {m_Velocity=new float3(0,0,id==B?speed:0)};
            }
            return f;
        }

        private static void Probe(InternalPass.Find f, bool expected, string reason)
        {
            var before = f.Current[A];
            var chunk = new ArchetypeChunk {Ids=new[]{A}};
            f.Execute(chunk,0,false,default);
            Expect(f.Selected.Length==(expected?1:0) && (!expected || f.Selected[0]==A),reason);
            var change = new InternalPass.Change {Current=f.Current, Selected=f.Selected, Totals=f.Totals};
            change.Execute();
            var next = f.Current[A];
            Expect(next.m_LaneFlags==(expected?before.m_LaneFlags|CarLaneFlags.IgnoreBlocker:before.m_LaneFlags),
                   "temporary blocker flag "+reason);
            next.m_LaneFlags |= CarLaneFlags.Checked;
            f.Current[A] = next;
            change.Restore = true;
            change.Execute();
            before.m_LaneFlags |= CarLaneFlags.Checked;
            Expect(f.Selected.Length==0 && f.Current[A].Equals(before) &&
                   f.Totals[2]==(expected?1:0) && f.Totals[3]==f.Totals[2],
                   "only the borrowed flag is restored "+reason);
        }

        private static void NavigationChecks()
        {
            Probe(FindBlocker(false,0),true,"previous version");
            foreach (var speed in new[]{0f,.49f,.5f,1f,float.NaN,float.PositiveInfinity})
                Probe(FindBlocker(true,speed),speed==.5f || speed==1f,"other cab speed "+speed);
            var f = FindBlocker(true,1);
            f.Signals[Road] = default;
            Probe(f,false,"lane signal");
            f = FindBlocker(true,1);
            f.Next[B].Clear();
            Probe(f,false,"no lane after blocker");
            f = FindBlocker(true,1);
            f.Moving.Remove(B);
            Probe(f,false,"no blocker velocity");
            f = FindBlocker(true,1);
            f.Paths[A] = new PathOwner {m_State=PathFlags.Pending};
            Probe(f,false,"path pending");
            f = FindBlocker(true,1);
            f.Next[B] = new(new CarNavigationLane {m_Lane=Road,m_Flags=CarLaneFlags.TransformTarget});
            Probe(f,false,"loading bay next");
            f = FindBlocker(true,1);
            var lane = f.Current[A];
            lane.m_LaneFlags |= CarLaneFlags.IgnoreBlocker;
            f.Current[A] = lane;
            Probe(f,false,"native flag preserved");
            foreach (float speed in new[]{.2f,1f})
            {
                f = FindBlocker(true,speed);
                var trailer = Id(89);
                f.Blocks[0].m_Blocker = trailer;
                f.Drivers[trailer] = new Controller {m_Controller=B};
                Probe(f,speed>=.5f,"trailer controller speed "+speed);
            }
        }

        private static Pace PassingTraffic(float speed)
        {
            var p = Traffic(7f);
            p.Profile = 9;
            p.Improved = true;
            p.Ignore = true;
            p.Path[A] = new(new CarNavigationLane {m_Lane=Road});
            p.Path[B] = new(new CarNavigationLane {m_Lane=Road});
            p.Moves[A] = new Moving {m_Velocity=new float3(0,0,5)};
            p.Moves[B] = new Moving {m_Velocity=new float3(0,0,speed)};
            return p;
        }

        private static void ExpectNormalBraking(Pace p, string reason)
        {
            p.Ignore = false;
            float normal = Speed(ref p);
            p.Ignore = true;
            float guarded = Speed(ref p);
            Expect(normal < 10f && guarded == normal, "preserve braking "+reason);
            Expect(p.Stats[0].Bypass==0, "no bypass "+reason);
        }

        private static void GuardedLaneChecks()
        {
            // Both navigation and the extra yield check must respect the
            // game's own decision on the truck that is trying to pass.
            foreach (var flag in new[]{CarLaneFlags.IgnoreBlocker,CarLaneFlags.IsBlocked})
            {
                var f = FindBlocker(true,1f);
                var lane = f.Current[A];
                lane.m_LaneFlags |= flag;
                f.Current[A] = lane;
                Probe(f,false,"current lane "+flag);
                var p = PassingTraffic(1f);
                p.Current[A] = lane;
                p.Lanes[0] = lane;
                ExpectNormalBraking(p,"current lane "+flag);
            }

            foreach (var flag in new[]{CarLaneFlags.Queue, CarLaneFlags.QueueReached,
                CarLaneFlags.EndReached, CarLaneFlags.IsBlocked, CarLaneFlags.Roundabout,
                CarLaneFlags.ClearedForPathfind})
            {
                Expect(!PassRules.Through(flag), "restricted next lane "+flag);
                foreach (var car in new[]{A,B})
                {
                    string reason = "next lane "+flag+" on car "+car.Index;
                    var next = new CarNavigationLane {m_Lane=Road,m_Flags=flag|CarLaneFlags.Checked};
                    var f = FindBlocker(true,1f);
                    f.Next[car] = new(next);
                    Probe(f,false,reason);
                    var p = PassingTraffic(1f);
                    p.Path[car] = new(next);
                    ExpectNormalBraking(p,reason);
                }
            }
        }

        public static string RunPassTests()
        {
            checks = 0;
            NavigationChecks();
            GuardedLaneChecks();
            foreach (float speed in new[]{0f,.49f,float.NaN,float.NegativeInfinity,float.PositiveInfinity})
                Expect(!PassRules.Rolling(new float3(0,0,speed)), "not rolling "+speed);
            Expect(PassRules.Rolling(new float3(0,0,.5f)), "rolling threshold");
            foreach (float speed in new[]{0f,.49f,.5f,2f})
            {
                var p = PassingTraffic(speed);
                bool canPass = speed>=.5f;
                Expect((Speed(ref p)==10f)==canPass, "respect a stopped truck "+speed);
                Expect(p.Stats[0].Bypass==(canPass?1:0), "bypass measurement "+speed);
                p.Signals[Road] = default;
                Expect(Speed(ref p)<10f, "signal remains protected "+speed);
            }
            return $"PASS: {checks} internal passing and stopped lead truck checks.";
        }
    }
}

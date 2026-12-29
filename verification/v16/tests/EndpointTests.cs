using Game.Common;
using Game.Objects;
using Game.Simulation;
using Game.Vehicles;
using Unity.Mathematics;

namespace StorageYardTerminalFlow
{
    public sealed partial class Flow
    {
        // Exercise ArrivalJob itself. A later rejection in Gather cannot undo
        // an EndReached bit already set by this earlier pass.
        private static ArrivalJob EndpointCase(bool coordinated, bool spawn = true)
        {
            var j = Pair(1);
            j.Zones = false;
            j.Coordinated = coordinated;
            AtBay(ref j, 0);
            j.Lanes[0].m_LaneFlags = Endpoint;
            var target = j.Positions[Id(30)].m_Position;
            // Inside even the smaller 2.5 m tolerance so a bad spawn cannot
            // accidentally pass the test by missing the old fallback radius.
            j.Positions[Cars[0]] = At(target.x, target.z - 2f);
            if (!spawn)
            {
                j.Lanes[0].m_Lane = Id(20);
                j.Lanes[0].m_LaneFlags = CarLaneFlags.EndOfPath;
                j.Lanes[0].m_CurvePosition.x = j.Lanes[0].m_CurvePosition.z = 1f;
                j.Navigation[0].m_TargetPosition = target;
            }
            return j;
        }

        private static void CheckEndpoint(ArrivalJob j, bool accept, string label)
        {
            var truck = j.Truck[0];
            var target = j.Targets[0];
            var nav = j.Navigation[0];
            Run(j, accept ? 1 : 0, label);
            Assert(j.Stats[0].Changed == (accept ? 1 : 0) &&
                   j.Serviced.Count == (accept ? 1 : 0), "arrival count " + label);
            Assert(j.Truck[0].Equals(truck) && j.Targets[0].Equals(target) &&
                   j.Navigation[0].Equals(nav), "preserve native state " + label);
        }

        private static void SharedEndpoint(float offset, bool clear)
        {
            var j = EndpointCase(true);
            j.Improved = true;
            AtBay(ref j, 1);
            var bay = Id(30);
            var pos = j.Positions[bay].m_Position;
            for (int k = 0; k < 2; k++)
            {
                j.Lanes[k].m_Lane = bay;
                j.Lanes[k].m_LaneFlags = Endpoint;
                j.Positions[Cars[k]] = At(pos.x, pos.z + (k == 0 ? -offset : offset));
            }
            // Both cabs have just switched to the same spawn. Neither is
            // visible in the lane list or the moving-object tree yet.
            j.LaneObjects.Clear();
            j.LaneTree.Clear();
            j.MovingTree.Clear();
            string label = $"shared endpoint, profile {Mod.Profile}, spacing {2*offset}";
            Assert(j.PairClear(Cars[0], Cars[1]) == clear, "fixture " + label);
            CheckEndpoint(j, false, "defer both arrivals to the dock scan " + label);
            var d = Docks(j, 0, 0);
            d.DockStep(32, ref j);
            Assert(!d.dockFault && d.selected.Count == (clear ? 2 : 0) &&
                   d.railBatches == (clear ? 1 : 0) && d.aligned == 0, label);
            foreach (var car in Cars)
            {
                var lane = d.EntityManager.GetComponentData<CarCurrentLane>(car);
                Assert(lane.m_Lane == bay && lane.m_LaneFlags ==
                       (clear ? Endpoint | CarLaneFlags.EndReached : Endpoint), "native tick " + label);
            }
            d.RestoreGroups();
            foreach (var car in Cars)
                Assert(d.EntityManager.GetComponentData<CarCurrentLane>(car).m_LaneFlags == Endpoint,
                       "unconfirmed transaction " + label);
        }

        private static void SingleEndpoint(float distance, float speed, bool eligible)
        {
            var j = EndpointCase(true);
            j.Improved = true;
            var pos = j.Positions[Id(30)].m_Position;
            j.Positions[Cars[0]] = At(pos.x, pos.z - distance);
            j.Moves[0].m_Velocity = new float3(0, 0, speed);
            string label = $"single endpoint, profile {Mod.Profile}, distance {distance}, speed {speed}";
            CheckEndpoint(j, false, "wait for the dock scan " + label);
            Single(j, eligible, label);
        }

        public static string RunEndpointTests()
        {
            checks = 0;
            foreach (bool coordinated in new[] { false, true })
            {
                string mode = coordinated ? "coordinated " : "basic ";
                foreach (bool spawn in new[] { false, true })
                {
                    string label = mode + (spawn ? "spawn " : "lane ");
                    var j = EndpointCase(coordinated, spawn);
                    CheckEndpoint(j, true, label + "valid");
                    j = EndpointCase(coordinated, spawn);
                    j.Dispatch[Cars[0]] = new();
                    CheckEndpoint(j, true, label + "empty dispatch buffer");
                    j = EndpointCase(coordinated, spawn);
                    j.Hidden[Cars[0]] = default;
                    CheckEndpoint(j, false, label + "unspawned");
                    j = EndpointCase(coordinated, spawn);
                    j.Dispatch[Cars[0]] = new(default(ServiceDispatch));
                    CheckEndpoint(j, false, label + "pending dispatch");
                    j = EndpointCase(coordinated, spawn);
                    j.Owners.Remove(Cars[0]);
                    CheckEndpoint(j, false, label + "missing owner");
                    j = EndpointCase(coordinated, spawn);
                    j.Prefabs.Remove(Home);
                    CheckEndpoint(j, false, label + "missing owner prefab");
                    j = EndpointCase(coordinated, spawn);
                    j.Deleted[Home] = default;
                    CheckEndpoint(j, false, label + "deleted owner");
                    j = EndpointCase(coordinated, spawn);
                    j.Temp[Home] = default;
                    CheckEndpoint(j, false, label + "temporary owner");
                    foreach (var flag in new[] { CarLaneFlags.Connection, CarLaneFlags.ClearedForPathfind })
                    {
                        j = EndpointCase(coordinated, spawn);
                        j.Lanes[0].m_LaneFlags |= flag;
                        CheckEndpoint(j, false, label + flag);
                    }
                    j = EndpointCase(coordinated, spawn);
                    j.Lanes[0].m_LaneFlags |= CarLaneFlags.EndReached;
                    j.Hidden[Cars[0]] = default;
                    CheckEndpoint(j, false, label + "native arrival preserved");
                    j = EndpointCase(coordinated, spawn);
                    j.Truck[0].m_State = DeliveryTruckFlags.Returning;
                    CheckEndpoint(j, true, label + "return to owner");
                }

                var bay = Id(30);
                var job = EndpointCase(coordinated);
                var location = job.Spawn[bay];
                location.m_AccessRestriction = Home;
                job.Spawn[bay] = location;
                CheckEndpoint(job, false, mode + "wrong access restriction");
                job = EndpointCase(coordinated);
                location = job.Spawn[bay];
                location.m_Flags = default;
                job.Spawn[bay] = location;
                CheckEndpoint(job, false, mode + "entry not allowed");
                job = EndpointCase(coordinated);
                job.Roads.Remove(Id(20));
                CheckEndpoint(job, false, mode + "missing truck connection");
                job = EndpointCase(coordinated);
                job.Lanes[0].m_LaneFlags |= CarLaneFlags.HighBeams;
                job.Positions[Cars[0]] = At(0, 12f);
                CheckEndpoint(job, coordinated, mode + "three metre tolerance at a valid bay");
            }
            int original = Mod.Profile;
            try
            {
                foreach (int profile in new[] { 11, 12 })
                {
                    Mod.Profile = profile;
                    SharedEndpoint(1f, false);
                    SharedEndpoint(3.12f, false);
                    SharedEndpoint(3.125f, true);
                    SharedEndpoint(3.2f, true);
                    SingleEndpoint(3.5f, 2.2f, true);
                    SingleEndpoint(3.51f, 2.2f, false);
                    SingleEndpoint(3.5f, 2.21f, false);
                    var home = EndpointCase(true);
                    home.Improved = true;
                    home.Truck[0].m_State = DeliveryTruckFlags.Returning;
                    CheckEndpoint(home, true, "return to owner without dock coordination");
                }
            }
            finally { Mod.Profile = original; }
            return $"PASS: {checks} endpoint eligibility, shared bay clearance and return checks.";
        }
    }
}

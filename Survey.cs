using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Game.Buildings;
using Game.Common;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Debug = UnityEngine.Debug;
using Truck = Game.Vehicles.DeliveryTruck;
using Flags = Game.Vehicles.DeliveryTruckFlags;

namespace StorageYardTerminalFlow
{
    // Optional, read-only A/B probe. One count per cab, irrespective of trailer count.
    // Compare full, equal-length windows from fresh loads of the same starting save.
    internal sealed class Survey
    {
        private const uint Window = 512;
        private const Flags Exclude = Flags.DummyTraffic | Flags.TransactionCancelled | Flags.UpkeepDelivery;
        private static readonly CultureInfo CI = CultureInfo.InvariantCulture;
        private static readonly ComponentType[] Skip = { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() };

        private struct Counts
        {
            public int Completed, Cancelled, ChangedLoad, InitialCompleted, Lost, Samples, Peak;
            public int InsideCompleted;
            public long InsideFrames, InsideSlowFrames, InsideStoppedFrames;
            public long Inbound, Near, Slow, Stopped, HomeSlow, SlowFrames, CompletedFrames;

            public void Observe(int inbound, int near, int slow, int stopped, int homeSlow, uint elapsed)
            {
                Samples++;
                Inbound += inbound;
                Near += near;
                Slow += slow;
                Stopped += stopped;
                HomeSlow += homeSlow;
                SlowFrames += slow * (long)elapsed;
                Peak = Math.Max(Peak, slow);
            }
        }

        private sealed class Site
        {
            public Entity Building;
            public float2 Position;
            public string Prefab, Kind;
            public float Distance;
            public int Inbound, Near, Slow, Stopped, HomeSlow, Total;
            public Counts Stats;

            public void ClearCurrent() { Inbound = Near = Slow = Stopped = HomeSlow = 0; }
        }

        private struct Visit
        {
            public Site Site;
            public uint FirstNear;
            public uint Entered, SlowFrames, StoppedFrames;
            public bool Inside, Partial;
            public bool Initial, Near, Loaded;
        }

        private readonly List<Site> sites = new List<Site>();
        private readonly Dictionary<Entity, Site> byEntity = new Dictionary<Entity, Site>();
        private Dictionary<Entity, Visit> previous = new Dictionary<Entity, Visit>();
        private Dictionary<Entity, Visit> current = new Dictionary<Entity, Visit>();
        private Site focus;
        private EntityManager manager;
        private EntityQuery trucks;
        private uint start, last, from;
        private bool running, mode;
        private string path;
        private Counts all;
        private int total;

        public void Reset()
        {
            if (running && manager.IsQueryValid(trucks)) trucks.Dispose();
            running = false;
            sites.Clear();
            byEntity.Clear();
            previous.Clear();
            current.Clear();
            focus = null;
            all = default;
            total = 0;
        }

        private void Bind(EntityManager em, float2 reference)
        {
            var prefabs = em.World.GetExistingSystemManaged<PrefabSystem>();
            float best = float.MaxValue;
            using (var q = em.CreateEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<Transform>(),
                    ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Game.Buildings.CargoTransportStation>(),
                    ComponentType.ReadOnly<Game.Companies.StorageCompany>() },
                None = Skip
            }))
            using (var buildings = q.ToEntityArray(Allocator.Temp))
            {
                foreach (var b in buildings)
                {
                    var p = em.GetComponentData<PrefabRef>(b).m_Prefab;
                    var pos = em.GetComponentData<Transform>(b).m_Position.xz;
                    string prefab = prefabs?.GetPrefabName(p);
                    if (prefab == null) continue;
                    bool rail = prefab == "CargoTrainTerminal01" || prefab == "CargoTrainTerminal02";
                    if (!rail && prefab != "ContainerYard01" && prefab != "ContainerYard02" && prefab != "ContainerYard03") continue;
                    var s = new Site {
                        Building = b, Position = pos, Kind = rail ? "rail" : "warehouse",
                        Prefab = prefab.Replace(',', ' ').Replace('\r', ' ').Replace('\n', ' '),
                        Distance = math.distance(pos, reference)
                    };
                    sites.Add(s);
                    byEntity[b] = s;
                    if (s.Distance < best) { focus = s; best = s.Distance; }
                }
            }
            using (var q = em.CreateEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<Game.Companies.StorageCompany>(), ComponentType.ReadOnly<PropertyRenter>() },
                None = Skip
            }))
            using (var renters = q.ToEntityArray(Allocator.Temp))
            {
                foreach (var e in renters)
                    if (byEntity.TryGetValue(em.GetComponentData<PropertyRenter>(e).m_Property, out var site))
                        byEntity[e] = site;
            }
        }


        public void Sample(EntityManager em, uint frame, bool enabled, string folder,
            float targetX = 0f, float targetZ = 0f)
        {
            if (running && (frame < last || mode != enabled)) Reset();
            if (running && frame == last) return;
            if (!running)
            {
                manager = em;
                start = from = last = frame;
                mode = enabled;
                Bind(em, new float2(targetX, targetZ));
                string label = !enabled ? "off-" : Mod.Level == 1 ? "single-" : Mod.IgnoreInternalCollisions ? "pass-" : "coordinated-";
                path = Path.Combine(folder, "survey-" + label +
                    DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CI) + ".csv");
                File.WriteAllText(path, "enabled,start,from,to,samples,kind,id,prefab,x,z,distance,focus,completed,total,loadChanged,cancelled,lost,initialCompleted,completedNearFrames,avgInbound,avgNear500,avgSlow500,avgStopped500,peakSlow500,slowTruckFrames,avgHomeSlow500,gateIn,gateOut,totalIn,totalOut,insideCompleted,insideFrames,insideSlowFrames,insideStoppedFrames\n");
                trucks = em.CreateEntityQuery(new EntityQueryDesc {
                    All = new[] { ComponentType.ReadOnly<Truck>(), ComponentType.ReadOnly<CarCurrentLane>(),
                        ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<Moving>(),
                        ComponentType.ReadOnly<Target>(), ComponentType.ReadOnly<PathInformation>() },
                    None = Skip
                });
                running = true;
                Debug.Log($"[StorageYardTerminalFlow.measure] enabled={mode} start={start} sites={sites.Count} focus={Label(focus)} file={path}");
            }
            foreach (var s in sites) s.ClearCurrent();
            current.Clear();
            using (var cars = trucks.ToEntityArray(Allocator.Temp))
            using (var states = trucks.ToComponentDataArray<Truck>(Allocator.Temp))
            using (var positions = trucks.ToComponentDataArray<Transform>(Allocator.Temp))
            using (var moving = trucks.ToComponentDataArray<Moving>(Allocator.Temp))
            using (var targets = trucks.ToComponentDataArray<Target>(Allocator.Temp))
            using (var paths = trucks.ToComponentDataArray<PathInformation>(Allocator.Temp))
            {
                for (int i = 0; i < cars.Length; i++)
                {
                    var car = cars[i];
                    var state = states[i].m_State;
                    bool returning = (state & Flags.Returning) != 0;
                    bool loaded = (state & Flags.Loaded) != 0;
                    float2 pos = positions[i].m_Position.xz;
                    bool known = previous.TryGetValue(car, out Visit v);
                    if (known) previous.Remove(car);
                    if ((state & Exclude) != 0)
                    {
                        if (known) { v.Site.Stats.Cancelled++; all.Cancelled++; }
                        continue;
                    }
                    // DeliverCargo changes the cab to Returning in the same tick. A failed
                    // path also causes a return, but sets TransactionCancelled (excluded).
                    if (known && returning)
                    {
                        // The longest terminal's internal drive lanes extend 165m from its origin.
                        float radius = v.Site.Kind == "rail" ? 180f : 150f;
                        if (v.Near && math.distancesq(pos, v.Site.Position) < radius * radius)
                        {
                            Complete(ref v.Site.Stats, v, frame, loaded);
                            Complete(ref all, v, frame, loaded);
                            total++;
                            v.Site.Total++;
                        }
                        else { v.Site.Stats.Lost++; all.Lost++; }
                    }
                    // Returning trucks can retain the old path destination while waiting
                    // for a new route. Never use that stale destination for home journeys.
                    if (!byEntity.TryGetValue(targets[i].m_Target, out var s) &&
                        (returning || !byEntity.TryGetValue(paths[i].m_Destination, out s)))
                    {
                        if (known && !returning) { v.Site.Stats.Lost++; all.Lost++; }
                        continue;
                    }
                    bool near = math.distancesq(pos, s.Position) < 500f * 500f;
                    float speed2 = math.lengthsq(moving[i].m_Velocity);
                    if (returning)
                    {
                        if (near && speed2 < 4f) s.HomeSlow++;
                        continue;
                    }
                    if (known && v.Site != s) { v.Site.Stats.Lost++; all.Lost++; }
                    if (!known || v.Site != s)
                    {
                        v = new Visit { Site = s };
                    }
                    v.Loaded = loaded;
                    s.Inbound++;
                    if (near)
                    {
                        // Keep this interval separate from queueing on nearby streets.
                        // Count from the first sample on a lane owned by the destination
                        // to the transaction. Exclude visits already inside at start.
                        if (!v.Inside && math.distancesq(pos,s.Position)<200f*200f)
                        {
                            Entity lane = em.GetComponentData<CarCurrentLane>(car).m_Lane;
                            for (int j=0; j<5 && lane!=Entity.Null; ++j)
                            {
                                if (lane == s.Building)
                                {
                                    v.Inside=true;
                                    v.Entered=frame;
                                    v.Partial=frame==start;
                                    break;
                                }
                                if (!em.HasComponent<Owner>(lane)) break;
                                lane = em.GetComponentData<Owner>(lane).m_Owner;
                            }
                        }
                        if (v.Inside)
                        {
                            if (speed2 < 4f) v.SlowFrames += 16;
                            if (speed2 < 0.01f) v.StoppedFrames += 16;
                        }
                        if (!v.Near) { v.Near = true; v.FirstNear = frame; v.Initial = frame == start; }
                        s.Near++;
                        if (speed2 < 4f) s.Slow++;
                        if (speed2 < 0.01f) s.Stopped++;
                    }
                    current[car] = v;
                }
            }
            foreach (var pair in previous) { pair.Value.Site.Stats.Lost++; all.Lost++; }
            var swap = previous; previous = current; current = swap;
            int inbound = 0, nearCount = 0, slow = 0, stopped = 0, home = 0;
            foreach (var s in sites)
            {
                inbound += s.Inbound; nearCount += s.Near; slow += s.Slow; stopped += s.Stopped; home += s.HomeSlow;
                if (frame != start) s.Stats.Observe(s.Inbound, s.Near, s.Slow, s.Stopped, s.HomeSlow, frame - last);
            }
            if (frame == start)
                Debug.Log($"[StorageYardTerminalFlow.measure] initial inbound={inbound} near={nearCount} slow={slow} focusInbound={focus?.Inbound} focusSlow={focus?.Slow}");
            else all.Observe(inbound, nearCount, slow, stopped, home, frame - last);
            last = frame;
            if (frame - from >= Window) Report(frame);
        }

        private static void Complete(ref Counts stats, Visit v, uint frame, bool loaded)
        {
            stats.Completed++;
            if (v.Inside && !v.Partial)
            {
                stats.InsideCompleted++;
                stats.InsideFrames += frame - v.Entered;
                stats.InsideSlowFrames += v.SlowFrames;
                stats.InsideStoppedFrames += v.StoppedFrames;
            }
            if (loaded != v.Loaded) stats.ChangedLoad++;
            if (v.Initial) stats.InitialCompleted++;
            else stats.CompletedFrames += frame - v.FirstNear;
        }

        private static string Label(Site s) => s == null ? "none" :
            FormattableString.Invariant($"{s.Building.Index}/{s.Prefab}@{s.Position.x:F1},{s.Position.y:F1}");

        private void Row(StringBuilder buffer, uint frame, Site s, Counts c, int cumulative)
        {
            double n = Math.Max(1, c.Samples);
            buffer.AppendFormat(CI, "{0},{1},{2},{3},{4},", mode ? 1 : 0, start, from, frame, c.Samples);
            if (s == null) buffer.Append("all,0,all,0,0,0,0,");
            else buffer.AppendFormat(CI, "{0},{1},{2},{3:F2},{4:F2},{5:F2},{6},",
                s.Kind, s.Building.Index, s.Prefab, s.Position.x, s.Position.y, s.Distance, s == focus ? 1 : 0);
            buffer.AppendFormat(CI, "{0},{1},{2},{3},{4},{5},{6},{7:F4},{8:F4},{9:F4},{10:F4},{11},{12},{13:F4}",
                c.Completed, cumulative, c.ChangedLoad, c.Cancelled, c.Lost, c.InitialCompleted, c.CompletedFrames,
                c.Inbound/n, c.Near/n, c.Slow/n, c.Stopped/n, c.Peak, c.SlowFrames, c.HomeSlow/n);
            buffer.Append(",,,,");
            buffer.AppendFormat(CI, ",{0},{1},{2},{3}\n",c.InsideCompleted,c.InsideFrames,c.InsideSlowFrames,c.InsideStoppedFrames);
        }

        private void Report(uint frame)
        {
            var buffer = new StringBuilder();
            Row(buffer, frame, null, all, total);
            Site busy = null;
            foreach (var s in sites)
            {
                if (busy == null || s.Stats.Slow > busy.Stats.Slow) busy = s;
                Row(buffer, frame, s, s.Stats, s.Total);
            }
            File.AppendAllText(path, buffer.ToString());
            Debug.Log($"[StorageYardTerminalFlow.measure] enabled={mode} frames={from}..{frame} completed={all.Completed} total={total} focus={Label(focus)} focusCompleted={focus?.Stats.Completed} focusTotal={focus?.Total} focusAvgSlow={focus?.Stats.Slow/(double)all.Samples:F2} busiest={Label(busy)} busyAvgSlow={busy?.Stats.Slow/(double)all.Samples:F2}");
            foreach (var s in sites) s.Stats = default;
            all = default;
            from = frame;
        }
    }
}

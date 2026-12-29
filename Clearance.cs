using Colossal.Collections;
using Game.Common;
using Game.Objects;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using LaneObject = Game.Net.LaneObject;
using GeometryData = Game.Prefabs.ObjectGeometryData;
using PrefabRef = Game.Prefabs.PrefabRef;

namespace StorageYardTerminalFlow
{
    public sealed partial class Flow
    {
        private partial struct ArrivalJob
        {
            [ReadOnly] public NativeQuadTree<Entity, QuadTreeBoundsXZ> LaneTree, MovingTree;
            [ReadOnly] public BufferLookup<LaneObject> LaneObjects;
            [ReadOnly] public BufferLookup<LayoutElement> Layouts;
            [ReadOnly] public ComponentLookup<Vehicle> Vehicles;
            [ReadOnly] public ComponentLookup<GeometryData> Geometry;

            // Vehicles on a lane normally only appear in LaneObject. Vehicles
            // at a spawn may instead be indexed as free-moving objects.
            private struct Space : INativeQuadTreeIterator<Entity, QuadTreeBoundsXZ>
            {
                public BufferLookup<LaneObject> Objects;
                public ComponentLookup<Vehicle> Vehicles;
                public ComponentLookup<Transform> Positions;
                public ComponentLookup<PrefabRef> Prefabs;
                public ComponentLookup<GeometryData> Geometry;
                public FixedList128Bytes<Entity> Rig;
                public FixedList512Bytes<Footprint> Boxes;
                public float2 Min, Max;
                public bool Blocked, ScanLanes;

                private bool Box(Entity id, out Footprint box)
                {
                    box = default;
                    if (!Positions.TryGetComponent(id, out var pose) ||
                        !Prefabs.TryGetComponent(id, out var prefab) ||
                        !Geometry.TryGetComponent(prefab.m_Prefab, out var data)) return false;
                    return Footprint.TryCreate(pose.m_Position, pose.m_Rotation, data.m_Bounds.min, data.m_Bounds.max, out box);
                }

                public bool Include(Entity id)
                {
                    if (Boxes.Length >= Boxes.Capacity || Rig.Length >= Rig.Capacity || !Box(id, out var box)) return false;
                    Rig.Add(id);
                    Boxes.Add(box);
                    float2 reach = math.abs(box.Right) * box.Half.x + math.abs(box.Forward) * box.Half.z;
                    Min = math.min(Min, box.Centre.xz - reach);
                    Max = math.max(Max, box.Centre.xz + reach);
                    return true;
                }

                private void Check(Entity id)
                {
                    for (int k = 0; k < Rig.Length; k++) if (Rig[k] == id) return;
                    if (!Vehicles.HasComponent(id)) return;
                    if (!Box(id, out var other)) { Blocked = true; return; }
                    for (int k = 0; k < Boxes.Length; k++)
                        if (!Boxes[k].ClearOf(other)) { Blocked = true; return; }
                }

                public void Lane(Entity id)
                {
                    if (!Objects.HasBuffer(id)) return;
                    var vehicles = Objects[id];
                    for (int k = 0; k < vehicles.Length && !Blocked; k++) Check(vehicles[k].m_LaneObject);
                }

                public bool Intersect(QuadTreeBoundsXZ bounds) => !Blocked &&
                    math.all(bounds.m_Bounds.min.xz <= Max) && math.all(bounds.m_Bounds.max.xz >= Min);

                public void Iterate(QuadTreeBoundsXZ bounds, Entity item)
                {
                    if (!Intersect(bounds)) return;
                    if (ScanLanes) Lane(item);
                    else Check(item);
                }
            }

            private bool BuildRig(Entity car, out Space scan)
            {
                scan = new Space {
                    Objects = LaneObjects, Vehicles = Vehicles, Positions = Positions,
                    Prefabs = Prefabs, Geometry = Geometry, ScanLanes = true,
                    Min = new float2(float.MaxValue), Max = new float2(float.MinValue)
                };
                if (!scan.Include(car)) return false;
                if (Layouts.HasBuffer(car))
                {
                    var parts = Layouts[car];
                    for (int j = 0; j < parts.Length; j++)
                    {
                        Entity id = parts[j].m_Vehicle;
                        if (id != car && !scan.Include(id)) return false;
                    }
                }
                return true;
            }

            // Independently compare every part, even when one truck has just
            // changed lanes and isn't in the spatial index yet.
            public bool PairClear(Entity first, Entity second)
            {
                if (first == second || !BuildRig(first, out var a) || !BuildRig(second, out var b)) return false;
                for (int i = 0; i < a.Boxes.Length; ++i)
                    for (int j = 0; j < b.Boxes.Length; ++j)
                        if (!a.Boxes[i].ClearOf(b.Boxes[j])) return false;
                return true;
            }

            public bool SpaceAvailable(Entity car, Entity current)
            {
                if (!BuildRig(car, out var scan)) return false;
                // Query only after all route and speed tests pass. Include
                // adjacent lanes for articulated vehicles straddling a turn.
                scan.Lane(current);
                if (scan.Blocked) return false;
                scan.Min -= 16f;
                scan.Max += 16f;
                LaneTree.Iterate(ref scan);
                if (scan.Blocked) return false;
                scan.ScanLanes = false;
                MovingTree.Iterate(ref scan);
                return !scan.Blocked;
            }
        }
    }
}

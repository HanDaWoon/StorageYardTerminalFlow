// Offline stand-ins for ECS containers and spatial query results. The game
// components, enums, math and the production ArrivalJob source are unchanged.
using System;
using System.Collections.Generic;
using Game.Common;
using Unity.Entities;
using Unity.Mathematics;
using Colossal.Collections;

namespace StorageYardTerminalFlow
{
    internal interface IJobChunk {}
    internal struct ChunkEntityEnumerator
    {
        private int index, count;
        public ChunkEntityEnumerator(bool mask, Unity.Burst.Intrinsics.v128 bits, int n) { index = 0; count = n; }
        public bool NextEntityIndex(out int i) { i = index++; return i < count; }
    }
    internal struct ArchetypeChunk
    {
        public Entity[] Ids;
        public int Count => Ids.Length;
        public Entity[] GetNativeArray(EntityTypeHandle handle) => Ids;
        public T[] GetNativeArray<T>(ref ComponentTypeHandle<T> data) => data;
        public DynamicBuffer<T>[] GetBufferAccessor<T>(ref BufferTypeHandle<T> data) => data;
    }
    internal struct ComponentTypeHandle<T>
    {
        private T[] values;
        public static implicit operator T[](ComponentTypeHandle<T> x) => x.values;
        public static implicit operator ComponentTypeHandle<T>(T[] x) => new ComponentTypeHandle<T>{ values=x };
        public ref T this[int i] => ref values[i];
    }
    internal struct BufferTypeHandle<T>
    {
        public DynamicBuffer<T>[] Rows;
        public static implicit operator DynamicBuffer<T>[](BufferTypeHandle<T> x) => x.Rows;
    }
    internal class DynamicBuffer<T> : List<T>
    {
        public int Length => Count;
        public DynamicBuffer(params T[] data) : base(data) {}
    }
    internal class ComponentLookup<T> : Dictionary<Entity,T>
    {
        public bool HasComponent(Entity e) => ContainsKey(e);
        public bool TryGetComponent(Entity e, out T x) => TryGetValue(e,out x);
    }
    internal class BufferLookup<T> : Dictionary<Entity,DynamicBuffer<T>>
    {
        public bool HasBuffer(Entity e) => ContainsKey(e);
    }
    internal class NativeArray<T>
    {
        public T this[int i] { get => value; set => this.value=value; }
        private T value;
    }
    internal class NativeList<T> : List<T> {}
    internal struct FixedList128Bytes<T>
    {
        private List<T> list;
        public int Capacity => 15;
        public int Length => list?.Count ?? 0;
        public void Add(T t) { (list ??= new List<T>()).Add(t); }
        public T this[int i] => list[i];
    }
    internal struct FixedList512Bytes<T>
    {
        private List<T> list;
        public int Capacity => 12;
        public int Length => list?.Count ?? 0;
        public void Add(T t) { (list ??= new List<T>()).Add(t); }
        public T this[int i] => list[i];
    }
    internal class NativeQuadTree<T,U> : List<Entity>
    {
        public void Iterate<V>(ref V iterator) where V:struct, INativeQuadTreeIterator<Entity,QuadTreeBoundsXZ>
        {
            var bounds = new QuadTreeBoundsXZ();
            bounds.m_Bounds.min = new float3(-10000f);
            bounds.m_Bounds.max = new float3(10000f);
            foreach (var id in this) if (iterator.Intersect(bounds)) iterator.Iterate(bounds,id);
        }
    }
}

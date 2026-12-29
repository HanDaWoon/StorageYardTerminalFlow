using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;

// Prevent the production error logger from calling an uninitialized Unity host
// when the rollback test deliberately injects a structural change failure.
namespace UnityEngine
{
    internal static class Debug
    {
        public static void Log(object value) {}
        public static void LogError(object value) { LastError = value.ToString(); }
        public static string LastError;
    }
}

namespace StorageYardTerminalFlow
{
    internal static class Mod
    {
        public static bool Diagnostics => false;
        public static int Profile { get; set; } = 1;
    }

    // Query arrays are copies and must expire before a shared component move.
    internal sealed class MemoryWorld
    {
        internal sealed class View<T> : List<T>, IDisposable
        {
            private readonly MemoryWorld owner;
            public int Length => Count;
            internal View(MemoryWorld w) { owner = w; ++w.views; }
            public void Dispose() { --owner.views; }
        }
        private readonly Dictionary<Entity,Dictionary<Type,object>> components = new();
        private int views;
        public int Moves, FailAt;
        public bool Exists(Entity id) => components.ContainsKey(id);
        public bool HasComponent<T>(Entity id) => Exists(id) && components[id].ContainsKey(typeof(T));
        public bool HasBuffer<T>(Entity id) => HasComponent<DynamicBuffer<T>>(id);
        public T GetComponentData<T>(Entity id) => (T)components[id][typeof(T)];
        public T GetSharedComponent<T>(Entity id) => GetComponentData<T>(id);
        public DynamicBuffer<T> GetBuffer<T>(Entity id, bool readOnly) => GetComponentData<DynamicBuffer<T>>(id);
        public void SetComponentData<T>(Entity id, T value)
        {
            if (!Exists(id)) components.Add(id,new());
            components[id][typeof(T)] = value;
        }
        public void SetSharedComponent<T>(Entity id, T value)
        {
            if (views != 0) throw new InvalidOperationException("A query view survived a shared group change");
            if (++Moves == FailAt) throw new InvalidOperationException("Injected group change fault");
            if (!HasComponent<T>(id)) throw new InvalidOperationException("Missing shared component");
            SetComponentData(id,value);
        }
        public void Delete(Entity id) => components.Remove(id);
        public void ResetFilter() {}
        public View<Entity> ToEntityArray(Allocator allocator)
        {
            var view = new View<Entity>(this);
            view.AddRange(components.Keys);
            return view;
        }
        public View<T> ToComponentDataArray<T>(Allocator allocator)
        {
            var view = new View<T>(this);
            foreach (var id in components.Keys) view.Add(GetComponentData<T>(id));
            return view;
        }
    }

    public sealed partial class Flow
    {
        private Entity terminal, transfer;
        private readonly MemoryWorld EntityManager = new();
        private MemoryWorld trucks => EntityManager;
        private void CompleteDependency() {}
    }

    public sealed partial class YieldControl
    {
        private sealed class NativeArray<T>
        {
            private readonly T[] data;
            public int Length => data.Length;
            public NativeArray(int count) { data = new T[count]; }
            public ref T this[int i] => ref data[i];
        }
        private sealed class NativeParallelMultiHashMap<TKey,TValue>
        {
            private readonly Dictionary<TKey,List<TValue>> entries = new();
            public void Clear() => entries.Clear();
            public void Add(TKey key, TValue value)
            {
                if (!entries.ContainsKey(key)) entries[key] = new();
                entries[key].Add(value);
            }
            public bool TryGetFirstValue(TKey key, out TValue value, out List<TValue>.Enumerator iterator)
            {
                iterator = entries.TryGetValue(key,out var list) ? list.GetEnumerator() : default;
                if (list != null) return TryGetNextValue(out value,ref iterator);
                value = default;
                return false;
            }
            public bool TryGetNextValue(out TValue value, ref List<TValue>.Enumerator iterator)
            {
                bool more = iterator.MoveNext();
                value = more ? iterator.Current : default;
                return more;
            }
        }
    }
}

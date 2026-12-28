using System.Collections;
using System.Collections.Generic;

namespace Terraform.Core
{
    /// <summary>
    /// One value for each place on a wide grid of which only patches are ever used, kept in small pages. A
    /// dictionary holding millions of places stops everything for a moment whenever it has to grow, and takes
    /// several times the memory; this never copies what it already has.
    /// </summary>
    public sealed class PagedGrid<T> where T : struct
    {
        const int Shift = 4, Side = 1 << Shift, Mask = Side - 1;

        readonly int _width, _across;
        readonly T _empty;
        readonly T[][] _pages;

        /// <param name="empty">What a place nobody has written reads as.</param>
        public PagedGrid(int width, int depth, T empty)
        {
            _width = width;
            _across = (width + Mask) >> Shift;
            _empty = empty;
            _pages = new T[_across * ((depth + Mask) >> Shift)][];
        }

        public T this[int index]
        {
            get
            {
                int x = index % _width, z = index / _width;
                T[] page = _pages[(z >> Shift) * _across + (x >> Shift)];
                return page == null ? _empty : page[(z & Mask) << Shift | (x & Mask)];
            }
            set
            {
                int x = index % _width, z = index / _width, p = (z >> Shift) * _across + (x >> Shift);
                T[] page = _pages[p];
                if (page == null)
                {
                    page = _pages[p] = new T[Side * Side];
                    for (int i = 0; i < page.Length; i++) page[i] = _empty;
                }
                page[(z & Mask) << Shift | (x & Mask)] = value;
            }
        }

        /// <summary>Every place in a page that has been written to, used or not: whoever asks can tell an empty one.</summary>
        public IEnumerable<KeyValuePair<int, T>> Pages
        {
            get
            {
                for (int p = 0; p < _pages.Length; p++)
                {
                    T[] page = _pages[p];
                    if (page == null) continue;
                    for (int i = 0; i < page.Length; i++)
                    {
                        int x = (p % _across << Shift) + (i & Mask);
                        if (x < _width) yield return new KeyValuePair<int, T>(((p / _across << Shift) + (i >> Shift)) * _width + x, page[i]);
                    }
                }
            }
        }
    }

    /// <summary>A dictionary for millions of entries, in many small ones, so that growing is never felt.</summary>
    public sealed class ShardedMap<T> : IEnumerable<KeyValuePair<long, T>>
    {
        const int Shards = 4096;
        readonly Dictionary<long, T>[] _shards = new Dictionary<long, T>[Shards];

        public int Count { get; private set; }

        static int Shard(long key)
        {
            ulong h = (ulong)key * 0x9E3779B97F4A7C15UL;
            return (int)(h >> 52);
        }

        public bool TryGetValue(long key, out T value)
        {
            Dictionary<long, T> s = _shards[Shard(key)];
            if (s != null) return s.TryGetValue(key, out value);
            value = default(T);
            return false;
        }

        public bool ContainsKey(long key)
        {
            Dictionary<long, T> s = _shards[Shard(key)];
            return s != null && s.ContainsKey(key);
        }

        public T this[long key]
        {
            get { return _shards[Shard(key)][key]; }
            set
            {
                int i = Shard(key);
                Dictionary<long, T> s = _shards[i] ?? (_shards[i] = new Dictionary<long, T>());
                int before = s.Count;
                s[key] = value;
                Count += s.Count - before;
            }
        }

        public bool Remove(long key)
        {
            Dictionary<long, T> s = _shards[Shard(key)];
            if (s == null || !s.Remove(key)) return false;
            Count--;
            return true;
        }

        public IEnumerator<KeyValuePair<long, T>> GetEnumerator()
        {
            foreach (Dictionary<long, T> s in _shards)
                if (s != null) foreach (KeyValuePair<long, T> e in s) yield return e;
        }

        IEnumerator IEnumerable.GetEnumerator() { return GetEnumerator(); }
    }
}

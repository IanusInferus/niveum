using System;
using System.Collections;
using System.Collections.Generic;

namespace Krustallos
{
    /// <summary>
    /// An immutable dictionary that records net changes relative to its original values.
    /// To replay: start with the original dictionary, clear it if Cleared is true,
    /// then apply Changes. The result equals Values, which already contains the final state.
    /// Values and Changes enumerate in key-comparer order, not mutation order.
    /// </summary>
    public sealed class TrackingImmutableSortedDictionary<TKey, TValue> : IImmutableSortedDictionary<TKey, TValue>
    {
        private readonly ImmutableSortedDictionary<TKey, TValue> Original;
        /// <summary>The final dictionary after all tracked changes.</summary>
        public ImmutableSortedDictionary<TKey, TValue> Values { get; private set; }
        /// <summary>Net per-key changes: Some(value) means put; None means remove.</summary>
        public ImmutableSortedDictionary<TKey, Optional<TValue>> Changes { get; private set; }
        /// <summary>Whether replay must clear the original dictionary before applying Changes.</summary>
        public bool Cleared { get; private set; }

        public TrackingImmutableSortedDictionary(ImmutableSortedDictionary<TKey, TValue> Values)
        {
            if (Values == null)
            {
                throw new ArgumentNullException("Values");
            }
            Original = Values;
            this.Values = Values;
            Changes = new ImmutableSortedDictionary<TKey, Optional<TValue>>(Values.Compare);
        }

        private TrackingImmutableSortedDictionary(ImmutableSortedDictionary<TKey, TValue> Original, ImmutableSortedDictionary<TKey, TValue> Values, ImmutableSortedDictionary<TKey, Optional<TValue>> Changes, bool Cleared)
        {
            this.Original = Original;
            this.Values = Values;
            this.Changes = Changes;
            this.Cleared = Cleared;
        }

        public TrackingImmutableSortedDictionary<TKey, TValue> Add(TKey Key, TValue Value)
        {
            var NewValues = Values.Add(Key, Value);
            ImmutableSortedDictionary<TKey, Optional<TValue>> NewChanges;
            if (!Cleared && Original.ContainsKey(Key) && EqualityComparer<TValue>.Default.Equals(Original.TryGetValue(Key).ValueOrDefault(default(TValue)), Value))
            {
                NewChanges = Changes.RemoveIfExist(Key);
            }
            else
            {
                NewChanges = Changes.AddOrSetItem(Key, Optional<TValue>.CreateSome(Value));
            }
            return new TrackingImmutableSortedDictionary<TKey, TValue>(Original, NewValues, NewChanges, Cleared);
        }
        public TrackingImmutableSortedDictionary<TKey, TValue> Remove(TKey Key)
        {
            var NewValues = Values.Remove(Key);
            ImmutableSortedDictionary<TKey, Optional<TValue>> NewChanges;
            if (!Cleared && Original.ContainsKey(Key))
            {
                NewChanges = Changes.AddOrSetItem(Key, Optional<TValue>.Empty);
            }
            else
            {
                NewChanges = Changes.RemoveIfExist(Key);
            }
            return new TrackingImmutableSortedDictionary<TKey, TValue>(Original, NewValues, NewChanges, Cleared);
        }
        public TrackingImmutableSortedDictionary<TKey, TValue> SetItem(TKey Key, TValue Value)
        {
            var NewValues = Values.SetItem(Key, Value);
            ImmutableSortedDictionary<TKey, Optional<TValue>> NewChanges;
            if (!Cleared && Original.ContainsKey(Key) && EqualityComparer<TValue>.Default.Equals(Original.TryGetValue(Key).ValueOrDefault(default(TValue)), Value))
            {
                NewChanges = Changes.RemoveIfExist(Key);
            }
            else
            {
                NewChanges = Changes.AddOrSetItem(Key, Optional<TValue>.CreateSome(Value));
            }
            return new TrackingImmutableSortedDictionary<TKey, TValue>(Original, NewValues, NewChanges, Cleared);
        }
        public TrackingImmutableSortedDictionary<TKey, TValue> AddIfNotExist(TKey Key, TValue Value)
        {
            return ContainsKey(Key) ? this : Add(Key, Value);
        }
        public TrackingImmutableSortedDictionary<TKey, TValue> AddOrSetItem(TKey Key, TValue Value)
        {
            return ContainsKey(Key) ? SetItem(Key, Value) : Add(Key, Value);
        }
        public TrackingImmutableSortedDictionary<TKey, TValue> SetItemIfExist(TKey Key, TValue Value)
        {
            return ContainsKey(Key) ? SetItem(Key, Value) : this;
        }
        public TrackingImmutableSortedDictionary<TKey, TValue> RemoveIfExist(TKey Key)
        {
            return ContainsKey(Key) ? Remove(Key) : this;
        }
        public TrackingImmutableSortedDictionary<TKey, TValue> RemoveRange(IEnumerable<TKey> Range)
        {
            var Dictionary = this;
            foreach (var Key in Range)
            {
                Dictionary = Dictionary.Remove(Key);
            }
            return Dictionary;
        }
        public TrackingImmutableSortedDictionary<TKey, TValue> RemoveAll()
        {
            if (Values.Count == 0 && Changes.Count == 0)
            {
                return this;
            }
            return new TrackingImmutableSortedDictionary<TKey, TValue>(Original, Values.RemoveAll(), Changes.RemoveAll(), Original.Count != 0);
        }

        public int Count
        {
            get
            {
                return Values.Count;
            }
        }
        public int Height
        {
            get
            {
                return Values.Height;
            }
        }
        public Func<TKey, TKey, int> Compare
        {
            get
            {
                return Values.Compare;
            }
        }
        public bool ContainsKey(TKey Key)
        {
            return Values.ContainsKey(Key);
        }
        public Optional<TValue> TryGetValue(TKey Key)
        {
            return Values.TryGetValue(Key);
        }
        public Optional<TValue> TryGetValueByIndex(int Index)
        {
            return Values.TryGetValueByIndex(Index);
        }
        public Optional<KeyValuePair<TKey, TValue>> TryGetPairByIndex(int Index)
        {
            return Values.TryGetPairByIndex(Index);
        }
        public Optional<KeyValuePair<TKey, TValue>> TryGetMinPair()
        {
            return Values.TryGetMinPair();
        }
        public Optional<KeyValuePair<TKey, TValue>> TryGetMaxPair()
        {
            return Values.TryGetMaxPair();
        }
        public Optional<TValue> TryGetMin()
        {
            return Values.TryGetMin();
        }
        public Optional<TValue> TryGetMax()
        {
            return Values.TryGetMax();
        }
        public int GetIndexStartWithKey(TKey Key)
        {
            return Values.GetIndexStartWithKey(Key);
        }
        public int GetIndexEndWithKey(TKey Key)
        {
            return Values.GetIndexEndWithKey(Key);
        }
        public TValue GetOrCreate(TKey Key, Func<TValue> ValueFactory)
        {
            return Values.GetOrCreate(Key, ValueFactory);
        }
        public IEnumerable<KeyValuePair<TKey, TValue>> Range(Optional<TKey> Lower, Optional<TKey> Upper)
        {
            return Values.Range(Lower, Upper);
        }
        public IEnumerable<KeyValuePair<TKey, TValue>> Range(Optional<TKey> Lower, Optional<TKey> Upper, int Skip, int Take)
        {
            return Values.Range(Lower, Upper, Skip, Take);
        }
        public IEnumerable<KeyValuePair<TKey, TValue>> RangeByIndex(Optional<int> Lower, Optional<int> Upper)
        {
            return Values.RangeByIndex(Lower, Upper);
        }
        public int RangeCount(Optional<TKey> Lower, Optional<TKey> Upper)
        {
            return Values.RangeCount(Lower, Upper);
        }
        public IEnumerable<KeyValuePair<TKey, TValue>> RangeReversed(Optional<TKey> Lower, Optional<TKey> Upper)
        {
            return Values.RangeReversed(Lower, Upper);
        }
        public IEnumerable<KeyValuePair<TKey, TValue>> RangeByIndexReversed(Optional<int> Lower, Optional<int> Upper)
        {
            return Values.RangeByIndexReversed(Lower, Upper);
        }
        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator()
        {
            return Values.GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        IImmutableSortedDictionary<TKey, TValue> IImmutableSortedDictionary<TKey, TValue>.Add(TKey Key, TValue Value)
        {
            return Add(Key, Value);
        }
        IImmutableSortedDictionary<TKey, TValue> IImmutableSortedDictionary<TKey, TValue>.Remove(TKey Key)
        {
            return Remove(Key);
        }
        IImmutableSortedDictionary<TKey, TValue> IImmutableSortedDictionary<TKey, TValue>.SetItem(TKey Key, TValue Value)
        {
            return SetItem(Key, Value);
        }
        IImmutableSortedDictionary<TKey, TValue> IImmutableSortedDictionary<TKey, TValue>.AddIfNotExist(TKey Key, TValue Value)
        {
            return AddIfNotExist(Key, Value);
        }
        IImmutableSortedDictionary<TKey, TValue> IImmutableSortedDictionary<TKey, TValue>.AddOrSetItem(TKey Key, TValue Value)
        {
            return AddOrSetItem(Key, Value);
        }
        IImmutableSortedDictionary<TKey, TValue> IImmutableSortedDictionary<TKey, TValue>.SetItemIfExist(TKey Key, TValue Value)
        {
            return SetItemIfExist(Key, Value);
        }
        IImmutableSortedDictionary<TKey, TValue> IImmutableSortedDictionary<TKey, TValue>.RemoveIfExist(TKey Key)
        {
            return RemoveIfExist(Key);
        }
        IImmutableSortedDictionary<TKey, TValue> IImmutableSortedDictionary<TKey, TValue>.RemoveRange(IEnumerable<TKey> Range)
        {
            return RemoveRange(Range);
        }
        IImmutableSortedDictionary<TKey, TValue> IImmutableSortedDictionary<TKey, TValue>.RemoveAll()
        {
            return RemoveAll();
        }
    }
}

using System;
using System.Collections.Generic;

namespace Krustallos
{
    public interface IImmutableSortedDictionary<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue>>
    {
        int Count { get; }
        int Height { get; }
        Func<TKey, TKey, int> Compare { get; }
        bool ContainsKey(TKey Key);
        Optional<TValue> TryGetValue(TKey Key);
        Optional<TValue> TryGetValueByIndex(int Index);
        Optional<KeyValuePair<TKey, TValue>> TryGetPairByIndex(int Index);
        Optional<KeyValuePair<TKey, TValue>> TryGetMinPair();
        Optional<KeyValuePair<TKey, TValue>> TryGetMaxPair();
        Optional<TValue> TryGetMin();
        Optional<TValue> TryGetMax();
        int GetIndexStartWithKey(TKey Key);
        int GetIndexEndWithKey(TKey Key);
        IEnumerable<KeyValuePair<TKey, TValue>> Range(Optional<TKey> Lower, Optional<TKey> Upper);
        IEnumerable<KeyValuePair<TKey, TValue>> Range(Optional<TKey> Lower, Optional<TKey> Upper, int Skip, int Take);
        IEnumerable<KeyValuePair<TKey, TValue>> RangeByIndex(Optional<int> LowerIndex, Optional<int> UpperIndex);
        int RangeCount(Optional<TKey> Lower, Optional<TKey> Upper);
        IEnumerable<KeyValuePair<TKey, TValue>> RangeReversed(Optional<TKey> Lower, Optional<TKey> Upper);
        IEnumerable<KeyValuePair<TKey, TValue>> RangeByIndexReversed(Optional<int> LowerIndex, Optional<int> UpperIndex);
        IImmutableSortedDictionary<TKey, TValue> Add(TKey Key, TValue Value);
        IImmutableSortedDictionary<TKey, TValue> Remove(TKey Key);
        IImmutableSortedDictionary<TKey, TValue> SetItem(TKey Key, TValue Value);
        IImmutableSortedDictionary<TKey, TValue> AddIfNotExist(TKey Key, TValue Value);
        IImmutableSortedDictionary<TKey, TValue> AddOrSetItem(TKey Key, TValue Value);
        IImmutableSortedDictionary<TKey, TValue> SetItemIfExist(TKey Key, TValue Value);
        TValue GetOrCreate(TKey Key, Func<TValue> ValueFactory);
        IImmutableSortedDictionary<TKey, TValue> RemoveIfExist(TKey Key);
        IImmutableSortedDictionary<TKey, TValue> RemoveRange(IEnumerable<TKey> Range);
        IImmutableSortedDictionary<TKey, TValue> RemoveAll();
    }
}

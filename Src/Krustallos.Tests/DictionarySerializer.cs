using System;
using Krustallos;

public sealed class DictionarySerializer<TKey, TValue>
{
    private readonly Func<TValue, byte[]> Write;
    private readonly Func<byte[], TValue> Read;
    private readonly Func<TValue, TKey> Key;
    private readonly Func<TKey, byte[]> WriteKey;
    private readonly Func<byte[], TKey> ReadKey;
    private readonly Action<TValue> Observe;

    public DictionarySerializer(Func<TValue, byte[]> Write, Func<byte[], TValue> Read, Func<TValue, TKey> Key, Func<TKey, byte[]> WriteKey, Func<byte[], TKey> ReadKey, Action<TValue> Observe = null)
    {
        this.Write = Write;
        this.Read = Read;
        this.Key = Key;
        this.WriteKey = WriteKey;
        this.ReadKey = ReadKey;
        this.Observe = Observe;
    }

    public IImmutableSortedDictionary<TKey, TValue> BeginTracking(IImmutableSortedDictionary<TKey, TValue> Value)
    {
        var Tracking = Value as TrackingImmutableSortedDictionary<TKey, TValue>;
        var Values = Tracking == null ? (ImmutableSortedDictionary<TKey, TValue>)Value : Tracking.Values;
        return new TrackingImmutableSortedDictionary<TKey, TValue>(Values);
    }

    public IImmutableSortedDictionary<TKey, TValue> EndTracking(IImmutableSortedDictionary<TKey, TValue> Value)
    {
        var Tracking = Value as TrackingImmutableSortedDictionary<TKey, TValue>;
        return Tracking == null ? Value : Tracking.Values;
    }

    public byte[] Encode(IImmutableSortedDictionary<TKey, TValue> Value)
    {
        return ChangeSerializer.Serialize(Value, Write, WriteKey);
    }

    public IImmutableSortedDictionary<TKey, TValue> Decode(IImmutableSortedDictionary<TKey, TValue> Current, byte[] Payload)
    {
        return ChangeSerializer.Deserialize(Current, Payload, Read, ReadKey, Key, Observe);
    }
}

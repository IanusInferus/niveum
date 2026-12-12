using System;
using Firefly.Streaming;
using InvalidDataException = System.IO.InvalidDataException;

namespace Krustallos
{
    // Puts carry complete records; deletes carry only the typed index key.
    public static class ChangeSerializer
    {
        public static Byte[] Serialize<TKey, TValue>(IImmutableSortedDictionary<TKey, TValue> Value, Func<TValue, Byte[]> Serialize, Func<TKey, Byte[]> SerializeKey)
        {
            using (var Stream = Streams.CreateMemoryStream())
            {
                var Tracking = Value as TrackingImmutableSortedDictionary<TKey, TValue>;
                if (Tracking == null)
                {
                    // A transformer can replace the tracking wrapper with a fresh ordinary dictionary.
                    // Values passed directly to this serializer may also have no tracking journal.
                    // Such values have no journal: serialize a full replacement (clear, then all puts)
                    // rather than compare them with an older root.
                    Stream.WriteByte(2);
                    foreach (var Pair in Value)
                    {
                        Stream.WriteByte(0);
                        var Bytes = Serialize(Pair.Value);
                        BinaryLogFormat.WriteCountedBytes(Stream, Bytes);
                    }
                }
                else
                {
                    if (Tracking.Cleared)
                    {
                        Stream.WriteByte(2);
                    }
                    foreach (var Pair in Tracking.Changes)
                    {
                        var k = Pair.Key;
                        var v = Pair.Value;
                        Stream.WriteByte((Byte)(v.OnSome ? 0 : 1));
                        var Bytes = v.OnSome ? Serialize(v.Value) : SerializeKey(k);
                        BinaryLogFormat.WriteCountedBytes(Stream, Bytes);
                    }
                }
                Stream.Position = 0;
                return Stream.Read(checked((int)Stream.Length));
            }
        }

        public static IImmutableSortedDictionary<TKey, TValue> Deserialize<TKey, TValue>(IImmutableSortedDictionary<TKey, TValue> Current, Byte[] Payload, Func<Byte[], TValue> Deserialize, Func<Byte[], TKey> DeserializeKey, Func<TValue, TKey> Key, Action<TValue> Observe = null)
        {
            using (var Stream = new ByteArrayStream(Payload))
            {
                while (Stream.Position < Stream.Length)
                {
                    var Op = Stream.ReadByte();
                    if (Op > 2)
                    {
                        throw new InvalidDataException("UnknownRecordOperation");
                    }
                    if (Op == 2)
                    {
                        Current = Current.RemoveAll();
                        continue;
                    }
                    var Bytes = BinaryLogFormat.ReadCountedBytes(Stream);
                    if (Op == 0)
                    {
                        var Value = Deserialize(Bytes);
                        Current = Current.AddOrSetItem(Key(Value), Value);
                        if (Observe != null)
                        {
                            Observe(Value);
                        }
                    }
                    else
                    {
                        Current = Current.Remove(DeserializeKey(Bytes));
                    }
                }
                return Current;
            }
        }
    }
}

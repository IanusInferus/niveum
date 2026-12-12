using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using Database.Database;
using Database.Krustallos;
using Firefly.Streaming;
using Krustallos;

public static partial class Program
{
    private static byte[] LegacySnapshot()
    {
        return File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LegacyMail.kd"));
    }

    private static void GeneratedSchemaHashMatchesSnapshotHeader()
    {
        Assert(KrustallosDataAccess.Hash == BitConverter.ToUInt64(LegacySnapshot(), 8), "Public schema hash differs from the snapshot identifier");
    }

    private static void LegacySnapshotLoadsAndRewritesWithFF()
    {
        var legacy = LegacySnapshot();
        var instance = new Instance(null, null);
        var data = new KrustallosData(16);
        byte[] schema;
        using (var input = new ByteArrayStream(legacy))
        using (var da = new KrustallosDataAccess(instance, data, IsolationLevel.Snapshot, new NoopLock()))
        {
            schema = da.Load(input);
            Assert(input.Position == input.Length, "Snapshot was not fully read");
            Assert(da.FromMailSelectOneById(7).FromId == -123 && da.FromMailSelectOneById(7).Title == "Mail \u8a66\u9a13 \U0001F600", "Legacy signed or Unicode fields were lost");
            Assert(da.FromMailSelectOneById(7).Content == "Line 1\nLine 2\0end", "Legacy string contents were changed");
            Assert(da.FromMailOwnerSelectOneByIdAndOwnerId(7, 3).IsNew && !da.FromMailOwnerSelectOneByIdAndOwnerId(7, 4).IsNew, "Legacy Boolean fields were lost");
            var users = da.FromUserProfileSelectAllOrderById();
            Assert(users.Count == 2 && users[0].EmailAddress.OnSome && users[0].EmailAddress.Value == "" && users[1].EmailAddress.OnNone && users[0].Gender == Gender.Female, "Legacy optional or enum fields were lost");
            Assert(da.FromUserProfileSelectOptionalByName("\u8a66\u9a13").Value.Id == 1, "Secondary indexes were not restored");
            Assert(da.FromMailAttachmentSelectManyById(7).First().Content.SequenceEqual(new byte[]
{
    0,
    1,
    127,
    128,
    255
}), "Legacy binary content was changed");
        }
        using (var output = Streams.CreateMemoryStream())
        using (var da = new KrustallosDataAccess(instance, data, IsolationLevel.Snapshot, new NoopLock()))
        {
            var hashes = da.Save(output, schema);
            output.Position = 24 + schema.LongLength;
            var dataLength = output.ReadInt64();
            var dataHash = BinaryLogFormat.Fnv1a64(output, dataLength);
            Assert(hashes.Item1 == KrustallosDataAccess.Hash && hashes.Item2 == dataHash, "Writing snapshot hash differs from final data bytes");
            output.Position = 0;
            var rewritten = output.Read(checked((int)output.Length));
            // This fixed legacy fixture contains one true Boolean, at byte 299.
            var expected = (byte[])legacy.Clone();
            Assert(expected[299] == 0x01, "Legacy Boolean fixture changed");
            expected[299] = 0xFF;
            Assert(rewritten.SequenceEqual(expected), "Snapshot bytes changed beyond the Boolean true encoding");
        }
        using (var da = new KrustallosDataAccess(instance, data, IsolationLevel.Snapshot, new NoopLock()))
        {
            var next = User("next");
            da.FromUserProfileInsertOne(next);
            Assert(next.Id == 3, "Legacy identity sequence did not advance");
        }
    }

    // Use the existing migration serializer as an independent reader of new snapshots.
    private static string[] MigrationRows(byte[] Snapshot)
    {
        using (var stream = new ByteArrayStream(Snapshot))
        {
            stream.Position = 16;
            var schemaLength = stream.ReadInt64();
            var schemaEnd = stream.Position + schemaLength;
            var schema = Niveum.ObjectSchema.BinarySerializerWithString.Create().Read<Niveum.RelationSchema.Schema>(stream);
            Assert(stream.Position == schemaEnd, "Legacy schema reader did not consume the preserved bytes");
            var length = stream.ReadInt64();
            var end = stream.Position + length;
            var serializer = new Niveum.RelationValue.RelationValueSerializer(schema);
            var value = serializer.Read(stream);
            Assert(stream.Position == end, "Migration tool reader did not consume new snapshot data");
            var entities = schema.Types.Where(Type => Type.OnEntity).Select(Type => Type.Entity).ToArray();
            var rows = new List<string>();
            for (var index = 0; index < entities.Length; index += 1)
            {
                rows.Add(entities[index].Name + ":count:" + value.Tables[index].Rows.Count);
                var write = serializer.GetRowWriter(entities[index]);
                foreach (var row in value.Tables[index].Rows)
                {
                    using (var output = Streams.CreateMemoryStream())
                    {
                        write(output, row);
                        output.Position = 0;
                        rows.Add(entities[index].Name + ":" + Convert.ToBase64String(output.Read(checked((int)output.Length))));
                    }
                }
            }
            return rows.OrderBy(Row => Row, StringComparer.Ordinal).ToArray();
        }
    }

    private static void MigrationToolSnapshotRemainsReadable()
    {
        var legacy = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "GeneratedMail.kd"));
        var instance = new Instance(null, null);
        var data = new KrustallosData(16);
        byte[] schema;
        using (var input = new ByteArrayStream(legacy))
        using (var da = new KrustallosDataAccess(instance, data, IsolationLevel.Snapshot, new NoopLock()))
        {
            schema = da.Load(input);
        }
        using (var output = Streams.CreateMemoryStream())
        using (var da = new KrustallosDataAccess(instance, data, IsolationLevel.Snapshot, new NoopLock()))
        {
            var hashes = da.Save(output, schema);
            output.Position = 24 + schema.LongLength;
            var dataLength = output.ReadInt64();
            var dataHash = BinaryLogFormat.Fnv1a64(output, dataLength);
            Assert(hashes.Item1 == KrustallosDataAccess.Hash && hashes.Item2 == dataHash, "Writing snapshot hash differs from final data bytes");
            output.Position = 0;
            var rewritten = output.Read(checked((int)output.Length));
            Assert(MigrationRows(rewritten).SequenceEqual(MigrationRows(legacy)), "Migration tools see different snapshot records after rewriting");
        }
    }

    private static void TranslatorPreservesLegacyPrimitiveEncodings()
    {
        Assert(Database.Database.KrustallosBinary.BinaryTranslator.BooleanToBytes(true).SequenceEqual(new byte[]
{
    255
}), "Snapshot Boolean true encoding changed");
        Assert(Database.Database.KrustallosBinary.BinaryTranslator.BooleanToBytes(false).SequenceEqual(new byte[]
{
    0
}), "Snapshot Boolean false encoding changed");
        Assert(Database.Database.KrustallosBinary.BinaryTranslator.BooleanFromBytes(new byte[]
{
    255
}), "Previously generated binlog Boolean true was rejected");
        Assert(Database.Database.KrustallosBinary.BinaryTranslator.BooleanFromBytes(new byte[]
{
    1
}), "Legacy snapshot Boolean true was rejected");
        foreach (var value in new int[]
{
    int.MinValue,
    -1,
    0,
    int.MaxValue
})
        {
            Assert(Database.Database.KrustallosBinary.BinaryTranslator.IntToBytes(value).SequenceEqual(BitConverter.GetBytes(value)), "Legacy Int encoding changed");
        }
        foreach (var value in new long[]
{
    long.MinValue,
    -1,
    0,
    long.MaxValue
})
        {
            Assert(Database.Database.KrustallosBinary.BinaryTranslator.Int64ToBytes(value).SequenceEqual(BitConverter.GetBytes(value)), "Legacy Int64 encoding changed");
        }
        foreach (var bits in new long[]
{
    0,
    long.MinValue,
    0x7FF0000000000000L,
    0x7FF8000000000001L,
    0x3FF0000000000000L
})
        {
            var value = BitConverter.Int64BitsToDouble(bits);
            Assert(Database.Database.KrustallosBinary.BinaryTranslator.RealToBytes(value).SequenceEqual(BitConverter.GetBytes(value)), "Legacy Real encoding changed");
        }
    }

    private static void SnapshotSchemaBytesAreOpaque()
    {
        var schema = new byte[]
{
    255,
    0,
    128,
    1,
    2
};
        using (var stream = Streams.CreateMemoryStream())
        using (var da = new KrustallosDataAccess(new Instance(null, null), new KrustallosData(16), IsolationLevel.Snapshot, new NoopLock()))
        {
            da.Save(stream, schema);
            stream.Position = 16;
            Assert(stream.ReadInt64() == schema.Length && stream.Read(schema.Length).SequenceEqual(schema), "Snapshot did not write SchemaLength and exact bytes");
            stream.Position = 0;
            using (var restored = new KrustallosDataAccess(new Instance(null, null), new KrustallosData(16), IsolationLevel.Snapshot, new NoopLock()))
            {
                Assert(restored.Load(stream).SequenceEqual(schema), "Snapshot tried to deserialize opaque schema bytes");
            }
        }
    }

    private static void ExpectInvalidSnapshot(byte[] Bytes)
    {
        using (var stream = new ByteArrayStream(Bytes))
        using (var da = new KrustallosDataAccess(new Instance(null, null), new KrustallosData(16), IsolationLevel.Snapshot, new NoopLock()))
        {
            try
            {
                da.Load(stream);
                throw new Exception("Invalid snapshot accepted");
            }
            catch (Exception Error) when (Error is InvalidDataException || Error is EndOfStreamException)
            {
            }
        }
    }

    private static void SnapshotRejectsInvalidSectionLengths()
    {
        var legacy = LegacySnapshot();
        foreach (var size in new long[]
{
    -1,
    0,
    long.MaxValue,
    (long)int.MaxValue + 1
})
        {
            var bytes = (byte[])legacy.Clone();
            Array.Copy(BitConverter.GetBytes(size), 0, bytes, 16, 8);
            ExpectInvalidSnapshot(bytes);
        }
        var dataLengthPosition = checked(24 + (int)BitConverter.ToInt64(legacy, 16));
        foreach (var size in new long[]
{
    -1,
    0,
    long.MaxValue
})
        {
            var bytes = (byte[])legacy.Clone();
            Array.Copy(BitConverter.GetBytes(size), 0, bytes, dataLengthPosition, 8);
            ExpectInvalidSnapshot(bytes);
        }
        var negativeCount = (byte[])legacy.Clone();
        Array.Copy(BitConverter.GetBytes(-1), 0, negativeCount, dataLengthPosition + 8, 4);
        ExpectInvalidSnapshot(negativeCount);
        ExpectInvalidSnapshot(legacy.Take(legacy.Length - 1).ToArray());
    }
}

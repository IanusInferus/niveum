using System;
using System.Collections.Generic;
using Firefly.Streaming;
using EndOfStreamException = System.IO.EndOfStreamException;
using InvalidDataException = System.IO.InvalidDataException;
using System.Linq;
using System.Text;

namespace Krustallos
{
    /// <summary>Persisted partition address and serialized changes, independent of live partitions.</summary>
    public sealed class ChangeRecord
    {
        public String[] Path { get; }
        public int PartitionIndex { get; }
        public int NumPartition { get; }
        public Byte[] Payload { get; }

        public ChangeRecord(String[] Path, int PartitionIndex, int NumPartition, Byte[] Payload)
        {
            this.Path = Path ?? throw new ArgumentNullException("Path");
            this.PartitionIndex = PartitionIndex;
            this.NumPartition = NumPartition;
            this.Payload = Payload ?? throw new ArgumentNullException("Payload");
        }
    }

    /// <summary>A complete serialized transaction used for persistence and recovery.</summary>
    public sealed class TransactionInfo
    {
        public Version WriterVersion { get; }
        public ChangeRecord[] Changes { get; }

        public TransactionInfo(Version WriterVersion, ChangeRecord[] Changes)
        {
            this.WriterVersion = WriterVersion;
            this.Changes = Changes ?? throw new ArgumentNullException("Changes");
        }
    }

    /// <summary>Live partition identities used only to determine transaction membership in a snapshot.</summary>
    public sealed class RuntimeTransactionSnapshot
    {
        public Version WriterVersion { get; }
        public IVersionedPartition[] Partitions { get; }

        public RuntimeTransactionSnapshot(Version WriterVersion, IVersionedPartition[] Partitions)
        {
            this.WriterVersion = WriterVersion;
            this.Partitions = Partitions ?? throw new ArgumentNullException("Partitions");
        }

        public bool IsInSnapshot(IDictionary<IVersionedPartition, Optional<Version>> Versions)
        {
            if (Partitions.Length == 0)
            {
                throw new InvalidOperationException("EmptyLogTransaction");
            }
            bool? Included = null;
            foreach (var Partition in Partitions)
            {
                Optional<Version> Frontier;
                if (!Versions.TryGetValue(Partition, out Frontier))
                {
                    throw new InvalidOperationException("MissingSnapshotPartition");
                }
                var Current = Frontier.OnSome && WriterVersion <= Frontier.Value;
                if (Included.HasValue && Included.Value != Current)
                {
                    throw new InvalidOperationException("PartialSnapshotTransaction");
                }
                Included = Current;
            }
            return Included.Value;
        }
    }

    public static class BinaryLogFormat
    {
        private static readonly UInt32[] CrcTable = MakeCrcTable();
        public const int MaxTransactionLength = 1024 * 1024 * 1024;
        public const int FormatVersion = 1;

        private static UInt32[] MakeCrcTable()
        {
            var Table = new UInt32[256];
            for (var k = 0; k < Table.Length; k += 1)
            {
                var v = (UInt32)k;
                for (var b = 0; b < 8; b += 1)
                {
                    v = (v & 1) != 0 ? (v >> 1) ^ 0xEDB88320U : v >> 1;
                }
                Table[k] = v;
            }
            return Table;
        }

        public static UInt32 Crc32(Byte[] Bytes, int Offset, int Count)
        {
            var Crc = UInt32.MaxValue;
            for (var k = Offset; k < Offset + Count; k += 1)
            {
                Crc = CrcTable[(Crc ^ Bytes[k]) & 255] ^ (Crc >> 8);
            }
            return ~Crc;
        }

        public static UInt64 Fnv1a64(IReadableStream Stream, Int64 Length)
        {
            var Buffer = new Byte[65536];
            var Hash = 14695981039346656037UL;
            while (Length > 0)
            {
                var Count = (int)Math.Min(Buffer.Length, Length);
                Stream.Read(Buffer, 0, Count);
                unchecked
                {
                    for (var k = 0; k < Count; k += 1)
                    {
                        Hash = (Hash ^ Buffer[k]) * 1099511628211UL;
                    }
                }
                Length -= Count;
            }
            return Hash;
        }

        // At startup, reuse the stored schema identifier and hash the data section.
        // New snapshots return these identifiers while serializing their data.
        public static Tuple<UInt64, UInt64> HashSnapshot(String Path)
        {
            using (var Stream = Streams.OpenReadable(Path))
            {
                var MagicBytes = Stream.Read(8);
                if (Encoding.ASCII.GetString(MagicBytes) != "KRUSDATA")
                {
                    throw new InvalidDataException("InvalidSnapshotMagic");
                }
                var SchemaIdentifier = Stream.ReadUInt64();
                var SchemaLength = Stream.ReadInt64();
                if (SchemaLength <= 0 || SchemaLength > Stream.Length - Stream.Position - 8)
                {
                    throw new InvalidDataException("InvalidSnapshotSchemaLength");
                }
                Stream.Position += SchemaLength;
                var DataLength = Stream.ReadInt64();
                if (DataLength < 0 || DataLength != Stream.Length - Stream.Position)
                {
                    throw new InvalidDataException("InvalidSnapshotDataLength");
                }
                var DataHash = Fnv1a64(Stream, DataLength);
                return Tuple.Create(SchemaIdentifier, DataHash);
            }
        }

        public static void WriteHeader(IWritableStream Stream, UInt64 SchemaIdentifier, UInt64 DataHash)
        {
            Stream.Write(Encoding.ASCII.GetBytes("KRUSBLOG"));
            Stream.WriteInt32(FormatVersion);
            Stream.WriteUInt64(SchemaIdentifier);
            Stream.WriteUInt64(DataHash);
        }

        public static bool ReadHeader(IReadableStream Stream, UInt64 SchemaIdentifier, UInt64 DataHash)
        {
            var MagicBytes = Stream.Read(8);
            if (Encoding.ASCII.GetString(MagicBytes) != "KRUSBLOG")
            {
                return false;
            }
            var Version = Stream.ReadInt32();
            var StoredSchemaIdentifier = Stream.ReadUInt64();
            var StoredDataHash = Stream.ReadUInt64();
            var Matches = StoredSchemaIdentifier == SchemaIdentifier && StoredDataHash == DataHash;
            if (!Matches)
            {
                return false;
            }
            if (Version != FormatVersion)
            {
                throw new InvalidDataException("UnsupportedBinaryLogVersion: " + Version);
            }
            return true;
        }

        public static void WriteCountedBytes(IWritableStream Stream, Byte[] Bytes)
        {
            Stream.WriteInt32(Bytes.Length);
            Stream.Write(Bytes);
        }

        public static Byte[] ReadCountedBytes(IReadableSeekableStream Stream)
        {
            if (Stream.Length - Stream.Position < 4)
            {
                throw new EndOfStreamException();
            }
            var Length = Stream.ReadInt32();
            if (Length < 0 || Length > Stream.Length - Stream.Position)
            {
                throw new InvalidDataException("InvalidLogLength");
            }
            return Stream.Read(Length);
        }

        // The returned payload includes its CRC; WriteCountedBytes supplies the disk length prefix.
        public static Byte[] SerializeTransaction(TransactionInfo Transaction)
        {
            using (var Stream = Streams.CreateMemoryStream())
            {
                Stream.WriteInt32((int)Transaction.WriterVersion);
                Stream.WriteInt32(Transaction.Changes.Length);
                foreach (var Change in Transaction.Changes)
                {
                    Stream.WriteInt32(Change.Path.Length);
                    foreach (var Part in Change.Path)
                    {
                        var Bytes = Encoding.UTF8.GetBytes(Part);
                        WriteCountedBytes(Stream, Bytes);
                    }
                    Stream.WriteInt32(Change.NumPartition);
                    Stream.WriteInt32(Change.PartitionIndex);
                    WriteCountedBytes(Stream, Change.Payload);
                }
                if (Stream.Length + 8 > MaxTransactionLength)
                {
                    throw new InvalidOperationException("LogTransactionTooLarge");
                }
                var Length = checked((int)Stream.Length + 4);
                Stream.Position = 0;
                var Body = Stream.Read(Length - 4);
                var Crc = Crc32(Body, 0, Body.Length);
                Stream.WriteUInt32(Crc);
                Stream.Position = 0;
                return Stream.Read(Length);
            }
        }

        // Null is clean EOF. Invalid/truncated framing is the bad-tail boundary;
        // valid-CRC payload errors are program/format errors and are not ignored.
        public static TransactionInfo ReadTransaction(IReadableSeekableStream Stream, out bool BadTail)
        {
            BadTail = false;
            if (Stream.Position == Stream.Length)
            {
                return null;
            }
            if (Stream.Length - Stream.Position < 4)
            {
                BadTail = true;
                return null;
            }
            var Length = Stream.ReadInt32();
            if (Length < 12 || Length > MaxTransactionLength - 4 || Length > Stream.Length - Stream.Position)
            {
                BadTail = true;
                return null;
            }
            Stream.Position -= 4;
            var Frame = ReadCountedBytes(Stream);
            var StoredCrc = (UInt32)Frame[Length - 4] | ((UInt32)Frame[Length - 3] << 8) | ((UInt32)Frame[Length - 2] << 16) | ((UInt32)Frame[Length - 1] << 24);
            if (StoredCrc != Crc32(Frame, 0, Length - 4))
            {
                BadTail = true;
                return null;
            }
            using (var Buffer = new ByteArrayStream(Frame))
            using (var Body = ((IReadableSeekableStream)Buffer).Partialize(0, Length - 4))
            {
                var Version = Body.ReadInt32();
                if (Version < 0 || Version >= Krustallos.Version.IndexSpace)
                {
                    throw new InvalidDataException("InvalidLogVersion");
                }
                var Count = Body.ReadInt32();
                if (Count <= 0 || Count > (Length - 12) / 16)
                {
                    throw new InvalidDataException("InvalidLogPartitionCount");
                }
                var Changes = new ChangeRecord[Count];
                for (var k = 0; k < Count; k += 1)
                {
                    var Parts = Body.ReadInt32();
                    if (Parts <= 0 || Parts > 64)
                    {
                        throw new InvalidDataException("InvalidLogStorePath");
                    }
                    var Path = new String[Parts];
                    for (var p = 0; p < Parts; p += 1)
                    {
                        var Bytes = ReadCountedBytes(Body);
                        Path[p] = new UTF8Encoding(false, true).GetString(Bytes);
                    }
                    var NumPartition = Body.ReadInt32();
                    var PartitionIndex = Body.ReadInt32();
                    var Payload = ReadCountedBytes(Body);
                    Changes[k] = new ChangeRecord(Path, PartitionIndex, NumPartition, Payload);
                }
                if (Body.Position != Body.Length)
                {
                    throw new InvalidDataException("TrailingLogPayload");
                }
                var WriterVersion = new Version(Version);
                return new TransactionInfo(WriterVersion, Changes);
            }
        }
    }
}

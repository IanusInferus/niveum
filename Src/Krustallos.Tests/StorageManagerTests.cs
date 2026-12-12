using System;
using System.Collections.Generic;
using System.IO;
using Firefly.Streaming;
using Krustallos;
using Version = Krustallos.Version;

public static partial class Program
{
    private sealed class StorageSnapshot : IDataSnapshot
    {
        private readonly Byte[] Bytes;
        private readonly String Path;
        private readonly Tuple<UInt64, UInt64> Hashes;
        public Version ReaderVersion { get; } = new Version(0);
        public IDictionary<IVersionedPartition, Optional<Version>> Versions { get; } = new Dictionary<IVersionedPartition, Optional<Version>>();
        public bool Disposed { get; private set; }

        public StorageSnapshot(Byte[] Bytes, String Path, Tuple<UInt64, UInt64> Hashes)
        {
            this.Bytes = Bytes;
            this.Path = Path;
            this.Hashes = Hashes;
        }

        public Tuple<UInt64, UInt64> Save(IWritableSeekableStream Stream)
        {
            Assert(!Disposed, "Snapshot disposed before writing");
            Stream.Write(Bytes, 0, Bytes.Length);
            return Hashes;
        }

        public void Dispose()
        {
            Assert(!Disposed, "Snapshot disposed twice");
            Assert(!File.Exists(Path + ".new"), "Snapshot released before installation");
            Disposed = true;
        }
    }

    private static void StorageManagerUsesCallbacksAndDisposesOnce()
    {
        WithDirectory(directory =>
        {
            var path = System.IO.Path.Combine(directory, "test.kd");
            CreateEmptySnapshot(path);
            var bytes = File.ReadAllBytes(path);
            var hashes = BinaryLogFormat.HashSnapshot(path);
            var snapshots = new List<StorageSnapshot>();
            Instance loadedInstance = null;
            var registry = new ChangeSerializerRegistry();
            using (var storage = new StorageManager("File=" + path + ";MaxBackupCount=0", registry,
                (instance, file) =>
                {
                    Assert(file == path, "Wrong load path");
                    loadedInstance = instance;
                },
                instance =>
                {
                    Assert(instance == loadedInstance, "Snapshot used a different instance");
                    var snapshot = new StorageSnapshot(bytes, path, hashes);
                    snapshots.Add(snapshot);
                    return snapshot;
                }))
            {
                Assert(Directory.Exists(path + ".backup"), "Default backup directory was not created at startup");
                Assert(storage.Instance == loadedInstance, "Storage exposed a different instance");
                storage.CheckHealthy();
                storage.Save();
                Assert(snapshots.Count == 1 && snapshots[0].Disposed, "SnapshotCheckpoint did not release its snapshot");
                storage.Dispose();
                storage.Dispose();
                Assert(snapshots.Count == 2 && snapshots[1].Disposed, "Shutdown snapshot was repeated or not released");
                var rejected = false;
                try
                {
                    storage.CheckHealthy();
                }
                catch (ObjectDisposedException)
                {
                    rejected = true;
                }
                Assert(rejected, "Disposed storage remained available");
            }
            Assert(Directory.GetFiles(path + ".backup").Length == 0, "MaxBackupCount=0 retained backups");
            Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes), "Storage changed snapshot bytes");
            Assert(Directory.GetFiles(directory, "*.binlog").Length == 0, "Shutdown left an active binlog");
        });
    }
    private static void StorageFatalNotifiesHostAndPreservesEmergencySnapshot()
    {
        WithDirectory(directory =>
        {
            var path = System.IO.Path.Combine(directory, "test.kd");
            CreateEmptySnapshot(path);
            var bytes = File.ReadAllBytes(path);
            var hashes = BinaryLogFormat.HashSnapshot(path);
            var expected = new IOException("Snapshot failure");
            Exception notified = null;
            var notifications = 0;
            var attempts = 0;
            var notifiedBeforeEmergency = false;
            using (var storage = new StorageManager("File=" + path, new ChangeSerializerRegistry(),
                (instance, file) => { },
                instance =>
                {
                    attempts += 1;
                    if (attempts == 1)
                    {
                        throw expected;
                    }
                    notifiedBeforeEmergency = notifications == 1;
                    return new StorageSnapshot(bytes, path, hashes);
                },
                error =>
                {
                    notified = error;
                    notifications += 1;
                }))
            {
                storage.Save();
                Assert(ReferenceEquals(notified, expected) && notifications == 1, "Host did not receive the original failure once");
                Assert(notifiedBeforeEmergency, "Emergency saving preceded host notification");
                Assert(Directory.GetFiles(directory, "test.kd.emergency.*").Length == 1, "Emergency snapshot was not saved");
                storage.Save();
            }
            Assert(attempts == 2, "Failed storage attempted another normal save during disposal");
            Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes), "Fatal handling replaced the recovery snapshot");
        });
    }

    private static void StorageArchivesEverySnapshotByDefault()
    {
        WithDirectory(directory =>
        {
            var path = System.IO.Path.Combine(directory, "test.kd");
            CreateEmptySnapshot(path);
            var bytes = File.ReadAllBytes(path);
            var hashes = BinaryLogFormat.HashSnapshot(path);
            using (var storage = new StorageManager("File=" + path, new ChangeSerializerRegistry(),
                (instance, file) => { },
                instance => new StorageSnapshot(bytes, path, hashes)))
            {
                storage.Save();
                storage.Save();
            }
            var backups = Directory.GetFiles(path + ".backup", "*.kd");
            Assert(backups.Length == 3, "Default backup retention did not archive every replacement");
            foreach (var backup in backups)
            {
                Assert(File.ReadAllBytes(backup).AsSpan().SequenceEqual(bytes), "Archived snapshot bytes changed");
            }
        });
    }

}

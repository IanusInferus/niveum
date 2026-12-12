using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Database.Database;
using Database.Krustallos;
using Firefly.Streaming;
using Krustallos;

public static partial class Program
{
    private sealed class NoopLock : ITransactionLock
    {
        public void Enter(IEnumerable<object> Path)
        {

        }
        public void Exit(IEnumerable<object> Path)
        {

        }
        public void ExitAll()
        {

        }
        public void Dispose()
        {

        }
    }

    private static Action[] ExampleTests()
    {
        return new Action[]
{
    GeneratedSchemaHashMatchesSnapshotHeader,
    LegacySnapshotLoadsAndRewritesWithFF,
    MigrationToolSnapshotRemainsReadable,
    TranslatorPreservesLegacyPrimitiveEncodings,
    SnapshotSchemaBytesAreOpaque,
    SnapshotRejectsInvalidSectionLengths,
    GeneratedSerializersReplayIndexesAndIdentity,
    GeneratedRemovalStoresOnlyCompositeKey,
    GeneratedRecordReadersRejectTrailingBytes,
    GeneratedRegistrationCoversDirectTransactions,
    IncompleteSnapshotIsNeverInstalled,
    StorageManagerUsesCallbacksAndDisposesOnce,
    StorageArchivesEverySnapshotByDefault,
    StorageFatalNotifiesHostAndPreservesEmergencySnapshot,
    DataAccessManagerForwardsRecoveryWarnings,
    DataAccessManagerForwardsFatalErrors,
    ProviderSavesAndReopensWithoutConnectionChanges,
    ConcurrentSnapshotRequestsDoNotOverlap,
    ForcedExitRecoversAndArchivesBootFiles
};
    }

    private static UserProfile User(string Name)
    {
        return new UserProfile
        {
            Name = Name,
            EmailAddress = Optional<string>.CreateSome(Name + "@example.test"),
            Gender = Gender.Male
        };
    }

    private static void GeneratedSerializersReplayIndexesAndIdentity()
    {
        var log = new CaptureLog();
        var data = new KrustallosData(16);
        var serializers = new ChangeSerializerRegistry();
        KrustallosDataSerializerRegister.RegisterSerializers(serializers, data);
        var instance = new Instance(log.Append, serializers);
        var user = User("first");
        var mail = new Mail
        {
            Title = "title",
            Content = "content",
            FromId = 1,
            Time = "2026-12-08T00:00:00Z"
        };
        using (var da = new KrustallosDataAccess(instance, data, IsolationLevel.Snapshot, new NoopLock()))
        {
            da.FromUserProfileInsertOne(user);
            da.FromMailInsertOne(mail);
            da.FromMailAttachmentInsertMany(new List<MailAttachment>
{
    new MailAttachment
{
    Id = mail.Id,
    Name = "blob",
    Content = new List<byte>
{
    1,
    2,
    3
}
}
});
            da.Complete();
        }
        user.Name = "mutated after commit";
        var restored = new KrustallosData(16);
        var registry = new ChangeSerializerRegistry();
        KrustallosDataSerializerRegister.RegisterSerializers(registry, restored);
        var newInstance = new Instance(null, registry);
        foreach (var transaction in log.Transactions)
        {
            registry.Apply(transaction);
        }
        using (var da = new KrustallosDataAccess(newInstance, restored, IsolationLevel.Snapshot, new NoopLock()))
        {
            Assert(da.FromUserProfileSelectOptionalByName("first").Value.Id == user.Id, "Secondary index was not replayed");
            Assert(da.FromMailSelectOneById(mail.Id).Content == "content", "Mail record was not replayed");
            Assert(da.FromMailAttachmentSelectManyForNameById(mail.Id).Single() == "blob", "Manual reader did not see replayed data");
            var next = User("second");
            da.FromUserProfileInsertOne(next);
            Assert(next.Id > user.Id, "Identity sequence was not restored");
            da.Complete();
        }
        using (var da = new KrustallosDataAccess(newInstance, restored, IsolationLevel.Snapshot, new NoopLock()))
        {
            var boundaries = da.CaptureSnapshotVersions();
            Assert(boundaries.ContainsKey(restored.UserProfileById.GetPartition(0)) && boundaries.ContainsKey(restored.UserProfileByName.GetPartition(0)), "Secondary partition boundaries missing");
        }
    }

    private static void CreateEmptySnapshot(string Path)
    {
        var schema = new byte[12]; // Three empty lists in the legacy schema encoding.
        using (var da = new KrustallosDataAccess(new Instance(null, null), new KrustallosData(16), IsolationLevel.Snapshot, new NoopLock()))
        {
            da.Save(Path, schema);
        }
    }

    private static void GeneratedRemovalStoresOnlyCompositeKey()
    {
        var data = new KrustallosData(16);
        var registry = new ChangeSerializerRegistry();
        KrustallosDataSerializerRegister.RegisterSerializers(registry, data);
        var store = data.MailAttachmentByIdAndName;
        var removed = new MailAttachment
        {
            Id = 7,
            Name = "remove",
            Content = Enumerable.Repeat((byte)99, 1024 * 1024).ToList()
        };
        var kept = new MailAttachment
        {
            Id = 7,
            Name = "keep",
            Content = new List<byte>
{
    1
}
        };
        var before = store.GetPartition(0).GetLastVersionContent().Add(new Key(7L, "remove"), removed).Add(new Key(7L, "keep"), kept);
        var after = new TrackingImmutableSortedDictionary<Key, MailAttachment>((ImmutableSortedDictionary<Key, MailAttachment>)before).Remove(new Key(7L, "remove"));
        var payload = registry.Serialize(store, after);
        Assert(payload.Length < 64 && payload[0] == 1, "Removal serialized the large record instead of its composite key");
        var replayed = registry.Deserialize(store, before, payload);
        Assert(replayed.Count == 1 && replayed.TryGetValue(new Key(7L, "keep")).Value == kept, "Composite-key removal replay failed");
        var malformed = payload.Concat(new byte[]
{
    255
}).ToArray();
        try
        {
            registry.Deserialize(store, before, malformed);
            throw new Exception("Invalid removal payload accepted");
        }
        catch (InvalidDataException)
        {

        }
        var trailingKey = payload.Concat(new byte[]
{
    0
}).ToArray();
        using (var stream = new MemoryStream(trailingKey, true))
        using (var writer = new BinaryWriter(stream))
        {
            stream.Position = 1;
            writer.Write(BitConverter.ToInt32(payload, 1) + 1);
        }
        try
        {
            registry.Deserialize(store, before, trailingKey);
            throw new Exception("Trailing key bytes accepted");
        }
        catch (InvalidDataException)
        {

        }

        var optionalStore = data.UserProfileByEmailAddressAndId;
        var withoutEmail = User("without-email");
        withoutEmail.Id = 1;
        withoutEmail.EmailAddress = Optional<string>.Empty;
        var withEmail = User("with-email");
        withEmail.Id = 2;
        var optionalBefore = optionalStore.GetPartition(0).GetLastVersionContent()
            .Add(new Key(withoutEmail.EmailAddress, withoutEmail.Id), withoutEmail).Add(new Key(withEmail.EmailAddress, withEmail.Id), withEmail);
        var optionalAfter = new TrackingImmutableSortedDictionary<Key, UserProfile>((ImmutableSortedDictionary<Key, UserProfile>)optionalBefore).Remove(new Key(withoutEmail.EmailAddress, withoutEmail.Id));
        var optionalPayload = registry.Serialize(optionalStore, optionalAfter);
        Assert(optionalPayload[0] == 1 && optionalPayload.Length < 32, "Optional key was not serialized compactly");
        Assert(registry.Deserialize(optionalStore, optionalBefore, optionalPayload).Single().Value == withEmail, "Optional-key removal failed");
    }

    private static void GeneratedRecordReadersRejectTrailingBytes()
    {
        var data = new KrustallosData(16);
        var registry = new ChangeSerializerRegistry();
        KrustallosDataSerializerRegister.RegisterSerializers(registry, data);
        var store = data.UserProfileById;
        var user = User("\u8a66\u9a13");
        user.Id = 7;
        var before = store.GetPartition(0).GetLastVersionContent();
        var after = new TrackingImmutableSortedDictionary<Key, UserProfile>((ImmutableSortedDictionary<Key, UserProfile>)before).Add(new Key(user.Id), user);
        var payload = registry.Serialize(store, after);
        var replayed = registry.Deserialize(store, before, payload).Single().Value;
        Assert(replayed.Name == user.Name && replayed.EmailAddress.Value == user.EmailAddress.Value && replayed.Gender == user.Gender, "Generated record translator lost typed fields");
        var malformed = payload.Concat(new byte[]
{
    0
}).ToArray();
        Array.Copy(BitConverter.GetBytes(BitConverter.ToInt32(payload, 1) + 1), 0, malformed, 1, 4);
        try
        {
            registry.Deserialize(store, before, malformed);
            throw new Exception("Trailing record bytes accepted");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static void GeneratedRegistrationCoversDirectTransactions()
    {
        var log = new CaptureLog();
        var data = new KrustallosData(16);
        var serializers = new ChangeSerializerRegistry();
        KrustallosDataSerializerRegister.RegisterSerializers(serializers, data);
        var instance = new Instance(log.Append, serializers);
        var user = User("direct");
        user.Id = 9;
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(data.UserProfileById, 0, Value => Value.Add(new Key(user.Id), user));
            transaction.Commit();
        }
        var restored = new KrustallosData(16);
        var registry = new ChangeSerializerRegistry();
        KrustallosDataSerializerRegister.RegisterSerializers(registry, restored);
        registry.Apply(log.Transactions.Single());
        var value = restored.UserProfileById.GetPartition(0).GetLastVersionContent().Single().Value;
        Assert(value.Id == user.Id && value.Name == user.Name, "Direct transaction did not use generated registration");
    }

    private static void IncompleteSnapshotIsNeverInstalled()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "test.kd");
            File.WriteAllText(path, "original");
            using (var stream = new ReliableFileWriteStream(path))
            {
                stream.WriteByte(1);
            }
            Assert(File.ReadAllText(path) == "original" && File.Exists(path + ".new"), "Dispose installed partial snapshot");
            // This is a test-owned artifact, simulating operator removal.
            File.Delete(path + ".new");
            using (var stream = new ReliableFileWriteStream(path))
            {
                stream.WriteByte(2);
                stream.Dispose();
                Assert(File.ReadAllText(path) == "original", "Closing .new installed it too early");
                stream.Complete();
            }
            Assert(File.ReadAllBytes(path).SequenceEqual(new byte[]
{
    2
}) && !File.Exists(path + ".new") && !File.Exists(path + ".old"), "Explicit snapshot installation failed");
        });
    }

    private static void DataAccessManagerForwardsRecoveryWarnings()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "test.kd");
            CreateEmptySnapshot(path);
            var hashes = BinaryLogFormat.HashSnapshot(path);
            using (var stream = Streams.CreateNewWritable(path + ".20000101000000-0.binlog"))
            {
                BinaryLogFormat.WriteHeader(stream, hashes.Item1, hashes.Item2);
                stream.WriteByte(0xFF);
            }
            var warnings = new System.Collections.Generic.List<string>();
            Exception fatal = null;
            using (var manager = new global::Database.DataAccessManager("File=" + path, null, error => fatal = error, message => warnings.Add(message)))
            using (var connection = manager.Create())
            {
                Assert(warnings.Count == 1 && warnings[0].StartsWith("Bad binlog tail:"), "Recovery warning did not reach the manager callback");
            }
            Assert(fatal == null, "Recovery warning was reported as fatal");
        });
    }

    private static void DataAccessManagerForwardsFatalErrors()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "test.kd");
            CreateEmptySnapshot(path);
            Exception fatal = null;
            var notifications = 0;
            using (var cascadeLock = new BaseSystem.CascadeLock())
            using (var manager = new global::Database.DataAccessManager(global::Database.DatabaseType.Krustallos, "File=" + path, cascadeLock,
                error =>
                {
                    fatal = error;
                    notifications += 1;
                },
                message => { }))
            {
                using (var connection = manager.Create())
                {
                    connection.FromUserProfileInsertOne(User("saved after failure"));
                    connection.Complete();
                }
                // Prevent the shutdown snapshot from opening its temporary file.
                Directory.CreateDirectory(path + ".new");
            }
            Assert(fatal != null && notifications == 1, "Fatal error did not reach the manager callback once");
            Assert(Directory.GetFiles(directory, "test.kd.emergency.*").Length == 1, "Emergency save did not follow host notification");
        });
    }

    private static void ProviderSavesAndReopensWithoutConnectionChanges()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "test.kd");
            CreateEmptySnapshot(path);
            var connection = "File=" + path + ";BackupDir=" + Path.Combine(directory, "backups");
            using (var pool = new KrustallosFileDataAccessPool())
            {
                using (var da = pool.Create(connection, IsolationLevel.Snapshot, _ => new NoopLock(), 16))
                {
                    da.FromUserProfileInsertOne(User("saved"));
                    da.Complete();
                }
                pool.SaveAll();
                pool.SaveAll(); // Includes same-second checkpoint/name reuse.
            }
            Assert(!Directory.GetFiles(directory, "*.binlog").Any(), "Shutdown did not delete active binlog");
            using (var pool = new KrustallosFileDataAccessPool())
            using (var da = pool.Create(connection, IsolationLevel.Snapshot, _ => new NoopLock(), 16))
            {
                Assert(da.FromUserProfileSelectOptionalByName("saved").OnSome, "Saved database did not reopen");
            }
        });
    }

    private static int RunChild(string[] Args)
    {
        if (Args.Length == 1 && Args[0] == "--stress")
        {
            for (var round = 0; round < 3; round += 1)
            {
                MultiwriterCheckpointStress();
                TrackingConcurrentCheckpointsReplayJournals();
                Console.WriteLine("PASS multiwriter stress round " + (round + 1));
            }
            return 0;
        }
        if (Args.Length != 2 || Args[0] != "--crash-writer")
        {
            return 2;
        }
        var pool = new KrustallosFileDataAccessPool();
        using (var da = pool.Create("File=" + Args[1], IsolationLevel.Snapshot, _ => new NoopLock(), 16))
        {
            da.FromUserProfileInsertOne(User("recovered"));
            da.Complete();
        }
        var hashes = BinaryLogFormat.HashSnapshot(Args[1]);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var file = Directory.GetFiles(Path.GetDirectoryName(Args[1]), "*.binlog").SingleOrDefault();
            if (file != null)
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (stream.Length >= 28 && BinaryLogFormat.ReadHeader(stream.AsReadable(), hashes.Item1, hashes.Item2))
                    {
                        bool bad;
                        if (BinaryLogFormat.ReadTransaction(stream.AsReadableSeekable(), out bad) != null && !bad)
                        {
                            Environment.Exit(23);
                        }
                    }
                }
            }
            Thread.Sleep(25);
        }
        return 3;
    }

    private static void ConcurrentSnapshotRequestsDoNotOverlap()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "test.kd");
            CreateEmptySnapshot(path);
            using (var pool = new KrustallosFileDataAccessPool())
            using (var start = new ManualResetEventSlim())
            {
                using (var da = pool.Create("File=" + path, IsolationLevel.Snapshot, _ => new NoopLock(), 16))
                {
                    da.FromUserProfileInsertOne(User("coalesced"));
                    da.Complete();
                }
                var requests = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
{
    start.Wait();
    pool.SaveAll();
})).ToArray();
                start.Set();
                Assert(Task.WaitAll(requests, TimeSpan.FromSeconds(30)), "Snapshot requests did not finish");
            }
            Assert(!File.Exists(path + ".new") && !File.Exists(path + ".old"), "Concurrent requests left unfinished snapshot files");
            using (var pool = new KrustallosFileDataAccessPool())
            using (var da = pool.Create("File=" + path, IsolationLevel.Snapshot, _ => new NoopLock(), 16))
            {
                Assert(da.FromUserProfileSelectOptionalByName("coalesced").OnSome, "Concurrent snapshot lost committed data");
            }
        });
    }

    private static void ForcedExitRecoversAndArchivesBootFiles()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "test.kd");
            CreateEmptySnapshot(path);
            var original = File.ReadAllBytes(path);
            var start = new ProcessStartInfo(Environment.ProcessPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            }
            start.ArgumentList.Add("--crash-writer");
            start.ArgumentList.Add(path);
            using (var child = Process.Start(start))
            {
                Assert(child.WaitForExit(20000), "Crash writer timed out");
                Assert(child.ExitCode == 23, "Crash writer failed: " + child.ExitCode);
            }
            Assert(File.ReadAllBytes(path).SequenceEqual(original), "Crash writer unexpectedly saved a snapshot");
            var bootlog = Directory.GetFiles(directory, "*.binlog").Single();
            using (var stream = new FileStream(bootlog, FileMode.Append, FileAccess.Write))
            {
                stream.Write(new byte[]
                {
                    1,
                    2,
                    3
                });
            }
            using (var pool = new KrustallosFileDataAccessPool())
            using (var da = pool.Create("File=" + path, IsolationLevel.Snapshot, _ => new NoopLock(), 16))
            {
                Assert(da.FromUserProfileSelectOptionalByName("recovered").OnSome, "Crash transaction did not recover");
                Assert(!File.ReadAllBytes(path).SequenceEqual(original), "Recovery did not create a new snapshot");
                var backup = path + ".backup";
                Assert(Directory.GetFiles(backup, "*.kd").Length == 1 && Directory.GetFiles(backup, "*.binlog").Length == 1, "Boot recovery pair was not archived");
                Assert(!File.Exists(bootlog), "Boot log was not moved to backup");
            }
        });
    }
}

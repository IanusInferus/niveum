using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Firefly.Streaming;

namespace Krustallos
{
    // The snapshot must pin all captured partition versions until it is disposed.
    // StorageManager retains it through snapshot installation and the binlog switch.
    public interface IDataSnapshot : IDisposable
    {
        Version ReaderVersion { get; }
        IDictionary<IVersionedPartition, Optional<Version>> Versions { get; }
        Tuple<UInt64, UInt64> Save(IWritableSeekableStream Stream);
    }

    // Owns recovery, snapshot replacement, binlog rotation, and backup retention.
    // Callers must close connections and drain transactions before disposal.
    public sealed class StorageManager : IDisposable
    {
        public Instance Instance { get; }

        public static int GetBackupInterval(String ConnectionString)
        {
            return GetInteger(ConnectionString, "BackupInterval", 300);
        }

        private static String GetOption(String ConnectionString, String Name, String Default)
        {
            foreach (var Fragment in ConnectionString.Split(';'))
            {
                var Pair = Fragment.Split(new[] { '=' }, 2);
                if (Pair.Length == 2 && Pair[0].Equals(Name, StringComparison.OrdinalIgnoreCase))
                {
                    return Pair[1];
                }
            }
            return Default;
        }
        private static int GetInteger(String ConnectionString, String Name, int Default)
        {
            return int.Parse(GetOption(ConnectionString, Name, Default.ToString(System.Globalization.CultureInfo.InvariantCulture)), System.Globalization.CultureInfo.InvariantCulture);
        }

        private readonly String FilePath;
        private readonly String BackupDir;
        private readonly int MaxBackupCount;
        private readonly Func<Instance, IDataSnapshot> CreateSnapshot;
        private readonly Object SaveGate = new Object();
        private Timer Timer;
        private readonly BinaryLogManager BinLogger;
        private readonly Action<Exception> FatalError;
        private String[] BootFiles;
        private bool Saving;
        private bool Pending;
        private bool Stopping;
        private int Failed;
        private String ReservedLogPath;

        public StorageManager(String ConnectionString, ChangeSerializerRegistry Registry, Action<Instance, String> Load, Func<Instance, IDataSnapshot> CreateSnapshot, Action<Exception> FatalError = null, Action<String> Warning = null)
        {
            if (Registry == null)
            {
                throw new ArgumentNullException("Registry");
            }
            if (Load == null)
            {
                throw new ArgumentNullException("Load");
            }
            if (CreateSnapshot == null)
            {
                throw new ArgumentNullException("CreateSnapshot");
            }
            this.CreateSnapshot = CreateSnapshot;
            this.FatalError = FatalError;
            var File = GetOption(ConnectionString, "File", "");
            if (File == "")
            {
                throw new InvalidOperationException("InvalidConnectionString: " + ConnectionString);
            }
            FilePath = Path.GetFullPath(File);
            var Backup = GetOption(ConnectionString, "BackupDir", "");
            BackupDir = Backup == "" ? FilePath + ".backup" : Path.GetFullPath(Backup);
            // -1 keeps all backups; 0 keeps none; positive values limit snapshot/binlog sets.
            MaxBackupCount = GetInteger(ConnectionString, "MaxBackupCount", -1);
            var Interval = GetInteger(ConnectionString, "BackupInterval", 300);
            if (Interval <= 0 || MaxBackupCount < -1)
            {
                throw new ArgumentOutOfRangeException("ConnectionString");
            }
            if (System.IO.File.Exists(FilePath + ".new") || System.IO.File.Exists(FilePath + ".old"))
            {
                throw new IOException("PendingSnapshot: " + FilePath);
            }
            Directory.CreateDirectory(BackupDir);
            var Hashes = BinaryLogFormat.HashSnapshot(FilePath);
            BinLogger = new BinaryLogManager(BinLogPath(ChooseTime(new Version(0)), new Version(0)), Hashes, new Version(0), Fatal);
            var Initialized = false;
            try
            {
                Instance = new Instance(BinLogger.Append, Registry);
                Load(Instance, FilePath);
                var Recovery = BinaryLogRecovery.Recover(FilePath, Hashes, Registry, Warning);
                BootFiles = Recovery.BootFiles;
                // Replay installs data at the initial runtime version. Old
                // writer numbers never enter the new instance's log queue.
                if (Recovery.AppliedTransactions > 0)
                {
                    Save(false);
                }
                Timer = new Timer(_ => Save(false), null, TimeSpan.FromSeconds(Interval), TimeSpan.FromSeconds(Interval));
                Initialized = true;
            }
            finally
            {
                if (!Initialized)
                {
                    BinLogger.Dispose();
                }
            }
        }

        public void CheckHealthy()
        {
            if (Volatile.Read(ref Failed) != 0)
            {
                throw new IOException("KrustallosInstanceFailed");
            }
            lock (SaveGate)
            {
                if (Stopping)
                {
                    throw new ObjectDisposedException("StorageManager");
                }
            }
        }

        public void Save()
        {
            Save(false);
        }

        public void Dispose()
        {
            Save(true);
        }

        private void Save(bool Shutdown)
        {
            lock (SaveGate)
            {
                if (Shutdown)
                {
                    if (Stopping)
                    {
                        while (Saving)
                        {
                            Monitor.Wait(SaveGate);
                        }
                        return;
                    }
                    Stopping = true;
                    if (Timer != null)
                    {
                        Timer.Dispose();
                        Timer = null;
                    }
                    while (Saving)
                    {
                        Monitor.Wait(SaveGate);
                    }
                    if (Volatile.Read(ref Failed) != 0)
                    {
                        return;
                    }
                }
                else
                {
                    if (Stopping || Volatile.Read(ref Failed) != 0)
                    {
                        return;
                    }
                    if (Saving)
                    {
                        Pending = true;
                        return;
                    }
                }
                Saving = true;
            }
            try
            {
                while (true)
                {
                    if (!SaveCore(Shutdown))
                    {
                        return;
                    }
                    lock (SaveGate)
                    {
                        if (!Shutdown && !Stopping && Pending)
                        {
                            Pending = false;
                            continue;
                        }
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Fatal(ex);
            }
            finally
            {
                lock (SaveGate)
                {
                    Saving = false;
                    Monitor.PulseAll(SaveGate);
                }
            }
        }

        private bool SaveCore(bool Shutdown)
        {
            using (var Snapshot = CreateSnapshot(Instance))
            {
                var Boundaries = Snapshot.Versions;
                var ReaderVersion = Snapshot.ReaderVersion;
                var Time = ChooseTime(ReaderVersion);
                using (var Stream = new ReliableFileWriteStream(FilePath))
                {
                    var Hashes = Snapshot.Save(Stream);
                    Stream.Dispose(); // Close .new; keep the old snapshot installed.
                    try
                    {
                        BinLogger.AddSnapshotCheckpoint(Boundaries, ReaderVersion, BinLogPath(Time, ReaderVersion), Hashes,
                            () => Stream.Complete(Old => Archive(Old, Time, ReaderVersion)));
                    }
                    catch (OperationCanceledException)
                    {
                        // The worker reports the actual failure through Fatal.
                        return false;
                    }
                }
            } // The snapshot stays pinned until the binlog switch completes.
            if (Shutdown)
            {
                try
                {
                    BinLogger.Close(true);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
            return true;
        }

        private void Archive(String OldSnapshot, DateTime Time, Version ReaderVersion)
        {
            var Name = BackupName(Time, ReaderVersion);
            var Target = Path.Combine(BackupDir, Name);
            System.IO.File.Move(OldSnapshot, Target);
            foreach (var BootFile in BootFiles)
            {
                System.IO.File.Move(BootFile, Target + BootFile.Substring(FilePath.Length));
            }
            BootFiles = new String[0];
            if (MaxBackupCount < 0)
            {
                return;
            }
            var Snapshots = Directory.EnumerateFiles(BackupDir, "*" + Path.GetExtension(FilePath))
                .Where(p => IsBackupName(p)).OrderByDescending(p => p, StringComparer.Ordinal).ToArray();
            foreach (var Snapshot in Snapshots.Skip(MaxBackupCount))
            {
                foreach (var Binlog in Directory.EnumerateFiles(BackupDir, Path.GetFileName(Snapshot) + ".*.binlog"))
                {
                    System.IO.File.Delete(Binlog);
                }
                System.IO.File.Delete(Snapshot);
            }
        }

        private DateTime ChooseTime(Version ReaderVersion)
        {
            while (true)
            {
                var Time = DateTime.UtcNow;
                var Candidate = BinLogPath(Time, ReaderVersion);
                if (!String.Equals(Candidate, ReservedLogPath, StringComparison.OrdinalIgnoreCase) && !System.IO.File.Exists(Candidate) && !System.IO.File.Exists(Path.Combine(BackupDir, BackupName(Time, ReaderVersion))))
                {
                    ReservedLogPath = Candidate;
                    return Time;
                }
                Thread.Sleep(25);
            }
        }

        private void Fatal(Exception Error)
        {
            if (Interlocked.Exchange(ref Failed, 1) != 0)
            {
                return;
            }
            if (BinLogger != null)
            {
                BinLogger.Dispose();
            }
            // The host logs the exception and stops other resources. This
            // callback is required to return without throwing.
            if (FatalError != null)
            {
                FatalError(Error);
            }
            // Preserve existing recovery files and try a separate emergency
            // snapshot after disposing the binlog manager.
            try
            {
                var Emergency = FilePath + ".emergency." + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
                using (var Snapshot = CreateSnapshot(Instance))
                using (var Stream = Streams.CreateNewWritable(Emergency))
                {
                    Snapshot.Save(Stream);
                }
            }
            catch (Exception SaveError)
            {
                if (FatalError != null)
                {
                    FatalError(SaveError);
                }
            }
        }

        private String BinLogPath(DateTime Time, Version ReaderVersion)
        {
            return FilePath + "." + Time.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + ReaderVersion + ".binlog";
        }

        private String BackupName(DateTime Time, Version ReaderVersion)
        {
            return Path.GetFileNameWithoutExtension(FilePath) + Time.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + ReaderVersion + Path.GetExtension(FilePath);
        }

        private bool IsBackupName(String Value)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(Value), "^" + System.Text.RegularExpressions.Regex.Escape(Path.GetFileNameWithoutExtension(FilePath)) + @"\d{14}-\d+" + System.Text.RegularExpressions.Regex.Escape(Path.GetExtension(FilePath)) + "$");
        }
    }
}

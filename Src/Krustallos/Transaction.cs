using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Data;

namespace Krustallos
{
    public class Transaction : IDisposable
    {
        private Instance Instance;
        private readonly IChangeSerializerRegistry Registry;
        private Optional<Version> ReaderVersion;
        private Optional<Version> WriterVersion;
        private Optional<ImmutableSortedDictionary<Version, Unit>> PendingWriterVesions;
        private SortedDictionary<String[], SortedDictionary<int, UpdatePartitionInfo>> UpdateStores;
        private Dictionary<IVersionedPartition, Optional<Version>> SnapshotVersions;

        public void BeginTrackSnapshotVersions()
        {
            if (SnapshotVersions != null)
            {
                throw new InvalidOperationException("SnapshotAlreadyTracked");
            }
            if (UpdateStores.Count != 0)
            {
                throw new InvalidOperationException("SnapshotMustBeReadOnly");
            }
            SnapshotVersions = new Dictionary<IVersionedPartition, Optional<Version>>();
        }

        public Dictionary<IVersionedPartition, Optional<Version>> EndTrackSnapshotVersions()
        {
            if (SnapshotVersions == null)
            {
                throw new InvalidOperationException("SnapshotNotTracked");
            }
            var Versions = SnapshotVersions;
            SnapshotVersions = null;
            return Versions;
        }

        private class UpdatePartitionInfo
        {
            public String[] Path { get; set; }
            public int PartitionIndex { get; set; }
            public int NumPartition { get; set; }
            public IVersionedPartition Partition { get; set; }
            public Action<Version> Revert { get; set; }
            public Func<Version, Byte[]> Update { get; set; }
        }

        private class UpdatePartitionInfo<TKey, TValue> : UpdatePartitionInfo
        {
            public IImmutableSortedDictionary<TKey, TValue> CurrentStateFromReaderVersion { get; set; }
            public List<Func<IImmutableSortedDictionary<TKey, TValue>, IImmutableSortedDictionary<TKey, TValue>>> Transformers { get; set; }
        }

        private class StringArrayComparer : IComparer<String[]>
        {
            public int Compare(String[] x, String[] y)
            {
                var CommonLength = Math.Min(x.Length, y.Length);
                for (int k = 0; k < CommonLength; k += 1)
                {
                    var r = StringComparer.Ordinal.Compare(x[k], y[k]);
                    if (r != 0) { return r; }
                }
                if (x.Length < y.Length) { return -1; }
                if (x.Length > y.Length) { return 1; }
                return 0;
            }
        }

        public Transaction(Instance Instance, IsolationLevel IsolationLevel)
        {
            this.Instance = Instance;
            this.Registry = Instance.Registry;

            //支持的级别为Snapshot，需要配合predicative lock按照pessimistic concurrency模型使用，否则不能保证写入时原始数据的版本和读取数据时数据的版本一致
            //如果两个事务读取重叠的数据而做出不重叠的修改，可能导致事务无法看作序列化的(Serializable)，此时可以通过将部分读取数据手动加predicative lock视为写来保持数据的一致性
            //如果隔离级别比Snapshot低，则看作Snapshot
            if (!((IsolationLevel == System.Data.IsolationLevel.Snapshot)
                || (IsolationLevel == System.Data.IsolationLevel.RepeatableRead)
                || (IsolationLevel == System.Data.IsolationLevel.ReadCommitted)
                || (IsolationLevel == System.Data.IsolationLevel.ReadUncommitted)
                || (IsolationLevel == System.Data.IsolationLevel.Chaos)
                || (IsolationLevel == System.Data.IsolationLevel.Unspecified))
                )
            {
                throw new NotSupportedException();
            }

            UpdateStores = new SortedDictionary<String[], SortedDictionary<int, UpdatePartitionInfo>>(new StringArrayComparer());
        }

        public void Revert()
        {
            if (WriterVersion.OnSome)
            {
                Instance.RevertWriterVersion(WriterVersion.Value);
                WriterVersion = Optional<Version>.Empty;
            }
            if (ReaderVersion.OnSome)
            {
                Instance.ReturnReaderVersion(ReaderVersion.Value);
                ReaderVersion = Optional<Version>.Empty;
            }
            if (PendingWriterVesions.OnSome)
            {
                Instance.ReturnPendingWriterVesions(PendingWriterVesions.Value);
                PendingWriterVesions = Optional<ImmutableSortedDictionary<Version, Unit>>.Empty;
            }
        }

        public void Commit()
        {
            try
            {
                if (UpdateStores.Count > 0)
                {
                    var Success = false;
                    var Locked = new List<Object>();
                    try
                    {
                        foreach (var ps in UpdateStores)
                        {
                            foreach (var pp in ps.Value)
                            {
                                var o = pp.Value.Partition;
                                Monitor.Enter(o);
                                Locked.Add(o);
                            }
                        }
                        if (WriterVersion.OnNone)
                        {
                            WriterVersion = Instance.CreateWriterVersion();
                        }
                        var WriterVersionValue = WriterVersion.Value;
                        var Changes = Instance.IsLoggingEnabled ? new List<ChangeRecord>() : null;
                        foreach (var p in UpdateStores.SelectMany(p => p.Value.Values))
                        {
                            var Payload = p.Update(WriterVersionValue);
                            if (Changes != null)
                            {
                                var Change = new ChangeRecord(p.Path, p.PartitionIndex, p.NumPartition, Payload);
                                Changes.Add(Change);
                            }
                        }
                        var SerializedChanges = Changes == null ? null : Changes.ToArray();
                        var Partitions = new HashSet<IVersionedPartition>(UpdateStores.SelectMany(p => p.Value).Select(p => p.Value.Partition));
                        Instance.CommitWriterVersion(WriterVersionValue, Partitions, SerializedChanges);
                        WriterVersion = Optional<Version>.Empty;
                        Success = true;
                    }
                    finally
                    {
                        try
                        {
                            if (!Success && WriterVersion.OnSome)
                            {
                                var WriterVersionValue = WriterVersion.Value;
                                foreach (var ps in UpdateStores)
                                {
                                    foreach (var pp in ps.Value)
                                    {
                                        var Revert = pp.Value.Revert;
                                        Revert(WriterVersionValue);
                                    }
                                }
                                Instance.RevertWriterVersion(WriterVersionValue);
                                WriterVersion = Optional<Version>.Empty;
                            }
                        }
                        finally
                        {
                            foreach (var o in Locked)
                            {
                                Monitor.Exit(o);
                            }
                        }
                    }
                }
            }
            finally
            {
                if (ReaderVersion.OnSome)
                {
                    Instance.ReturnReaderVersion(ReaderVersion.Value);
                    ReaderVersion = Optional<Version>.Empty;
                }
                if (PendingWriterVesions.OnSome)
                {
                    Instance.ReturnPendingWriterVesions(PendingWriterVesions.Value);
                    PendingWriterVesions = Optional<ImmutableSortedDictionary<Version, Unit>>.Empty;
                }
            }
        }

        public void Dispose()
        {
            Revert();
        }

        public Version GetReaderVersion()
        {
            if (ReaderVersion.OnNone)
            {
                ReaderVersion = Instance.TakeReaderVersion();
            }
            return ReaderVersion.Value;
        }
        public ImmutableSortedDictionary<Version, Unit> GetPendingWriterVersions()
        {
            if (PendingWriterVesions.OnNone)
            {
                PendingWriterVesions = Instance.TakePendingWriterVesions();
            }
            return PendingWriterVesions.Value;
        }

        public TRet CheckReaderVersioned<TKey, TValue, TRet>(VersionedStore<IImmutableSortedDictionary<TKey, TValue>> Store, int PartitionIndex, Func<IImmutableSortedDictionary<TKey, TValue>, TRet> Selector)
        {
            var StorePath = Store.Path;
            if (UpdateStores.ContainsKey(StorePath))
            {
                var s = UpdateStores[StorePath];
                if (s.ContainsKey(PartitionIndex))
                {
                    var upi = (UpdatePartitionInfo<TKey, TValue>)s[PartitionIndex];
                    return Selector(upi.CurrentStateFromReaderVersion);
                }
            }
            var Partition = Store.GetPartition(PartitionIndex);
            var ReaderVersion = GetReaderVersion();
            if (SnapshotVersions != null)
            {
                var Entry = Partition.TryGetVersion(ReaderVersion, GetPendingWriterVersions());
                SnapshotVersions[Partition] = Entry.OnSome ? Optional<Version>.CreateSome(Entry.Value.Key) : Optional<Version>.Empty;
                if (Entry.OnSome)
                {
                    return Selector(Entry.Value.Value);
                }
            }
            var Content = Partition.GetVersionContent(ReaderVersion, GetPendingWriterVersions());
            return Selector(Content);
        }
        public void UpdateVersioned<TKey, TValue>(VersionedStore<IImmutableSortedDictionary<TKey, TValue>> Store, int PartitionIndex, Func<IImmutableSortedDictionary<TKey, TValue>, IImmutableSortedDictionary<TKey, TValue>> Transformer)
        {
            if (SnapshotVersions != null)
            {
                throw new InvalidOperationException("SnapshotMustBeReadOnly");
            }
            var StorePath = Store.Path;
            var Partition = Store.GetPartition(PartitionIndex);
            if (Instance.IsLoggingEnabled && !Registry.Contains(Store))
            {
                throw new InvalidOperationException("MissingStoreSerializer: " + String.Join("/", Store.Path));
            }
            SortedDictionary<int, UpdatePartitionInfo> StoreUpdates;
            if (UpdateStores.TryGetValue(StorePath, out StoreUpdates))
            {
                UpdatePartitionInfo ExistingUpdate;
                if (StoreUpdates.TryGetValue(PartitionIndex, out ExistingUpdate))
                {
                    var upi = (UpdatePartitionInfo<TKey, TValue>)ExistingUpdate;
                    upi.CurrentStateFromReaderVersion = Transformer(upi.CurrentStateFromReaderVersion);
                    upi.Transformers.Add(Transformer);
                    return;
                }
            }

            var ReaderVersion = GetReaderVersion();
            var ReaderVersionContent = Partition.GetVersionContent(ReaderVersion);
            var CurrentState = Transformer(ReaderVersionContent);
            var Transformers = new List<Func<IImmutableSortedDictionary<TKey, TValue>, IImmutableSortedDictionary<TKey, TValue>>>();
            Transformers.Add(Transformer);
            var Update = new UpdatePartitionInfo<TKey, TValue>
            {
                Path = StorePath,
                PartitionIndex = PartitionIndex,
                NumPartition = Store.NumPartition,
                Partition = Partition,
                Update = WriterVersion =>
                {
                    var Content = Partition.GetLastVersionContent();
                    if (Instance.IsLoggingEnabled)
                    {
                        var Tracking = Content as TrackingImmutableSortedDictionary<TKey, TValue>;
                        var Values = Tracking == null ? (ImmutableSortedDictionary<TKey, TValue>)Content : Tracking.Values;
                        Content = new TrackingImmutableSortedDictionary<TKey, TValue>(Values);
                    }
                    // Apply the composed transformation iteratively to avoid a recursive delegate chain.
                    foreach (var Transform in Transformers)
                    {
                        Content = Transform(Content);
                    }
                    Byte[] Payload = null;
                    if (Instance.IsLoggingEnabled)
                    {
                        Payload = Registry.Serialize(Store, Content);
                        var Tracking = Content as TrackingImmutableSortedDictionary<TKey, TValue>;
                        if (Tracking != null)
                        {
                            Content = Tracking.Values;
                        }
                    }
                    if (!Partition.TryPutLastVersion(WriterVersion, Content))
                    {
                        throw new InvalidOperationException("WriterVersionRejected");
                    }
                    return Payload;
                },
                Revert = WriterVersion =>
                {
                    Partition.RemoveVersion(WriterVersion);
                },
                CurrentStateFromReaderVersion = CurrentState,
                Transformers = Transformers
            };
            if (StoreUpdates == null)
            {
                StoreUpdates = new SortedDictionary<int, UpdatePartitionInfo>();
                UpdateStores.Add(StorePath, StoreUpdates);
            }
            StoreUpdates.Add(PartitionIndex, Update);
        }
    }
}

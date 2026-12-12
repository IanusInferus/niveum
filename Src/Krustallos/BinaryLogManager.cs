using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using Firefly.Streaming;

namespace Krustallos
{
    // One worker owns all file handles and the retained transaction sequence.
    // Commit only queues immutable, serialized changes; it does not await disk IO.
    public sealed class BinaryLogManager : IDisposable
    {
        private enum CommandTag
        {
            Append,
            AddSnapshotCheckpoint,
            Close
        }

        private sealed class AppendCommand
        {
            public Version WriterVersion { get; }
            public ChangeRecord[] Changes { get; }
            public IVersionedPartition[] Partitions { get; }

            public AppendCommand(Version WriterVersion, ChangeRecord[] Changes, IVersionedPartition[] Partitions)
            {
                this.WriterVersion = WriterVersion;
                this.Changes = Changes;
                this.Partitions = Partitions;
            }
        }

        // Immutable input for a snapshot and binlog switch; copying progress belongs to the writer.
        private sealed class SnapshotCheckpoint
        {
            public IDictionary<IVersionedPartition, Optional<Version>> Versions { get; }
            public Version ReaderVersion { get; }
            public String Path { get; }
            public Tuple<UInt64, UInt64> Hashes { get; }
            public Action OnCompleted { get; }

            public SnapshotCheckpoint(IDictionary<IVersionedPartition, Optional<Version>> Versions, Version ReaderVersion, String Path, Tuple<UInt64, UInt64> Hashes, Action OnCompleted)
            {
                var Copy = new Dictionary<IVersionedPartition, Optional<Version>>(Versions);
                this.Versions = new ReadOnlyDictionary<IVersionedPartition, Optional<Version>>(Copy);
                this.ReaderVersion = ReaderVersion;
                this.Path = Path;
                this.Hashes = Hashes;
                this.OnCompleted = OnCompleted;
            }
        }

        [TaggedUnion]
        private sealed class Command
        {
            [Tag] public CommandTag _Tag { get; }
            private readonly Object Value;

            private Command(CommandTag Tag, Object Value)
            {
                _Tag = Tag;
                this.Value = Value;
            }

            public static Command CreateAppend(AppendCommand Value)
            {
                return new Command(CommandTag.Append, Value);
            }

            public static Command CreateAddSnapshotCheckpoint(SnapshotCheckpoint Value)
            {
                return new Command(CommandTag.AddSnapshotCheckpoint, Value);
            }

            public static Command CreateClose(bool DeleteCurrent)
            {
                return new Command(CommandTag.Close, DeleteCurrent);
            }

            public bool OnAppend { get { return _Tag == CommandTag.Append; } }
            public bool OnAddSnapshotCheckpoint { get { return _Tag == CommandTag.AddSnapshotCheckpoint; } }
            public bool OnClose { get { return _Tag == CommandTag.Close; } }

            public AppendCommand Append
            {
                get
                {
                    if (!OnAppend)
                    {
                        throw new InvalidOperationException();
                    }
                    return (AppendCommand)Value;
                }
            }

            public SnapshotCheckpoint AddSnapshotCheckpoint
            {
                get
                {
                    if (!OnAddSnapshotCheckpoint)
                    {
                        throw new InvalidOperationException();
                    }
                    return (SnapshotCheckpoint)Value;
                }
            }

            public bool Close
            {
                get
                {
                    if (!OnClose)
                    {
                        throw new InvalidOperationException();
                    }
                    return (bool)Value;
                }
            }
        }

        private sealed class CommandProcess
        {
            public Command Command { get; }
            public bool Completed { get; set; }

            public CommandProcess(Command Command)
            {
                this.Command = Command;
            }
        }

        private sealed class HistoryEntry
        {
            public RuntimeTransactionSnapshot Snapshot { get; }
            public Byte[] Frame { get; }

            public HistoryEntry(RuntimeTransactionSnapshot Snapshot, Byte[] Frame)
            {
                this.Snapshot = Snapshot;
                this.Frame = Frame;
            }
        }

        // File state shared by the primary log and a secondary log being prepared.
        private sealed class BinaryLogBranchState
        {
            public String Path { get; }
            public Tuple<UInt64, UInt64> Hashes { get; }
            public Version BaseVersion { get; }
            public IWritableSeekableStream Stream { get; set; }
            public bool Dirty { get; set; }
            // Entries are shared between branches; only the ordered lists differ.
            public List<HistoryEntry> History { get; } = new List<HistoryEntry>();

            public BinaryLogBranchState(String Path, Tuple<UInt64, UInt64> Hashes, Version BaseVersion)
            {
                this.Path = Path;
                this.Hashes = Hashes;
                this.BaseVersion = BaseVersion;
            }
        }

        // Owned by Run; callers only share queue and lifecycle coordination.
        private sealed class WriterState
        {
            public BinaryLogBranchState Primary { get; set; }
            public BinaryLogBranchState Secondary { get; set; }
            public SnapshotCheckpoint Checkpoint { get; set; }
            public CommandProcess CheckpointCompletion { get; set; }
            public int CopyCursor { get; set; }
            public CommandProcess CloseCommand { get; set; }
        }

        // Invoked once by the writer thread after cleanup, outside Gate.
        private readonly Action<Exception> FatalError;
        private Exception Error;

        // Gate and Gate protected variables
        private readonly Object Gate = new Object();
        private readonly Thread Worker;
        private readonly AutoResetEvent Wake = new AutoResetEvent(false);
        private readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
        private readonly Queue<CommandProcess> PendingCommands = new Queue<CommandProcess>();
        private readonly List<CommandProcess> RunningCommands = new List<CommandProcess>();
        private bool Disposed;
        private bool WorkerStopped;
        private bool SynchronizationDisposed;

        public BinaryLogManager(String Path, Tuple<UInt64, UInt64> Hashes, Version BaseVersion, Action<Exception> FatalError)
        {
            this.FatalError = FatalError;
            Worker = new Thread(() => Run(Cancellation.Token, Path, Hashes, BaseVersion))
            {
                IsBackground = true,
                Name = "Krustallos binlog"
            };
            Worker.Start();
        }

        public void Append(Version WriterVersion, ChangeRecord[] Changes, IVersionedPartition[] Partitions)
        {
            try
            {
                lock (Gate)
                {
                    if (Error != null || Disposed)
                    {
                        return;
                    }
                    var Payload = new AppendCommand(WriterVersion, Changes, Partitions);
                    var Append = Command.CreateAppend(Payload);
                    PendingCommands.Enqueue(new CommandProcess(Append));
                    Wake.Set();
                }
            }
            catch (Exception ex)
            {
                lock (Gate)
                {
                    if (Error != null || Disposed)
                    {
                        return;
                    }
                    Error = ex;
                    Wake.Set(); // Only the writer thread raises the fatal event.
                }
            }
        }

        public void AddSnapshotCheckpoint(IDictionary<IVersionedPartition, Optional<Version>> Versions, Version ReaderVersion, String NewPath, Tuple<UInt64, UInt64> Hashes, Action OnCompleted)
        {
            var Checkpoint = new SnapshotCheckpoint(Versions, ReaderVersion, NewPath, Hashes, OnCompleted);
            SendAndWait(Command.CreateAddSnapshotCheckpoint(Checkpoint));
        }

        public void Close(bool DeleteCurrent)
        {
            SendAndWait(Command.CreateClose(DeleteCurrent));
            Dispose();
        }

        public void Dispose()
        {
            lock (Gate)
            {
                // The fatal callback runs after the worker stops using its signals.
                if (Thread.CurrentThread == Worker && !WorkerStopped)
                {
                    throw new InvalidOperationException("CannotDisposeOnBinlogWriter");
                }
                if (!Disposed)
                {
                    Disposed = true;
                    Cancellation.Cancel();
                    Wake.Set();
                }
            }
            if (Thread.CurrentThread != Worker)
            {
                Worker.Join();
            }
            lock (Gate)
            {
                if (!SynchronizationDisposed)
                {
                    SynchronizationDisposed = true;
                    Wake.Dispose();
                    Cancellation.Dispose();
                }
            }
        }

        private void SendAndWait(Command Command)
        {
            if (Thread.CurrentThread == Worker)
            {
                throw new InvalidOperationException("CannotWaitOnBinlogWriter");
            }
            var Item = new CommandProcess(Command);
            lock (Gate)
            {
                if (Error != null || Disposed)
                {
                    throw new ObjectDisposedException("BinaryLogManager");
                }

                RunningCommands.Add(Item);
                PendingCommands.Enqueue(Item);
                if (Command.OnClose)
                {
                    Disposed = true;
                }
                Wake.Set();

                while (!Item.Completed && !WorkerStopped)
                {
                    Monitor.Wait(Gate);
                }
                if (!Item.Completed)
                {
                    throw new OperationCanceledException("BinaryLogCommandNotCompleted");
                }
            }
        }

        private void Run(CancellationToken CancellationToken, String Path, Tuple<UInt64, UInt64> Hashes, Version BaseVersion)
        {
            var State = new WriterState
            {
                Primary = new BinaryLogBranchState(Path, Hashes, BaseVersion)
            };
            var Errors = new List<Exception>();
            try
            {
                while (true)
                {
                    CommandProcess Item = null;
                    var Idle = false;
                    lock (Gate)
                    {
                        var ex = Error;
                        if (ex != null)
                        {
                            Errors.Add(ex);
                            break;
                        }
                        if (CancellationToken.IsCancellationRequested)
                        {
                            break;
                        }
                        if (PendingCommands.Count > 0)
                        {
                            Item = PendingCommands.Dequeue();
                        }
                        else
                        {
                            Idle = State.Secondary == null;
                        }
                    }
                    if (Item != null)
                    {
                        Process(State, Item);
                        if (State.CloseCommand != null)
                        {
                            break;
                        }
                    }
                    if (State.Secondary != null)
                    {
                        CopyTwoAndTrySwitch(State);
                    }
                    if (Idle)
                    {
                        if (State.Primary.Stream != null && State.Primary.Dirty)
                        {
                            State.Primary.Stream.Flush();
                            State.Primary.Dirty = false;
                        }
                        Wake.WaitOne(100);
                    }
                }
                if (Errors.Count == 0)
                {
                    // Finish an accepted checkpoint against the transactions already
                    // written. Cancellation leaves pending commands unprocessed.
                    while (State.Secondary != null)
                    {
                        CopyTwoAndTrySwitch(State);
                    }
                    var CloseCommand = State.CloseCommand;
                    if (CloseCommand != null)
                    {
                        if (State.Primary.Stream != null)
                        {
                            var Stream = State.Primary.Stream;
                            State.Primary.Stream = null;
                            Stream.Dispose();
                            if (CloseCommand.Command.Close)
                            {
                                File.Delete(State.Primary.Path);
                            }
                        }
                        lock (Gate)
                        {
                            RunningCommands.Remove(CloseCommand);
                            CloseCommand.Completed = true;
                            Monitor.PulseAll(Gate);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Errors.Add(ex);
            }
            finally
            {
                lock (Gate)
                {
                    // Reject new work before cleanup. Preserve an enqueue failure
                    // as well as any exception raised by the writer itself.
                    Disposed = true;
                }
                var PrimaryStream = State.Primary.Stream;
                State.Primary.Stream = null;
                var SecondaryStream = State.Secondary == null ? null : State.Secondary.Stream;
                if (State.Secondary != null)
                {
                    State.Secondary.Stream = null;
                }
                try
                {
                    if (PrimaryStream != null)
                    {
                        PrimaryStream.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    Errors.Add(ex);
                }
                try
                {
                    if (SecondaryStream != null)
                    {
                        SecondaryStream.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    Errors.Add(ex);
                }
                lock (Gate)
                {
                    PendingCommands.Clear();
                    // Commands that did not finish remain incomplete. Their
                    // callers observe interruption. Failures go only to FatalError.
                    RunningCommands.Clear();
                    WorkerStopped = true;
                    Monitor.PulseAll(Gate);
                }
            }

            {
                Exception ex = null;
                if (Errors.Count == 1)
                {
                    ex = Errors[0];
                }
                else if (Errors.Count > 1)
                {
                    ex = new AggregateException(Errors);
                }
                if (ex != null)
                {
                    FatalError(ex);
                }
            }
        }

        private void Process(WriterState State, CommandProcess Item)
        {
            var Command = Item.Command;
            if (Command.OnAppend)
            {
                var Append = Command.Append;
                var WriterVersion = Append.WriterVersion;
                var Changes = Append.Changes;
                var Partitions = Append.Partitions;
                // Validation and encoding run on the writer thread. Failure is fatal,
                // not a recoverable exception or rollback of the committing transaction.
                if (Changes == null)
                {
                    throw new InvalidOperationException("MissingTransactionLogChanges");
                }
                if (Partitions == null || Partitions.Length != Changes.Length || Partitions.Any(Partition => Partition == null))
                {
                    throw new InvalidOperationException("InvalidTransactionPartitions");
                }
                var Distance = WriterVersion - State.Primary.BaseVersion;
                if (Math.Abs(Distance) >= Version.WindowSize)
                {
                    throw new InvalidOperationException("UnsafeBinlogVersionRange");
                }
                if (Changes.All(c => c.Payload.Length == 0))
                {
                    return;
                }
                // Retain wire bytes and snapshot metadata without duplicating change payloads.
                var Transaction = new TransactionInfo(WriterVersion, Changes);
                var Frame = BinaryLogFormat.SerializeTransaction(Transaction);
                var Snapshot = new RuntimeTransactionSnapshot(WriterVersion, Partitions);
                var HistoryEntry = new HistoryEntry(Snapshot, Frame);
                if (State.Primary.Stream == null)
                {
                    // Attach before writing the header so Run owns cleanup on failure.
                    State.Primary.Stream = Streams.CreateNewWritable(State.Primary.Path);
                    BinaryLogFormat.WriteHeader(State.Primary.Stream, State.Primary.Hashes.Item1, State.Primary.Hashes.Item2);
                }
                BinaryLogFormat.WriteCountedBytes(State.Primary.Stream, Frame);
                State.Primary.Dirty = true;
                State.Primary.History.Add(HistoryEntry);
            }
            else if (Command.OnAddSnapshotCheckpoint)
            {
                if (State.Secondary != null)
                {
                    throw new InvalidOperationException("ConcurrentBinlogCheckpoint");
                }
                State.Checkpoint = Command.AddSnapshotCheckpoint;
                State.CheckpointCompletion = Item;
                State.CopyCursor = 0;
                State.Secondary = new BinaryLogBranchState(State.Checkpoint.Path, State.Checkpoint.Hashes, State.Checkpoint.ReaderVersion);
            }
            else if (Command.OnClose)
            {
                State.CloseCommand = Item;
            }
            else
            {
                throw new InvalidOperationException("UnknownBinlogCommand");
            }
        }

        private void CopyTwoAndTrySwitch(WriterState State)
        {
            var Primary = State.Primary;
            var Secondary = State.Secondary;
            for (var k = 0; k < 2 && State.CopyCursor < Primary.History.Count; k += 1)
            {
                var HistoryEntry = Primary.History[State.CopyCursor];
                State.CopyCursor += 1;
                if (HistoryEntry.Snapshot.IsInSnapshot(State.Checkpoint.Versions))
                {
                    continue;
                }
                if (Secondary.Stream == null)
                {
                    // Attach before writing the header so Run owns cleanup on failure.
                    Secondary.Stream = Streams.CreateNewWritable(Secondary.Path);
                    BinaryLogFormat.WriteHeader(Secondary.Stream, Secondary.Hashes.Item1, Secondary.Hashes.Item2);
                }
                var Frame = HistoryEntry.Frame;
                BinaryLogFormat.WriteCountedBytes(Secondary.Stream, Frame);
                Secondary.Dirty = true;
                Secondary.History.Add(HistoryEntry);
            }
            if (State.CopyCursor != Primary.History.Count)
            {
                return;
            }
            if (Primary.Stream != null && Primary.Dirty)
            {
                Primary.Stream.Flush();
                Primary.Dirty = false;
            }
            if (Secondary.Stream != null && Secondary.Dirty)
            {
                Secondary.Stream.Flush();
                Secondary.Dirty = false;
            }
            State.Checkpoint.OnCompleted();
            if (Primary.Stream != null)
            {
                var Stream = Primary.Stream;
                Primary.Stream = null;
                Stream.Dispose();
                File.Delete(Primary.Path);
            }
            State.Primary = Secondary;
            State.Secondary = null;
            State.Checkpoint = null;
            var Completion = State.CheckpointCompletion;
            State.CheckpointCompletion = null;
            State.CopyCursor = 0;
            lock (Gate)
            {
                RunningCommands.Remove(Completion);
                Completion.Completed = true;
                Monitor.PulseAll(Gate);
            }
        }

    }
}

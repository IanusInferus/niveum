# Krustallos design

Krustallos is an in-process transactional memory database. Its core stores
arbitrary immutable partition states. Transaction operates on immutable sorted
dictionaries, which represent tables and indexes in generated relational data access. MVCC supports concurrent
snapshot readers, while pessimistic application locks and commit-time partition
locks coordinate writes. Snapshots and binary logs provide local persistence.

## Components and ownership

| Component | Responsibility |
| --- | --- |
| `Instance` | Allocate reader/writer versions, track pending writers and reader pins, publish commits, reclaim old versions, use a supplied serializer registry, and enqueue transaction logs |
| `Transaction` | Hold a reader view, stage dictionary transformations, provide read-your-writes, lock/apply changes, and roll back failed commits |
| `VersionedStore<T>` | Identify a store by its string-component path, allocate partitions |
| `Partition<T>` | Map writer versions to immutable states and select a state for a reader view |
| `IImmutableSortedDictionary<TKey, TValue>` | Common read/mutation API for ordinary and tracking dictionaries |
| `ImmutableSortedDictionary<TKey, TValue>` | Persistent ordered AVL tree with key ranges, counts, and positional access |
| `TrackingImmutableSortedDictionary<TKey, TValue>` | Immutable values and per-key change trees scoped to a committing transaction |
| `Key` and `KeyComparer` | Composite index keys, column ordering, and prefix-range sentinels |
| `SequenceInt32` and `SequenceInt64` | Concurrent identity allocation and advancement past known values |
| Generated `KrustallosData` | Contain typed index stores and identity sequences |
| Generated `KrustallosDataSerializerRegister` | Register typed serialization and replay functions for those stores |
| Generated `KrustallosDataAccess` | Implement schema queries, maintain indexes, clone records, and load/save snapshots |
| File provider | Own database lifetime, startup recovery, periodic snapshots, backups, and shutdown |

An instance and its stores are shared across connections. Each data access object
owns a transaction and its application lock scope. Transactions and data access
objects are single-threaded units of work; shared instances, partitions, sequences,
and application lock infrastructure provide the required synchronization.

Store paths must uniquely identify stores within an instance. The transaction
groups writes by path, then partition index, so two independent stores must not
reuse a path. Store paths, key columns, stored records, and custom comparer state
must remain unchanged while published states reference them.

## Immutable indexes and keys

The dictionary is an AVL tree. Nodes retain key, value, left/right children,
subtree count, and height. An update creates a new root and copies affected paths;
unchanged subtrees are shared with previous roots. Insertion and deletion rebalance
the tree. Replacing a value preserves its shape.

Point operations and positional lookup follow tree paths. Stored subtree counts
support range counts and rank-based pagination. Range enumeration visits keys in
comparer order; reversed enumeration and descending column comparers support
reverse ordering. Retaining a root gives a stable enumeration while other
transactions publish different roots.

Tree immutability does not make a mutable value object immutable. Generated data
access clones records at the boundary, including binary collections, to keep
caller mutations out of stored states. Custom users must provide equivalent
ownership discipline. Modifying an existing value in place is not supported.

Generated stores use `IImmutableSortedDictionary<TKey, TValue>`. Ordinary
dictionaries implement that interface while retaining concrete return types for
existing callers. During a logged commit, the transaction wraps the current
values in `TrackingImmutableSortedDictionary<TKey, TValue>`.

The tracking dictionary has two immutable sorted trees using the same key
comparison functor, exposed through the read-only `Compare` property. `Values`
contains current records, and `Changes` maps touched keys to
`Optional<TValue>`. `Some` means put the final record; `None` means remove the key.
It also holds a `Cleared` flag and a reference to the original values tree. The
original reference permits cancellation of net changes without copying records
or comparing whole trees.

Mutations update values and journal together and return a new tracking dictionary.
Repeated writes to one key coalesce. Restoring an original value uses
`EqualityComparer<TValue>.Default` to cancel its entry; inserting then removing a
previously absent key cancels too. `RemoveAll()` resets the journal and records a
clear when the original dictionary was nonempty. Later puts follow that clear.
Discarded branches and failed mutations cannot alter the returned branch's journal.

Change capture performs key lookups and tree updates only for touched keys. It
does not traverse a before/after tree difference. If a transformation explicitly
returns a fresh ordinary dictionary, the serializer writes it as a full replacement
(clear followed by puts), without comparing it with an older root.

`Key` holds an ordered array of column values. `KeyComparer` uses one comparer per
column and compares columns lexicographically. `KeyCondition.Min` and
`KeyCondition.Max` bound unspecified suffix columns for prefix searches. For
example, a two-column `(Id, Name)` index can select one Id's records between
`(Id, Min)` and `(Id, Max)`. Keys must have the configured number of columns.

`ConcurrentComparer` constructs reusable comparison delegates. Strings use
ordinal ordering; enums are compared through their underlying representation;
optional and enumerable values use element comparisons. Custom comparers must
provide a stable total ordering and be safe for concurrent use.

## Stores, partitions, and generated query selection

A `VersionedStore<T>` has a fixed positive partition count and an allocator for
its empty state. The core does not require `T` to be a dictionary. The same
transaction API can coordinate several different store types.

Generated relational code creates stores for the primary key, unique keys, and
non-unique keys. Non-unique index keys are extended with missing primary-key
columns so every dictionary entry has a unique key. A row change updates every
affected index within the same transaction.

The generator selects an index whose leading columns satisfy a query's equality
conditions and whose following columns satisfy its requested ordering. Queries
use bounded ranges, range counts, or positional ranges on that index. An index
that cannot satisfy the schema's query requirements causes generation to fail.

Eligible indexes whose first column is `Int` can be partitioned using the leading
value modulo the configured partition count. Keys must produce valid nonnegative
partition indexes; the generated code uses `%` directly. Other indexes use one
partition. The generator also disables partitioning when a query requires a
global ordered scan that cannot be supplied by partition concatenation. Queries
that span eligible partitions enumerate those partitions or sum their counts.
Partition layout must match during snapshot/log recovery.

## MVCC reader views and version lifetime

`Instance` allocates writer versions independently of commit completion. A
transaction lazily takes a reader version and a reference to the pending-writer
set. Partition reads select the newest state at or below that reader version,
excluding versions in the captured pending set. A partition without a visible
entry returns its allocated empty state.

Writer versions can commit out of allocation order. For example, writer 10 can
remain pending while writer 11 commits. A reader at version 11 must still exclude
writer 10. Its captured pending set continues excluding that writer even if the
writer later commits. A reader version alone is therefore insufficient to
describe a view.

Reader views pin their version and pending-writer references until completion or
disposal. `Instance` uses reader counts, writer references, and modified-partition
sets to reclaim old versions. Partition reclamation retains the predecessor state
needed at the reclamation boundary, as well as newer states. Keeping a reader or
snapshot alive can retain old roots and increase memory use.

`Version` is a wrapping representation, not an unbounded counter. Its index space
is `2^30`, and comparisons require a distance smaller than `2^28`. Comparisons
outside the safe window throw. Applications must not hold reader views across an
unsafe number of writes; binlog retention checks the same constraint and treats
its violation as fatal.

## Transactions and pessimistic locking

`CheckReaderVersioned` reads a partition through the transaction's reader view.
After a partition has staged changes, reads of that partition use its staged
state, providing read-your-writes.

`UpdateVersioned` accepts a transformation from one partition state to another.
It evaluates the transformation to form the staged reader view and evaluates it
again during commit against the latest partition state. Transformations must be
repeatable and free of externally visible side effects. Allocate identities and
capture immutable input records before constructing transformations.

Commit follows this sequence:

1. Lock every changed partition, in ordinal store-path order and increasing
   partition-index order.
2. Allocate a writer version.
3. Process each partition in the same order: get its latest state, wrap it once
   when logging is enabled, apply that partition's transformations in staging
   order, serialize the final journal before unwrapping, and store the final plain
   state once. Tracking wrappers and intermediate transform results are never
   installed in the partition's version map.
4. Call `Instance.CommitWriterVersion` to enqueue the complete transaction and
   publish its version.
5. Release partition locks and return reader/pending-writer references.

Each partition holds a typed list of transformations. Composition runs iteratively,
so large batches do not build recursive delegate chains. The staged reader state
is still updated immediately after each `UpdateVersioned` call. If a later
partition transformation or serialization fails, earlier partition writes are
rolled back together.

Failed application of transformations removes every tentative partition version
and reverts the writer allocation's pending state. Disposal without commit does
not publish staged changes. Treat a transaction as one unit of work and dispose
it after commit or abandonment.

Commit-time locks protect state application. Application-level pessimistic locks
protect decisions made before commit: which rows exist, which rows a predicate
selects, and which values were read before computing a write. Generated `Lock`
queries call the supplied `ITransactionLock`. Services must acquire the predicate
locks required by their operations and keep them until completion or disposal.

The example's `TransactionLock` tracks hierarchical lock paths and reentrant
requests over a shared `CascadeLock`. It enforces acquisition order and rejects
conflicting parent/child scope changes within a transaction. These predicate
locks and the core's partition monitors serve different scopes.

Snapshot isolation alone does not prevent write skew: two transactions can read
overlapping data and write disjoint partitions. Additional predicate locks are
required when those decisions must be serialized. The constructor accepts
`IsolationLevel.Snapshot` and lower isolation requests using the snapshot model;
`Serializable` is not implemented as an automatic stronger mode.

## Identity sequences

Sequences use interlocked operations to allocate values concurrently.
`SkipPass(KnownValue)` advances a sequence past an observed value without moving
it backward. Generated inserts assign identities before staging index changes;
snapshot loading and log replay advance sequences from recovered records.

Identity allocation is not rolled back with a transaction, so gaps are expected.
The snapshot stores rows rather than a separate allocation history. Sequence
state is reconstructed from recovered values; it does not guarantee that every
previously allocated or deleted identity remains reserved across restarts.

## Snapshot representation

Generated snapshot saving serializes each entity once through its primary index.
Loading reconstructs all indexes and advances identity sequences. Initial states
are installed at runtime version zero; MVCC history is not part of the snapshot.

The snapshot has this little-endian layout:

| Field | Encoding |
| --- | --- |
| Magic | Eight ASCII bytes, `KRUSDATA` |
| Generated schema identifier | UInt64 |
| Serialized schema length | Int64 |
| Serialized schema | Opaque bytes preserved without deserialization |
| Serialized data length | Int64 |
| Serialized data | For each entity in schema order: Int32 row count, followed by binary records |

`Load(Path)` and `Load(Stream)` return the raw schema bytes. `Save(Path, SchemaBytes)`
and `Save(Stream, SchemaBytes)` accept those bytes unchanged. The provider preserves
them across checkpoints and emergency snapshots; it does not deserialize the schema.
`SchemaLength` must be positive, fit in a byte array, and remain inside the file.
The loader checks the generated schema identifier, data length, row counts, and
consumed section lengths. Record reads are bounded by the data section.
The writer patches the data length after serialization, requiring a seekable
output. Snapshot saving uses a pinned reader view so concurrent commits do not
change its selected contents. The file provider adds the version-boundary
collection and installation protocol described below.

## Binary logging defaults

The file-backed Mail example enables binary logging automatically. Existing
connection strings such as `File=Mail.kd` continue to work. The in-memory provider
is unchanged. Handwritten data access methods continue to call
`Transaction.UpdateVersioned` without additional logging calls.

Only one instance/process may write a database path. This includes connections
using different strings or aliases for the same file. Exclusive ownership is an
application requirement; the connection pool does not enforce it across paths,
connection strings, or processes.

## Binlog files and recovery

Each snapshot has one append-only binlog stream, named
`Mail.kd.{yyyyMMddHHmmss}-{readerversion}.binlog`. Times are UTC. A file is created
only when a transaction changes data. Empty dictionary deltas do not create a
file. Timestamp/name reuse waits for the next available second.

Startup reads the snapshot's existing generated schema identifier, which is
already a schema hash, and hashes only the serialized data region using FNV-1a
64-bit. Serialized schema bytes are skipped; length fields are excluded from the
data hash. The snapshot format remains `KRUSDATA`, and Load checks its generated
schema identifier against the current schema.

Matching binlog filenames are inspected by modification time, newest first;
equal times use filename descending as a deterministic tie-breaker. The first
stream whose schema identifier and data hash match is selected. Older streams are
not merged.
Each complete transaction is validated by CRC32 before any of its partition
changes are installed. An incomplete frame, invalid frame length, or bad CRC
ends recovery at that point, emits a warning, and permits startup to continue.
Malformed payloads with valid CRCs, unknown stores, and incompatible partition
layouts are errors. Recovery never scans forward past a bad transaction.

If transactions were recovered, a new snapshot is installed before connections
are returned to the application. Recovered data starts a new runtime MVCC epoch;
historical on-disk writer versions are not mixed with new runtime versions.

Startup refuses a database with `.new` or `.old` artifacts from an interrupted
snapshot operation. Preserve the database, these artifacts, and associated logs
for operator inspection and manual recovery. They are not automatically deleted.

## Transaction capture and snapshot switching

Generated `KrustallosData` contains only stores, sequences, and their initialization.
`KrustallosDataSerializerRegister.RegisterSerializers(Registry, Data)` registers
serialization and replay functions for every index in the supplied
`ChangeSerializerRegistry`. It can also register data for offline replay without an
instance. The provider creates the data container and registry, registers the
serializers, then constructs `new Instance(Log, Registry)`. Generated data access
constructors use the configured instance without registering serializers.
Pools and instance lifetime are managed by handwritten example providers rather
than generated code. The TestCSharp provider caches an in-memory instance per
connection string using `new Instance(null, null)`; it needs no serializers.
The Mail file-backed pool uses the public `KrustallosDataAccess.Hash` constant
directly for its schema identifier.
Snapshot version capture belongs to `KrustallosDataAccess` and uses its transaction. Repeated registration
of the same store is safe, including concurrent connection creation. A different store cannot reuse a registered path.
The transaction receives that registry from its instance; stores contain no serializer.

`ChangeSerializer` serializes complete records for puts and only index keys for
removals. Generated key functions serialize each column using its schema type and column order,
including composite and optional keys. Changes come directly from each returned
tracking dictionary's journal. All touched partitions remain in the transaction, even if one partition
has an empty delta. Transactions with no changes at all need no binlog frame.

Changes are captured from the actual state transformed during commit. A complete
transaction is queued from `Instance.CommitWriterVersion` while partition locks
remain held. One binlog thread owns the files and retains serialized transactions
in memory. It does not retain historical dictionary roots.

Persisted changes and snapshot metadata have separate types. `ChangeRecord`
contains the store path, partition index/count, and payload bytes; `TransactionInfo`
contains the writer version and those changes. Neither type contains live partition
references. Their constructors require all fields. `RuntimeTransactionSnapshot`
contains only the writer version and all touched live partitions, including those
with empty payloads, for all-or-none snapshot filtering. `ITransactionLog.Append`
receives changes and partition identities separately. The writer retains the
snapshot metadata and serialized bytes, without retaining another copy of change
payload objects. Recovery constructs only the persisted types and resolves stores
through the registry.


`Append` queues transaction data without throwing into the committing transaction.
The writer thread synchronously validates versions, encodes frames, and writes
files. The queue contains explicit append/checkpoint/close commands rather
than delegates. Checkpoint and close callers wait synchronously for command
completion. `CommandProcess` carries no exception: a command that cannot finish
interrupts its waiting caller with `OperationCanceledException`. Processing and
cleanup exceptions are reported together only through `FatalError`.
`Close` processes queued commands before stopping. Disposal cancels the worker
without processing pending commands; an active checkpoint finishes against the
transactions already written. Idle iterations flush dirty primary and secondary
streams only. On a fatal error, the binlog manager marks itself failed
and rejects further work before notifying its owner. `StorageManager` only calls
`Dispose` on the failed manager, then invokes its constructor-supplied `FatalError`
callback so the host can stop sockets and other resources. The host callback must
return so storage can attempt the emergency snapshot; process shutdown belongs to the host.
The callback must not throw. Exception logging belongs to the host; emergency-save
exceptions are also reported through `FatalError`. Recovery messages are passed
to the optional `Warning` callback. The Mail provider and its pool expose `FatalError` and `Warning` events.
`DataAccessManager` subscribes constructor-supplied callbacks before creating any
connections. The console program prints notifications and returns on a fatal
error, including while waiting for input. Disposal
from the writer's fatal callback returns without joining that same thread;
all file handles have already been closed and recovery files are preserved.
The worker collects processing and cleanup exceptions before notifying the host
once, and then returns. It does not require the host to terminate.

Snapshot generation pins a read-only transaction and collects the selected version
of every store partition, including secondary indexes. The snapshot stays pinned
until switching finishes. `BeginTrackSnapshotVersions()` starts collection into a
private dictionary; it does not acquire a reader view. The first partition read
acquires the view lazily, and later reads reuse it.
`EndTrackSnapshotVersions()` transfers that dictionary to the
caller and clears the transaction's reference, without releasing its pinned reader
view. Generated snapshot capture brackets partition reads with these methods.
A logged transaction is either included in every touched
partition or excluded from every touched partition. Mixed inclusion, a missing
partition boundary, or an unsafe MVCC version comparison range is fatal.

While `.new` is written, the worker continues appending to the old log. Once `.new`
is closed and its schema identifier and data hash are known, the worker checks up to two retained
transactions per one queued transaction written to the old file, skips those
included in the snapshot, and copies the others to the new file. Once both files
reach the same processed transaction boundary,
the worker flushes their buffers, installs `.new`, switches to the new stream,
and closes/deletes the superseded runtime log. Incoming queued transactions then
continue in the new stream. No persistent LSN is used.

The `.new` writer requires explicit completion. Disposing it after an exception
does not publish a partial snapshot. Installation renames the previous database
to `.old`, renames `.new` to the database, preserves any required backup, then
removes `.old`. The new log must catch up before installation begins.

`BackupInterval` defaults to 300 seconds and schedules snapshots. Only one snapshot
runs per instance; concurrent requests coalesce into one pending request. Pending
work starts immediately after completion, so sustained requests can cause
continuous snapshots.

## Failure, shutdown, and backups

Commits enqueue records asynchronously and do not wait for disk writes or flushes.
Recently acknowledged transactions can be lost after failure. Periodic buffer
flushes do not provide a multi-machine durability guarantee.

Any local persistence I/O failure is fatal. The constructor-supplied `FatalError` callback is invoked
by the binlog writer thread, outside its queue lock, for validation, encoding, or
I/O failures. A fatal binlog error does not
roll back an in-memory commit or throw from `Append`. No further log data is
accepted after failure; the host decides how to handle the notification.

Storage attempts a separate `.emergency.{timestamp}` snapshot after notifying
the host of a fatal persistence failure. It does not terminate the process.
Existing recovery files are preserved.
Emergency snapshots are intended for manual recovery and are not automatically
installed.

Before disposing the provider, the host must take the service offline, close its
sockets, and drain request handlers and background database writers. Disposal
stops snapshot scheduling, waits for the running snapshot, writes a final snapshot,
then closes/deletes the active binlog. A failed save does not delete that log.

`BackupDir` defaults to `<database path>.backup` and is created at startup.
Every replaced snapshot is archived there. When replacing the snapshot loaded at
boot, its discovered binlogs move with it. Archived binlog names are rebased onto
the archived snapshot filename so the same recovery matching rule works for
manual restores. `MaxBackupCount` removes snapshot/log sets together; set it to
`0` to retain no backups. The default `-1` retains all backups. Ordinary runtime
logs are deleted after a successful switch.

## Other stores and generation

Applications register change serialization functions through
`Registry.Register(Store, Serialize, Deserialize)`, then pass the registry to
`new Instance(Log, Registry)`. The registry and storage primitives remain generic,
but Transaction's read and write APIs accept only
`VersionedStore<IImmutableSortedDictionary<TKey, TValue>>`. The function types
are `Func<T, Byte[]>` and `Func<T, Byte[], T>`; the latter receives the current
partition state and a payload and returns the restored state. A full-state
serializer can simply serialize the final value. The registry is created and
configured externally; the instance retains the supplied registry and passes it
to transactions. A store does not carry persistence configuration. Re-registering the
same store preserves its first binding. Store identity selects the serializer at
commit time; the store path selects it during offline replay.

`Transaction.UpdateVersioned<TKey, TValue>` handles dictionary tracking directly.
During a logged commit it wraps the latest values in a fresh
`TrackingImmutableSortedDictionary<TKey, TValue>`, applies the staged transformations,
serializes the returned journal, and publishes its plain `Values` tree. A returned
ordinary dictionary is serialized as a complete replacement. The journal belongs
to the returned immutable value, so discarded branches cannot contaminate a commit.
Unlogged transactions apply transformations without allocating a tracking wrapper.

`UpdateVersioned<TKey, TValue>` and `CheckReaderVersioned<TKey, TValue, TRet>`
require dictionary states. There is no arbitrary whole-value transaction overload,
so explicit generic arguments and generic forwarding methods cannot silently
bypass tracking. Wrap, transform, serialize, and unwrap are handled directly for
these dictionaries. A transformer can still return a fresh ordinary dictionary;
that result is serialized as a complete replacement. `VersionedStore<T>` itself
remains generic for storage operations outside Transaction.

Register every store and capture all its partition boundaries in a pinned
snapshot. Writes to an unregistered store are rejected when logging is enabled.
Pass the transaction log and configured registry to `new Instance(Log, Registry)`
before accepting transactions. A logged instance requires a non-null registry;
`new Instance(null, null)` creates an instance without logging or serializers.
The instance does not create or register serializers. Transactions use its
read-only `Registry` property; the caller retains the registry for offline replay. Direct partition mutation is reserved for initialization
and offline replay.

Generated data access uses a static `BinaryTranslator` generated by
`Src/NiveumObject/Generator/CSharp/CSharpBinary.cs` with `WithFirefly = false`.
It lives in the entity namespace's `KrustallosBinary` namespace and includes its
own byte streams. Record and composite-key functions use the generated typed
methods, with no runtime serializer, reflection, `Firefly.Mapping`, or
`Firefly.Mapping.Binary` in either the snapshot or binlog serialization path.
Readers require complete consumption of each binlog record/key payload. Snapshot
stream adapters, binlog file handles, framing, and dictionary-change payloads use
`Firefly.Streaming`. Transaction parsing uses a bounded stream that excludes the
frame CRC bytes.

Snapshot layout and record encodings remain compatible with the previous
`KrustallosSerializer`. Boolean true is written as `FF`; readers also accept `01`
from legacy snapshots. False remains `00`. Tests load a captured legacy snapshot
and check that rewriting changes only its true Boolean byte from `01` to `FF`.
Existing
database generation and migration tools can continue to use the embedded schema
and the same `KRUSDATA` layout. The generated load/save C# signatures change:
serializer arguments and the typed schema result are replaced by raw schema bytes.

Registration and snapshot capture are defined in
`Src/NiveumRelation/Generator/CSharp/CSharpKrustallos.tree` and its companion
generator implementation. Regenerate the template implementation with Nivea, then
rebuild RelationSchemaManipulator and regenerate the database examples. Do not
edit generated data access files directly. Projects linking Krustallos source
files must also include `BinaryLog.cs`, `BinaryLogManager.cs`, `BinaryLogRecovery.cs`, `ChangeSerializerRegistry.cs`,
`ChangeSerializer.cs`, `IImmutableSortedDictionary.cs`, and
`TrackingImmutableSortedDictionary.cs`.

## Binary format version 1

A matching binlog with an unsupported format version is rejected rather than
decoded with the wrong payload layout.

All integers are little-endian. The header is 28 bytes:

| Field | Encoding |
| --- | --- |
| Magic | Eight ASCII bytes, `KRUSBLOG` |
| Format version | Int32, `1` |
| Schema identifier | UInt64, copied from the snapshot's generated schema identifier |
| Data hash | UInt64, FNV-1a of serialized data bytes |

`SerializeTransaction` returns transaction bytes followed by their CRC.
`BinaryLogManager` uses `WriteCountedBytes` for both active-log and branch writes;
`ReadTransaction` uses `ReadCountedBytes` after validating the count. There is one
length prefix, which is excluded from both its own count and the CRC. This updates
the unreleased version-1 framing; snapshots and record/key payloads are unchanged.

Each transaction frame contains:

| Field | Encoding |
| --- | --- |
| Counted transaction length | Int32, byte count after this field, including the trailing CRC |
| Writer version | Int32, Krustallos wrapping version representation |
| Partition count | Positive Int32 |
| Partition changes | Repeated structure below |
| CRC32 | UInt32, IEEE CRC32 of transaction bytes from writer version through partition changes |

Each partition change contains these fields in order:

| Field | Encoding |
| --- | --- |
| Store path component count | Int32, from 1 to 64 |
| Store path components | Repeat the component structure below for the specified count |
| Configured partition count | Positive Int32, must match the registered store |
| Partition index | Int32, zero-based and less than the configured partition count |
| Payload length | Nonnegative Int32, number of serializer payload bytes |
| Payload | Exactly the specified number of bytes; serializer-defined |

Each store path component contains:

| Field | Encoding |
| --- | --- |
| Component byte length | Nonnegative Int32, number of UTF-8 bytes |
| Component bytes | Exactly the specified number of bytes, encoded as UTF-8 |

Frames are bounded to 1 GiB. All lengths must fit within the enclosing frame.

Generated dictionary payloads are sequences of operations:

| Operation | Opcode (Byte) | Following fields | Effect |
| --- | --- | --- | --- |
| Put | `0` | Int32 record byte length, followed by the full binary record | Insert or replace the record at its reconstructed key |
| Remove | `1` | Int32 key byte length, followed by the serialized index key | Remove the record at that key |
| Clear | `2` | None | Remove all records from the partition |

Record and key byte lengths are nonnegative and must fit within the enclosing
payload. Key bytes contain the schema-defined serialization of each index column
in order; column types and count come from the generated functions.
Empty payloads are allowed for touched partitions with no net change.

## File storage integration

`StorageManager` owns loading and binlog recovery, periodic snapshots, snapshot
replacement, binlog switching, backup retention, and shutdown saving. Providers
register their stores in a `ChangeSerializerRegistry` and supply two callbacks:
load the snapshot into the supplied `Instance`, and create an `IDataSnapshot`.
The storage exposes that same `Instance` for normal data-access connections.
Snapshot saving returns the schema identifier and a data hash computed as records
are written. Storage uses that result for the binlog header without rereading
the new file; startup calculates the hash from the existing snapshot for recovery
matching. Length patches and schema bytes are excluded from the data hash.

An `IDataSnapshot` supplies the reader version, every captured partition
boundary, and a save method. It must keep those immutable states pinned until
`Dispose`; storage retains it until the new snapshot is installed and the binlog
switch finishes. The Mail provider demonstrates adapting generated data access
without putting generated database types into the storage implementation.

Connection-string options (`File`, `BackupDir`, `MaxBackupCount`, and
`BackupInterval`) retain their existing meanings. `Save()` requests a checkpoint;
overlapping requests are coalesced. Close service sockets and drain transactions
before disposing storage, which saves the final snapshot and deletes its binlog.

## Tests

Run `dotnet run --project Src/Krustallos.Tests/Krustallos.Tests.csproj` from the
repository root. The test project builds the generator and generates Mail example
sources into its intermediate directory. It covers legacy snapshot byte compatibility,
opaque schema preservation, invalid section lengths, primitive encodings,
MVCC preconditions, rollback,
all-or-none snapshot filtering, efficient record changes, CRC/truncated tails,
log selection, concurrent checkpoint catch-up, identity/index replay, snapshot
request coalescing, and recovery after a separate writer process exits without
saving its snapshot.

Run `dotnet run --project Src/Krustallos.Tests/Krustallos.Tests.csproj -c Release -- --stress`
for three multiwriter stress rounds. Each round uses eight dedicated writer
threads, eight partitions per store, 80,000 transactions updating two stores, and
20 concurrent checkpoint switches. Replay checks final partition contents, the
exact transaction count after the last snapshot boundary, transaction uniqueness,
and commit ordering within each partition.
Each round also exercises eight writers updating a shared tracking dictionary
with 16,000 transactions and five checkpoint switches, checking replay counts,
contents, and removal of journals from published partition states.

# MVCC key tracking

This benchmark isolates `KeyList<int>` from the storage tree, logging and conflict
checks. It includes both collecting the keys and taking a sorted, distinct copy
for commit. It links the production source directly so it needs no public API or
friend assembly.

## Running the comparison

Run from the ZoneTree root with the .NET 11 SDK. The optional source override
allows the same driver to measure the implementation before batch support.
For that version the extension method loops over `Add`, as `WriteMany` did.

```bash
mkdir -p .tmp
git show 0752132:src/ZoneTree/Transactional/Conflicts/KeyList.cs > .tmp/original.cs
DOTNET_TieredCompilation=0 dotnet run -c Release --project benchmarks/transaction-keys \
  -p:KeyListSource="$PWD/.tmp/original.cs"
DOTNET_TieredCompilation=0 dotnet run -c Release --project benchmarks/transaction-keys
```

The driver generates input outside the timed interval, warms up each case, then
reports medians of seven samples. Small samples repeat whole transactions to
process roughly 200,000 keys. Timings are per transaction in microseconds.
`add_us` includes constructing the list and any intermediate compactions.
`finish_us` covers `ToDistinctArray`. The median total may differ from the sum
of the medians. Allocations use `GC.GetTotalAllocatedBytes(true)` across all
threads, including parallel sorts. Each sample checks its last result against
an independently sorted set.

Point cases use individual calls. Batches contain up to 4,096 keys. Random
input is a fixed shuffle of unique keys. The duplicate case reduces those keys
modulo 32. The interleaved case adds the same unrelated low key before each
ascending batch, in addition to the stated key count.

## What changed

Previously one duplicate or inversion could cause a full sort at the next
doubling. Compaction copied the list into an array, sometimes allocated a
parallel merge buffer, resized the array if there were duplicates, then copied
it into an exactly sized list. The very next append could grow that list again.
Extraction could repeat the sort, including after a conflict on the way to
rollback.

A batch now grows the list once if needed and checks the threshold once. For
large unordered lists, compaction extends the verified increasing prefix by
swapping the keys that fit into place. It sorts only the displaced keys, and
only if they are out of order. Merging from the end leaves the unread prefix
intact. The list retains its capacity and the commit still owns a separate
array. The largest batch must fit in the list before duplicate removal, which
can retain more capacity for a single very large batch of repeated keys.

Keeping the sorted prefix changes how much work reaches the parallel sorter.
The first version retained the minimum run of 32,768 keys. Northwind's median
grew from 1,332 to 1,362 ms over nine rounds despite lower allocation. A
smaller run of 8,192 lets more threads share the remaining sort. The
trade-off is an extra merge buffer and worker scheduling for unordered tails
between 16,384 and 65,535 keys on multicore machines. A lone `TryAdd` also
no longer searches for its own key on exit. It pulses the monitor only if a
caller has waited since the previous pulse. The lock still guards the list
of concurrent adds and the check before each wait.

## Key list results

[All cases](results.csv) include separate append and extraction medians.
In separate runs, counters recorded one sort per unordered input passed to
the sorter, including small in-place sorts. Parallel partitions of the same
input count as one sort. The key totals include repeat visits.
For two million ascending keys interleaved with 489 point writes, the old
implementation sorted 4,087,656 key positions across nine sorts. The new
one checked order and merged, with zero sorts.

| Keys | Input | Before (µs) | After (µs) | Before (bytes) | After (bytes) |
| ---: | --- | ---: | ---: | ---: | ---: |
| 1 | point | 0.039 | 0.039 | 144 | 144 |
| 16 | point | 0.118 | 0.107 | 344 | 344 |
| 16 | random-point | 0.153 | 0.133 | 384 | 344 |
| 170,000 | interleaved | 3,689.5 | 973.8 | 7,724,264 | 2,762,168 |
| 2,000,000 | point | 8,304.9 | 7,564.3 | 24,778,040 | 24,777,776 |
| 2,000,000 | random-point | 74,987.7 | 61,263.1 | 57,741,376 | 40,783,176 |
| 2,000,000 | ascending | 7,502.0 | 7,519.2 | 24,778,016 | 24,761,168 |
| 2,000,000 | descending | 30,294.2 | 20,641.8 | 57,739,880 | 40,762,624 |
| 2,000,000 | random | 70,601.6 | 60,811.4 | 57,740,920 | 40,766,504 |
| 2,000,000 | duplicates | 69,621.8 | 40,078.3 | 58,500,696 | 8,080,704 |
| 2,000,000 | interleaved | 42,084.1 | 8,843.9 | 73,717,456 | 24,767,488 |

## SQL imports

Both ztsql builds used ZoneTree.Sql `36282cd` with .NET SDK 11.0.100 Native AOT, Release,
Linux x64, workstation GC on an Intel Core Ultra 7 265KF and NVMe. The baseline
was ZoneTree `0752132`, whose core sources match the 2.2.2 package commit
`cd8b8a1`. Each build used a separate temporary SQL checkout with a project
reference to the corresponding core in `src/ZoneTree.Sql/ZoneTree.Sql.csproj`.
The CLI's `UsePackages=true` selected the client package. Both restore graphs
listed ZoneTree as a project. The ELF build IDs began with `2cb472a3` and
`94938e44`. The latter's matching debug symbols included
`KeyList<StoreKey>.AddRange` and `MergeDistinct`.

The SQL repository's `scripts/bench-import.py` ran SQLite 3.53.4, baseline
and updated in turn for nine rounds with default durability, fresh databases
and no explicit checkpoint. The timer covered process creation through exit.
Every run reopened the database and checked all table counts outside the
timer. In separate imports, both builds returned `ok` for
`PRAGMA integrity_check` and produced identical SQL dumps after the header.
Input SHA-256 prefixes match `docs/perf-imports.md` in the SQL repository.

| Dump | Rows | SQLite | Before | After | Change | Managed MB before → after |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Sakila (`dc3d817aed5b`) | 46,273 | 113 ms | 273 ms | 253 ms | -7.3% | 292.8 → 264.2 |
| Northwind (`97387c23b22d`) | 625,890 | 1,128 ms | 1,318 ms | 1,313 ms | -0.4% | 2,295.8 → 2,227.5 |

Sakila finished faster in all nine pairs. Northwind finished faster in six.
Its 5 ms difference is within the observed variation of 1,306–1,333 ms
before and 1,307–1,325 ms after. SQLite was faster on both dumps.

### Time and allocation by operation

The timing runs used uninstrumented executables. Separate diagnostic builds
collected seven interleaved runs with `Stopwatch.GetTimestamp()` and
`GC.GetAllocatedBytesForCurrentThread()` around each operation. Each number
is the median of the per-import sums. The process totals above use
`GC.GetTotalAllocatedBytes(true)` on exit, including worker allocations.
Operation times and bytes are inclusive and overlap. Tracking measures the
work inside the lock, excluding lock acquisition and storage writes. Sorting
includes parallel merges and excludes the initial copy. The baseline
deduplication includes resizing the output. The new merge into the prefix is
separate. Its key count is the combined length of its two inputs.

| Dump and operation | Calls before → after | Keys before → after | ms before → after | Bytes before → after |
| --- | ---: | ---: | ---: | ---: |
| Sakila index `PutMany` | 24 → 24 | 123,568 → 123,568 | 39.30 → 21.32 | 45,885,656 → 29,114,136 |
| Sakila index batch tracking | 24 → 24 | 123,568 → 123,568 | 28.90 → 5.95 | 26,497,840 → 9,726,320 |
| Sakila point write tracking | 8,659 → 8,659 | 8,659 → 8,659 | 0.98 → 0.49 | 1,348,216 → 787,576 |
| Sakila all batch tracking | 176 → 176 | 161,293 → 161,293 | 34.15 → 11.21 | 32,343,904 → 12,588,088 |
| Sakila sorting | 12 → 9 | 421,493 → 33,082 | 24.51 → 2.46 | 7,204,464 → 464 |
| Sakila deduplication | 12 → 12 | 421,493 → 33,088 | 9.02 → 0.17 | 10,114,256 → 32 |
| Sakila merge into prefix | 0 → 11 | 0 → 449,721 | 0.00 → 3.21 | 0 → 32 |
| Sakila final extraction | 1 → 1 | 169,919 → 169,918 | 10.33 → 1.76 | 12,239,416 → 4,078,104 |
| Northwind point write tracking | 609,473 → 609,473 | 609,473 → 609,473 | 111.24 → 58.79 | 114,880,424 → 70,833,080 |
| Northwind all batch tracking | 72 → 72 | 16,457 → 16,457 | 0.64 → 0.51 | 0 → 0 |
| Northwind sorting | 12 → 12 | 1,605,552 → 559,690 | 42.93 → 27.26 | 35,692,536 → 12,854,080 |
| Northwind deduplication | 12 → 12 | 1,605,552 → 559,690 | 15.64 → 3.84 | 15,032,360 → 32 |
| Northwind merge into prefix | 0 → 11 | 0 → 1,605,485 | 0.00 → 8.39 | 0 → 32 |
| Northwind final extraction | 1 → 1 | 625,924 → 625,924 | 23.75 → 16.14 | 45,076,608 → 20,806,840 |

Sort counts cover both read and write lists. Counting each parallel partition
separately gives 16 → 9 individual sorts for Sakila and 38 → 45 for Northwind.
The smaller partitions explain why Northwind did more individual sorts on
fewer keys. Key counts can vary slightly with concurrent writes. The extraction
row counts keys in the list on entry.

Sakila's 24 `CreateIndex` calls took 68.6 ms before and 52.1 ms after.
Gathering entries took 18.3 and 21.0 ms respectively. Northwind made no
`CreateIndex` calls. Its dominant write path used individual `TryAdd` calls.

### CPU profiles

Linux `perf record -e cpu-clock:u -F 4999 -g` sampled five additional
interleaved imports per build. The table shows inclusive shares of
main-thread samples with the named frame anywhere on the stack, using
`perf script --no-inline` and the matching native symbols. Shares overlap.
The index rows use only stacks containing `DdlExecutor.CreateIndex`.

| Scope | Frame | Before | After |
| --- | --- | ---: | ---: |
| Sakila indexes | Samples | 1,444 | 1,155 |
| Sakila indexes | `Transaction.PutMany` | 52.6% | 38.4% |
| Sakila indexes | Any MVCC `KeyList` frame | 35.4% | 9.1% |
| Sakila indexes | `KeyList.Sort` | 22.0% | 2.1% |
| Sakila indexes | `DdlExecutor.Gather` | 27.9% | 43.5% |
| Sakila import | Samples | 4,763 | 4,281 |
| Sakila import | Any MVCC `KeyList` frame | 15.1% | 3.3% |
| Northwind import | Samples | 28,328 | 28,034 |
| Northwind import | Any MVCC `KeyList` frame | 9.0% | 4.0% |
| Northwind import | MVCC `TryAdd` | 29.4% | 23.2% |
| Northwind import | `EnterAdd` or `ExitAdd` | 2.3% | 1.3% |
| Northwind import | `ZoneTreeSqlSession.Prepare` | 29.7% | 30.9% |
| Northwind import | `InsertPlan.BindRow` | 12.9% | 15.5% |
| Northwind import | GC (`gc_heap::garbage_collect`) | 12.7% | 13.8% |

Gathering entries now accounts for the largest share of index creation.
Northwind spent fewer samples in MVCC and more in binding and garbage
collection. The reduction in key tracking time did not translate into a
clear end-to-end speedup on that dump.

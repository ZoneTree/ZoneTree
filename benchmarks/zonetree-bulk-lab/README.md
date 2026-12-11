# ZoneTree Bulk Lab

One large MVCC transaction, written the way a bulk load writes it: several threads
upsert keys in random order into one transaction while another thread reads other
keys for update, as a unique check does. It prints the time per key of the writes and
of the commit, for profiling the write path: the transaction's key lists, its commit,
the B+tree and the write ahead log.

From `benchmarks/zonetree-bulk-lab`:

```bash
dotnet run -c Release -- 4000000 8 3 data shared 256
```

Arguments, in order: keys (default 4M), writer threads (8), repeats (3), data
directory (`data`), the WAL mode (`shared`; also `asyncshared`, `none`), and the batch
size (256: sorted batches through `UpsertMany`; 0: one `Upsert` per key).
Keep the data directory on a disk rather than a RAM-backed `/tmp`, so the WAL
writes cost what they cost in production.

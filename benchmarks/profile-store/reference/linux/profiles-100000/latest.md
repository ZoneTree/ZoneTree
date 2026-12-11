# Benchmark 100K Profiles - Linux

## Charts

### Execution Time

![Execution Time](latest-execution-time.svg)

### Write Throughput

![Write Throughput](latest-write-throughput.svg)

### Lookup Throughput

![Lookup Throughput](latest-lookup-throughput.svg)

### Index Scan Throughput

![Index Scan Throughput](latest-index-scan-throughput.svg)

### Query Throughput

![Query Throughput](latest-query-throughput.svg)

### Resource Footprint

![Resource Footprint](latest-resources.svg)

## Total By Engine

| Engine | Status | Run time | Completed phase time | Pre-read stabilize | Post-update stabilize | Settle | Reopen | Verify | Storage | Process peak memory | Final checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| ZoneTree | Completed | 4_248 ms | 3_549 ms | 224 ms | 166 ms | 2 ms | 58 ms | 11 ms | 7.1 MB | 348.3 MB | `1C7232F217FD84C5` |
| RocksDB | Completed | 13_328 ms | 12_421 ms | 235 ms | 275 ms | 1 ms | 88 ms | 20 ms | 31.8 MB | 172.6 MB | `1C7232F217FD84C5` |
| SQLite | Completed | 30_126 ms | 30_006 ms | n/a | n/a | 14 ms | 1 ms | 5 ms | 28.3 MB | 146.3 MB | `1C7232F217FD84C5` |

## Correctness

Checksum validation passed across completed engines: ZoneTree, RocksDB, SQLite.

## Interpretation Notes

* This benchmark measures live single-operation profile inserts, updates, reads, and indexed queries.
* ZoneTree and RocksDB secondary indexes are maintained by the benchmark application using separate stores.
* SQLite maintains secondary indexes inside the database engine.
* Embedded engines run in the benchmark process.
* Completed phase time is the sum of measured workload phases. Run time also includes initialization, stabilization, settle/checkpoint, reopen, verification, and reporting overhead.
* The write throughput chart includes raw write phases and derived write-readiness bars that add the following stabilization phase.
* Storage is measured after each engine settles or checkpoints its data.
* Process peak memory is measured for the benchmark process.

## Write Readiness

| Engine | Insert | Pre-read stabilize | Insert + stabilize | Insert ready throughput | Update | Post-update stabilize | Update + stabilize | Update ready throughput |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| ZoneTree | 249 ms | 224 ms | 472 ms | 211_693/s | 368 ms | 166 ms | 534 ms | 187_118/s |
| RocksDB | 821 ms | 235 ms | 1_057 ms | 94_639/s | 1_499 ms | 275 ms | 1_774 ms | 56_361/s |
| SQLite | 11_354 ms | n/a | 11_354 ms | 8_807/s | 8_016 ms | n/a | 8_016 ms | 12_475/s |

## Phase Results

### ZoneTree

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 100_000 | 249 ms | 402_213/s | `37C6E9056D5AC045` |
| read by user id | 100_000 | 121 ms | 824_659/s | `3C75C3A02940F75F` |
| lookup by email | 100_000 | 137 ms | 730_854/s | `8EACBB38279A3446` |
| scan country/status index | 25_000 | 81 ms | 309_035/s | `E552753D44C21BA5` |
| query country/status | 25_000 | 407 ms | 61_465/s | `EA8772E3AB058C58` |
| scan created-at index | 25_000 | 92 ms | 270_556/s | `FC8BCFD3FAD1BCC5` |
| query created-at range | 25_000 | 559 ms | 44_736/s | `C3B4316ADCB40DA9` |
| scan top reputation index | 25_000 | 62 ms | 402_943/s | `284B0B82839B0CE5` |
| query top reputation | 25_000 | 368 ms | 67_914/s | `1236496CCF0CCC4D` |
| update profiles | 100_000 | 368 ms | 271_595/s | `FA3F051A503B5D43` |
| post-update read by user id | 100_000 | 79 ms | 1_271_144/s | `2AD19D2C2B2F8F3D` |
| post-update lookup by email | 100_000 | 128 ms | 782_877/s | `6B8148031A502EBA` |
| post-update scan country/status index | 25_000 | 60 ms | 416_207/s | `422CBC91A8A0F391` |
| post-update query country/status | 25_000 | 415 ms | 60_230/s | `535B4B15066136A1` |
| post-update scan top reputation index | 25_000 | 45 ms | 558_486/s | `A9EB6CCD50444945` |
| post-update query top reputation | 25_000 | 379 ms | 65_938/s | `642610547F49FEED` |

### RocksDB

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 100_000 | 821 ms | 121_731/s | `37C6E9056D5AC045` |
| read by user id | 100_000 | 290 ms | 345_158/s | `3C75C3A02940F75F` |
| lookup by email | 100_000 | 368 ms | 271_523/s | `8EACBB38279A3446` |
| scan country/status index | 25_000 | 194 ms | 128_605/s | `E552753D44C21BA5` |
| query country/status | 25_000 | 1_555 ms | 16_079/s | `EA8772E3AB058C58` |
| scan created-at index | 25_000 | 201 ms | 124_272/s | `FC8BCFD3FAD1BCC5` |
| query created-at range | 25_000 | 1_660 ms | 15_064/s | `C3B4316ADCB40DA9` |
| scan top reputation index | 25_000 | 179 ms | 139_353/s | `284B0B82839B0CE5` |
| query top reputation | 25_000 | 1_503 ms | 16_631/s | `1236496CCF0CCC4D` |
| update profiles | 100_000 | 1_499 ms | 66_700/s | `FA3F051A503B5D43` |
| post-update read by user id | 100_000 | 282 ms | 354_917/s | `2AD19D2C2B2F8F3D` |
| post-update lookup by email | 100_000 | 381 ms | 262_656/s | `6B8148031A502EBA` |
| post-update scan country/status index | 25_000 | 191 ms | 130_659/s | `422CBC91A8A0F391` |
| post-update query country/status | 25_000 | 1_574 ms | 15_882/s | `535B4B15066136A1` |
| post-update scan top reputation index | 25_000 | 165 ms | 151_469/s | `A9EB6CCD50444945` |
| post-update query top reputation | 25_000 | 1_556 ms | 16_064/s | `642610547F49FEED` |

### SQLite

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 100_000 | 11_354 ms | 8_807/s | `37C6E9056D5AC045` |
| read by user id | 100_000 | 252 ms | 396_710/s | `3C75C3A02940F75F` |
| lookup by email | 100_000 | 303 ms | 329_596/s | `8EACBB38279A3446` |
| scan country/status index | 25_000 | 315 ms | 79_461/s | `E552753D44C21BA5` |
| query country/status | 25_000 | 1_686 ms | 14_832/s | `EA8772E3AB058C58` |
| scan created-at index | 25_000 | 289 ms | 86_510/s | `FC8BCFD3FAD1BCC5` |
| query created-at range | 25_000 | 1_559 ms | 16_038/s | `C3B4316ADCB40DA9` |
| scan top reputation index | 25_000 | 253 ms | 98_838/s | `284B0B82839B0CE5` |
| query top reputation | 25_000 | 1_593 ms | 15_691/s | `1236496CCF0CCC4D` |
| update profiles | 100_000 | 8_016 ms | 12_475/s | `FA3F051A503B5D43` |
| post-update read by user id | 100_000 | 233 ms | 428_945/s | `2AD19D2C2B2F8F3D` |
| post-update lookup by email | 100_000 | 311 ms | 321_796/s | `6B8148031A502EBA` |
| post-update scan country/status index | 25_000 | 294 ms | 85_164/s | `422CBC91A8A0F391` |
| post-update query country/status | 25_000 | 1_693 ms | 14_764/s | `535B4B15066136A1` |
| post-update scan top reputation index | 25_000 | 251 ms | 99_510/s | `A9EB6CCD50444945` |
| post-update query top reputation | 25_000 | 1_605 ms | 15_580/s | `642610547F49FEED` |

## Configuration

* Profiles: 100_000
* Parallelism: 1
* Profile writes: individual operations
* UserId reads: 100_000
* Email lookups: 100_000
* Query count: 25_000
* Profile updates: 100_000
* Post-update UserId reads: 100_000
* Post-update email lookups: 100_000
* Post-update query count: 25_000
* Query limit: 50
* Seed: 570123434
* Timeout: 1_200_000 seconds per engine

## Environment

* OS: Ubuntu 26.10
* Architecture: X64
* .NET: 11.0.0
* CPU: Intel(R) Core(TM) Ultra 7 265KF
* Logical processors: 20
* Total available memory: 61.4 GB
* Initial process working set: 63.8 MB
* Benchmark version: 1.0.0.0
* ZoneTree version: 2.2.0.0
* Microsoft.Data.Sqlite version: 10.0.0
* SQLite runtime version: 3.50.3
* SQLitePCLRaw.core version: 2.1.11
* SQLitePCLRaw.lib.e_sqlite3 version: 3.50.3
* RocksDbSharp version: 6.2.2
* RocksDbNative version: 6.2.2
* MySqlConnector version: 2.6.2

## Engine Settings

### ZoneTree

* MutableSegmentMaxItemCount: 250000
* SparseArrayStepSize: 16
* KeyCacheSize: 1024
* ValueCacheSize: 8192
* IteratorPrefetchSize: 16
* BlockCacheLifetime: 1 minutes
* BottomMergePolicy: Full bottom merge when bottom segment count exceeds 1
* ReadStabilization: Settle before read/query phases

### RocksDB

* Databases: profiles,email-index,country-status-index,created-at-index,reputation-index
* Compression: Zstd
* WriteBufferMb: 1024
* MaxWriteBufferNumber: 4
* WriteSync: false
* ReadStabilization: Compact before read/query phases

### SQLite

* JournalMode: WAL
* Synchronous: NORMAL
* CacheMb: 1024
* MmapMb: 1024
* TempStore: MEMORY

## Durability Settings

* ZoneTree: AsyncPrivate WAL default; MutableSegmentMaxItemCount=250000; SparseArrayStepSize=16; KeyCacheSize=1024; ValueCacheSize=8192; IteratorPrefetchSize=16; BlockCacheLifetime=1 minutes; application-managed secondary indexes; background maintainers enabled.
* RocksDB: WAL enabled; five separate RocksDB instances; no WriteBatch across indexes; compression=Zstd; write_buffer_size=1024 MB per database; max_write_buffer_number=4.
* SQLite: WAL journal mode; synchronous=NORMAL; cache=1024 MB; mmap=1024 MB; native SQL indexes; single-row writes use autocommit.

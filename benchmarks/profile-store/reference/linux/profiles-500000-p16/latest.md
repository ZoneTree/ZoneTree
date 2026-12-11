# Benchmark 500K Profiles / P16 - Linux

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
| ZoneTree | Completed | 4_380 ms | 2_987 ms | 432 ms | 641 ms | 2 ms | 73 ms | 11 ms | 36.0 MB | 1.2 GB | `DF2D9443B36E4083` |
| RocksDB | Completed | 11_637 ms | 9_542 ms | 599 ms | 1_013 ms | 1 ms | 84 ms | 93 ms | 157.8 MB | 465.7 MB | `DF2D9443B36E4083` |
| SQLite | Completed | 69_920 ms | 69_196 ms | n/a | n/a | 601 ms | 1 ms | 6 ms | 161.2 MB | 2.6 GB | `DF2D9443B36E4083` |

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
| ZoneTree | 503 ms | 432 ms | 935 ms | 534_905/s | 499 ms | 641 ms | 1_140 ms | 438_617/s |
| RocksDB | 1_493 ms | 599 ms | 2_092 ms | 239_010/s | 1_971 ms | 1_013 ms | 2_985 ms | 167_519/s |
| SQLite | 20_069 ms | n/a | 20_069 ms | 24_914/s | 14_702 ms | n/a | 14_702 ms | 34_010/s |

## Phase Results

### ZoneTree

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 500_000 | 503 ms | 994_088/s | `50011E4C9D5F3019` |
| read by user id | 500_000 | 87 ms | 5_722_264/s | `F3B941DE4C92818E` |
| lookup by email | 500_000 | 107 ms | 4_681_850/s | `40C0411114A3A804` |
| scan country/status index | 125_000 | 76 ms | 1_653_485/s | `1B1C2F0D73543877` |
| query country/status | 125_000 | 248 ms | 503_766/s | `2F314B7F8E40E3D9` |
| scan created-at index | 125_000 | 90 ms | 1_387_016/s | `F2636513B5F3CD4C` |
| query created-at range | 125_000 | 352 ms | 355_421/s | `E2906385B10DFC3E` |
| scan top reputation index | 125_000 | 62 ms | 2_007_755/s | `E6264551104EB4A5` |
| query top reputation | 125_000 | 205 ms | 608_836/s | `7A0CCC6AFE1F7735` |
| update profiles | 500_000 | 499 ms | 1_001_272/s | `CE4B50575224FE7D` |
| post-update read by user id | 500_000 | 69 ms | 7_259_033/s | `79C378667BBF73CE` |
| post-update lookup by email | 500_000 | 91 ms | 5_503_069/s | `0524A9D61F6190E5` |
| post-update scan country/status index | 125_000 | 59 ms | 2_136_252/s | `63B6F85AED445147` |
| post-update query country/status | 125_000 | 258 ms | 484_379/s | `2FE41B172678D1CC` |
| post-update scan top reputation index | 125_000 | 57 ms | 2_182_533/s | `8B8F035B222D5F35` |
| post-update query top reputation | 125_000 | 223 ms | 559_623/s | `14538CD9CDA8AA65` |

### RocksDB

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 500_000 | 1_493 ms | 334_834/s | `50011E4C9D5F3019` |
| read by user id | 500_000 | 194 ms | 2_580_548/s | `F3B941DE4C92818E` |
| lookup by email | 500_000 | 323 ms | 1_550_074/s | `40C0411114A3A804` |
| scan country/status index | 125_000 | 122 ms | 1_028_574/s | `1B1C2F0D73543877` |
| query country/status | 125_000 | 879 ms | 142_176/s | `2F314B7F8E40E3D9` |
| scan created-at index | 125_000 | 146 ms | 853_594/s | `F2636513B5F3CD4C` |
| query created-at range | 125_000 | 915 ms | 136_577/s | `E2906385B10DFC3E` |
| scan top reputation index | 125_000 | 88 ms | 1_423_773/s | `E6264551104EB4A5` |
| query top reputation | 125_000 | 868 ms | 143_955/s | `7A0CCC6AFE1F7735` |
| update profiles | 500_000 | 1_971 ms | 253_630/s | `CE4B50575224FE7D` |
| post-update read by user id | 500_000 | 187 ms | 2_671_631/s | `79C378667BBF73CE` |
| post-update lookup by email | 500_000 | 338 ms | 1_481_348/s | `0524A9D61F6190E5` |
| post-update scan country/status index | 125_000 | 113 ms | 1_103_398/s | `63B6F85AED445147` |
| post-update query country/status | 125_000 | 897 ms | 139_321/s | `2FE41B172678D1CC` |
| post-update scan top reputation index | 125_000 | 102 ms | 1_224_005/s | `8B8F035B222D5F35` |
| post-update query top reputation | 125_000 | 906 ms | 138_027/s | `14538CD9CDA8AA65` |

### SQLite

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 500_000 | 20_069 ms | 24_914/s | `50011E4C9D5F3019` |
| read by user id | 500_000 | 448 ms | 1_115_653/s | `F3B941DE4C92818E` |
| lookup by email | 500_000 | 781 ms | 639_884/s | `40C0411114A3A804` |
| scan country/status index | 125_000 | 1_939 ms | 64_451/s | `1B1C2F0D73543877` |
| query country/status | 125_000 | 4_893 ms | 25_548/s | `2F314B7F8E40E3D9` |
| scan created-at index | 125_000 | 1_862 ms | 67_140/s | `F2636513B5F3CD4C` |
| query created-at range | 125_000 | 4_833 ms | 25_862/s | `E2906385B10DFC3E` |
| scan top reputation index | 125_000 | 1_394 ms | 89_647/s | `E6264551104EB4A5` |
| query top reputation | 125_000 | 4_246 ms | 29_436/s | `7A0CCC6AFE1F7735` |
| update profiles | 500_000 | 14_702 ms | 34_010/s | `CE4B50575224FE7D` |
| post-update read by user id | 500_000 | 457 ms | 1_094_476/s | `79C378667BBF73CE` |
| post-update lookup by email | 500_000 | 626 ms | 798_881/s | `0524A9D61F6190E5` |
| post-update scan country/status index | 125_000 | 1_908 ms | 65_531/s | `63B6F85AED445147` |
| post-update query country/status | 125_000 | 4_908 ms | 25_468/s | `2FE41B172678D1CC` |
| post-update scan top reputation index | 125_000 | 1_468 ms | 85_177/s | `8B8F035B222D5F35` |
| post-update query top reputation | 125_000 | 4_662 ms | 26_810/s | `14538CD9CDA8AA65` |

## Configuration

* Profiles: 500_000
* Parallelism: 16
* Profile writes: individual operations
* UserId reads: 500_000
* Email lookups: 500_000
* Query count: 125_000
* Profile updates: 500_000
* Post-update UserId reads: 500_000
* Post-update email lookups: 500_000
* Post-update query count: 125_000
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
* Initial process working set: 113.7 MB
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

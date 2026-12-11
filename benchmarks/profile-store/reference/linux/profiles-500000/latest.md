# Benchmark 500K Profiles - Linux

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
| ZoneTree | Completed | 18_580 ms | 17_471 ms | 399 ms | 389 ms | 3 ms | 71 ms | 11 ms | 36.0 MB | 1.2 GB | `DF2D9443B36E4083` |
| RocksDB | Completed | 72_042 ms | 69_946 ms | 601 ms | 1_017 ms | 1 ms | 87 ms | 93 ms | 157.8 MB | 398.2 MB | `DF2D9443B36E4083` |
| SQLite | Completed | 163_086 ms | 162_955 ms | n/a | n/a | 13 ms | 1 ms | 13 ms | 142.2 MB | 500.5 MB | `DF2D9443B36E4083` |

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
| ZoneTree | 1_320 ms | 399 ms | 1_719 ms | 290_889/s | 2_452 ms | 389 ms | 2_841 ms | 176_023/s |
| RocksDB | 4_352 ms | 601 ms | 4_953 ms | 100_957/s | 9_721 ms | 1_017 ms | 10_739 ms | 46_561/s |
| SQLite | 60_010 ms | n/a | 60_010 ms | 8_332/s | 49_396 ms | n/a | 49_396 ms | 10_122/s |

## Phase Results

### ZoneTree

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 500_000 | 1_320 ms | 378_788/s | `B11DAA52EA85C1C5` |
| read by user id | 500_000 | 364 ms | 1_372_980/s | `C99FB8E32773191A` |
| lookup by email | 500_000 | 743 ms | 672_495/s | `706F2D03429A82A7` |
| scan country/status index | 125_000 | 324 ms | 385_774/s | `8E356BA871BD7F8C` |
| query country/status | 125_000 | 1_879 ms | 66_510/s | `278730BE6AF6228A` |
| scan created-at index | 125_000 | 560 ms | 223_054/s | `B5DDE0691514B8AD` |
| query created-at range | 125_000 | 2_841 ms | 43_997/s | `A688AA86490F2738` |
| scan top reputation index | 125_000 | 215 ms | 581_097/s | `540603A72FECF405` |
| query top reputation | 125_000 | 1_682 ms | 74_304/s | `5921287764708505` |
| update profiles | 500_000 | 2_452 ms | 203_935/s | `6AB28B68BED1A31E` |
| post-update read by user id | 500_000 | 356 ms | 1_405_165/s | `C372C9201718339D` |
| post-update lookup by email | 500_000 | 717 ms | 697_181/s | `EBA2EFF100A143BD` |
| post-update scan country/status index | 125_000 | 294 ms | 425_191/s | `A315FF71BC274C9E` |
| post-update query country/status | 125_000 | 1_892 ms | 66_057/s | `DA7DC60B48D60B33` |
| post-update scan top reputation index | 125_000 | 194 ms | 643_005/s | `7242B60DCFE2F6E5` |
| post-update query top reputation | 125_000 | 1_635 ms | 76_444/s | `34B1375F7919D3C5` |

### RocksDB

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 500_000 | 4_352 ms | 114_891/s | `B11DAA52EA85C1C5` |
| read by user id | 500_000 | 1_894 ms | 263_993/s | `C99FB8E32773191A` |
| lookup by email | 500_000 | 3_219 ms | 155_310/s | `706F2D03429A82A7` |
| scan country/status index | 125_000 | 906 ms | 137_934/s | `8E356BA871BD7F8C` |
| query country/status | 125_000 | 7_682 ms | 16_272/s | `278730BE6AF6228A` |
| scan created-at index | 125_000 | 1_373 ms | 91_029/s | `B5DDE0691514B8AD` |
| query created-at range | 125_000 | 9_068 ms | 13_785/s | `A688AA86490F2738` |
| scan top reputation index | 125_000 | 843 ms | 148_329/s | `540603A72FECF405` |
| query top reputation | 125_000 | 7_895 ms | 15_832/s | `5921287764708505` |
| update profiles | 500_000 | 9_721 ms | 51_434/s | `6AB28B68BED1A31E` |
| post-update read by user id | 500_000 | 1_939 ms | 257_867/s | `C372C9201718339D` |
| post-update lookup by email | 500_000 | 3_299 ms | 151_571/s | `EBA2EFF100A143BD` |
| post-update scan country/status index | 125_000 | 929 ms | 134_509/s | `A315FF71BC274C9E` |
| post-update query country/status | 125_000 | 8_014 ms | 15_598/s | `DA7DC60B48D60B33` |
| post-update scan top reputation index | 125_000 | 825 ms | 151_461/s | `7242B60DCFE2F6E5` |
| post-update query top reputation | 125_000 | 7_986 ms | 15_653/s | `34B1375F7919D3C5` |

### SQLite

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 500_000 | 60_010 ms | 8_332/s | `B11DAA52EA85C1C5` |
| read by user id | 500_000 | 1_237 ms | 404_282/s | `C99FB8E32773191A` |
| lookup by email | 500_000 | 1_668 ms | 299_805/s | `706F2D03429A82A7` |
| scan country/status index | 125_000 | 1_495 ms | 83_624/s | `8E356BA871BD7F8C` |
| query country/status | 125_000 | 8_367 ms | 14_939/s | `278730BE6AF6228A` |
| scan created-at index | 125_000 | 1_459 ms | 85_668/s | `B5DDE0691514B8AD` |
| query created-at range | 125_000 | 7_691 ms | 16_253/s | `A688AA86490F2738` |
| scan top reputation index | 125_000 | 1_277 ms | 97_910/s | `540603A72FECF405` |
| query top reputation | 125_000 | 7_903 ms | 15_818/s | `5921287764708505` |
| update profiles | 500_000 | 49_396 ms | 10_122/s | `6AB28B68BED1A31E` |
| post-update read by user id | 500_000 | 1_272 ms | 393_002/s | `C372C9201718339D` |
| post-update lookup by email | 500_000 | 1_763 ms | 283_540/s | `EBA2EFF100A143BD` |
| post-update scan country/status index | 125_000 | 1_461 ms | 85_572/s | `A315FF71BC274C9E` |
| post-update query country/status | 125_000 | 8_581 ms | 14_566/s | `DA7DC60B48D60B33` |
| post-update scan top reputation index | 125_000 | 1_293 ms | 96_681/s | `7242B60DCFE2F6E5` |
| post-update query top reputation | 125_000 | 8_083 ms | 15_465/s | `34B1375F7919D3C5` |

## Configuration

* Profiles: 500_000
* Parallelism: 1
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
* Initial process working set: 114.3 MB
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

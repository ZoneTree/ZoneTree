# Benchmark 1M Profiles - Linux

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
| ZoneTree | Completed | 37_685 ms | 36_010 ms | 694 ms | 634 ms | 3 ms | 94 ms | 11 ms | 71.6 MB | 1.8 GB | `B7578931045C8FC5` |
| RocksDB | Completed | 150_100 ms | 146_480 ms | 1_102 ms | 1_950 ms | 1 ms | 83 ms | 184 ms | 313.3 MB | 660.0 MB | `B7578931045C8FC5` |
| SQLite | Completed | 344_592 ms | 344_426 ms | n/a | n/a | 20 ms | 1 ms | 23 ms | 284.6 MB | 943.9 MB | `B7578931045C8FC5` |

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
| ZoneTree | 2_588 ms | 694 ms | 3_282 ms | 304_667/s | 5_511 ms | 634 ms | 6_146 ms | 162_712/s |
| RocksDB | 8_966 ms | 1_102 ms | 10_067 ms | 99_330/s | 20_682 ms | 1_950 ms | 22_632 ms | 44_186/s |
| SQLite | 126_141 ms | n/a | 126_141 ms | 7_928/s | 108_918 ms | n/a | 108_918 ms | 9_181/s |

## Phase Results

### ZoneTree

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 1_000_000 | 2_588 ms | 386_433/s | `70EEB1E90366F6E5` |
| read by user id | 1_000_000 | 692 ms | 1_445_083/s | `0FB577C390019AC8` |
| lookup by email | 1_000_000 | 1_613 ms | 620_057/s | `9C199CC596F7AC10` |
| scan country/status index | 250_000 | 620 ms | 402_915/s | `61A2EA3E2821B78E` |
| query country/status | 250_000 | 3_760 ms | 66_489/s | `59430B6E3710B73A` |
| scan created-at index | 250_000 | 1_204 ms | 207_580/s | `5DCF6A52134EE2E1` |
| query created-at range | 250_000 | 5_721 ms | 43_696/s | `F7273374D314AB37` |
| scan top reputation index | 250_000 | 415 ms | 602_788/s | `29FF27B972C9DD05` |
| query top reputation | 250_000 | 3_442 ms | 72_639/s | `BF3EF75489BD5D95` |
| update profiles | 1_000_000 | 5_511 ms | 181_440/s | `2440ADD57E65500B` |
| post-update read by user id | 1_000_000 | 681 ms | 1_467_584/s | `7DB9AA24CC9A8B8E` |
| post-update lookup by email | 1_000_000 | 1_569 ms | 637_467/s | `43569B6DA38ACCB5` |
| post-update scan country/status index | 250_000 | 586 ms | 426_947/s | `E81A287B61AC0B4A` |
| post-update query country/status | 250_000 | 3_887 ms | 64_325/s | `187087226FE86156` |
| post-update scan top reputation index | 250_000 | 381 ms | 655_818/s | `2FCAC43A8D128B85` |
| post-update query top reputation | 250_000 | 3_340 ms | 74_841/s | `A983697B4465FA75` |

### RocksDB

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 1_000_000 | 8_966 ms | 111_534/s | `70EEB1E90366F6E5` |
| read by user id | 1_000_000 | 3_973 ms | 251_673/s | `0FB577C390019AC8` |
| lookup by email | 1_000_000 | 7_402 ms | 135_099/s | `9C199CC596F7AC10` |
| scan country/status index | 250_000 | 1_893 ms | 132_046/s | `61A2EA3E2821B78E` |
| query country/status | 250_000 | 16_018 ms | 15_607/s | `59430B6E3710B73A` |
| scan created-at index | 250_000 | 3_021 ms | 82_748/s | `5DCF6A52134EE2E1` |
| query created-at range | 250_000 | 19_178 ms | 13_036/s | `F7273374D314AB37` |
| scan top reputation index | 250_000 | 1_695 ms | 147_479/s | `29FF27B972C9DD05` |
| query top reputation | 250_000 | 15_926 ms | 15_698/s | `BF3EF75489BD5D95` |
| update profiles | 1_000_000 | 20_682 ms | 48_351/s | `2440ADD57E65500B` |
| post-update read by user id | 1_000_000 | 4_113 ms | 243_103/s | `7DB9AA24CC9A8B8E` |
| post-update lookup by email | 1_000_000 | 7_568 ms | 132_141/s | `43569B6DA38ACCB5` |
| post-update scan country/status index | 250_000 | 1_880 ms | 132_988/s | `E81A287B61AC0B4A` |
| post-update query country/status | 250_000 | 16_276 ms | 15_360/s | `187087226FE86156` |
| post-update scan top reputation index | 250_000 | 1_644 ms | 152_033/s | `2FCAC43A8D128B85` |
| post-update query top reputation | 250_000 | 16_243 ms | 15_391/s | `A983697B4465FA75` |

### SQLite

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 1_000_000 | 126_141 ms | 7_928/s | `70EEB1E90366F6E5` |
| read by user id | 1_000_000 | 2_480 ms | 403_172/s | `0FB577C390019AC8` |
| lookup by email | 1_000_000 | 3_437 ms | 290_934/s | `9C199CC596F7AC10` |
| scan country/status index | 250_000 | 2_968 ms | 84_229/s | `61A2EA3E2821B78E` |
| query country/status | 250_000 | 17_448 ms | 14_329/s | `59430B6E3710B73A` |
| scan created-at index | 250_000 | 2_941 ms | 84_993/s | `5DCF6A52134EE2E1` |
| query created-at range | 250_000 | 15_766 ms | 15_857/s | `F7273374D314AB37` |
| scan top reputation index | 250_000 | 2_507 ms | 99_706/s | `29FF27B972C9DD05` |
| query top reputation | 250_000 | 16_108 ms | 15_520/s | `BF3EF75489BD5D95` |
| update profiles | 1_000_000 | 108_918 ms | 9_181/s | `2440ADD57E65500B` |
| post-update read by user id | 1_000_000 | 2_584 ms | 386_957/s | `7DB9AA24CC9A8B8E` |
| post-update lookup by email | 1_000_000 | 3_625 ms | 275_876/s | `43569B6DA38ACCB5` |
| post-update scan country/status index | 250_000 | 2_933 ms | 85_224/s | `E81A287B61AC0B4A` |
| post-update query country/status | 250_000 | 17_912 ms | 13_958/s | `187087226FE86156` |
| post-update scan top reputation index | 250_000 | 2_510 ms | 99_583/s | `2FCAC43A8D128B85` |
| post-update query top reputation | 250_000 | 16_146 ms | 15_484/s | `A983697B4465FA75` |

## Configuration

* Profiles: 1_000_000
* Parallelism: 1
* Profile writes: individual operations
* UserId reads: 1_000_000
* Email lookups: 1_000_000
* Query count: 250_000
* Profile updates: 1_000_000
* Post-update UserId reads: 1_000_000
* Post-update email lookups: 1_000_000
* Post-update query count: 250_000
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
* Initial process working set: 159.4 MB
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

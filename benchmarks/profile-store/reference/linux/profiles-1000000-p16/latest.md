# Benchmark 1M Profiles / P16 - Linux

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
| ZoneTree | Completed | 7_782 ms | 5_571 ms | 865 ms | 1_000 ms | 2 ms | 90 ms | 11 ms | 71.6 MB | 2.2 GB | `B7578931045C8FC5` |
| RocksDB | Completed | 23_133 ms | 19_450 ms | 1_099 ms | 1_958 ms | 1 ms | 93 ms | 186 ms | 313.3 MB | 696.4 MB | `B7578931045C8FC5` |
| SQLite | Completed | 144_466 ms | 143_059 ms | n/a | n/a | 1_264 ms | 1 ms | 9 ms | 327.7 MB | 5.6 GB | `B7578931045C8FC5` |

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
| ZoneTree | 885 ms | 865 ms | 1_750 ms | 571_572/s | 927 ms | 1_000 ms | 1_927 ms | 519_040/s |
| RocksDB | 3_125 ms | 1_099 ms | 4_224 ms | 236_727/s | 4_571 ms | 1_958 ms | 6_529 ms | 153_163/s |
| SQLite | 41_716 ms | n/a | 41_716 ms | 23_972/s | 32_535 ms | n/a | 32_535 ms | 30_736/s |

## Phase Results

### ZoneTree

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 1_000_000 | 885 ms | 1_130_347/s | `FEBD9185EFEF90EA` |
| read by user id | 1_000_000 | 122 ms | 8_225_254/s | `570C7C195BC46EB1` |
| lookup by email | 1_000_000 | 187 ms | 5_337_131/s | `D9A340DA0A79BF2B` |
| scan country/status index | 250_000 | 142 ms | 1_760_984/s | `074C13DEC9D66F9B` |
| query country/status | 250_000 | 485 ms | 515_590/s | `11314C2D73BD8D25` |
| scan created-at index | 250_000 | 182 ms | 1_376_476/s | `2D8343DE38FEB987` |
| query created-at range | 250_000 | 694 ms | 359_996/s | `87784D38A4FA7B1E` |
| scan top reputation index | 250_000 | 110 ms | 2_262_454/s | `E083CDA3090226C5` |
| query top reputation | 250_000 | 432 ms | 578_130/s | `258F00803FCC6F85` |
| update profiles | 1_000_000 | 927 ms | 1_079_137/s | `39DC4EC8871CD076` |
| post-update read by user id | 1_000_000 | 117 ms | 8_527_999/s | `F70B3DE998EC77E8` |
| post-update lookup by email | 1_000_000 | 185 ms | 5_392_269/s | `99A2343A1FC52620` |
| post-update scan country/status index | 250_000 | 110 ms | 2_263_589/s | `793881F928350E78` |
| post-update query country/status | 250_000 | 477 ms | 524_153/s | `85BAEB9A2CEAE7A6` |
| post-update scan top reputation index | 250_000 | 107 ms | 2_340_815/s | `405A6335926BC525` |
| post-update query top reputation | 250_000 | 408 ms | 612_439/s | `B98C6CAA95AB4485` |

### RocksDB

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 1_000_000 | 3_125 ms | 319_976/s | `FEBD9185EFEF90EA` |
| read by user id | 1_000_000 | 369 ms | 2_706_870/s | `570C7C195BC46EB1` |
| lookup by email | 1_000_000 | 717 ms | 1_395_233/s | `D9A340DA0A79BF2B` |
| scan country/status index | 250_000 | 194 ms | 1_290_113/s | `074C13DEC9D66F9B` |
| query country/status | 250_000 | 1_657 ms | 150_846/s | `11314C2D73BD8D25` |
| scan created-at index | 250_000 | 295 ms | 848_705/s | `2D8343DE38FEB987` |
| query created-at range | 250_000 | 1_836 ms | 136_159/s | `87784D38A4FA7B1E` |
| scan top reputation index | 250_000 | 170 ms | 1_466_943/s | `E083CDA3090226C5` |
| query top reputation | 250_000 | 1_713 ms | 145_909/s | `258F00803FCC6F85` |
| update profiles | 1_000_000 | 4_571 ms | 218_791/s | `39DC4EC8871CD076` |
| post-update read by user id | 1_000_000 | 383 ms | 2_612_449/s | `F70B3DE998EC77E8` |
| post-update lookup by email | 1_000_000 | 691 ms | 1_447_741/s | `99A2343A1FC52620` |
| post-update scan country/status index | 250_000 | 192 ms | 1_299_417/s | `793881F928350E78` |
| post-update query country/status | 250_000 | 1_664 ms | 150_275/s | `85BAEB9A2CEAE7A6` |
| post-update scan top reputation index | 250_000 | 175 ms | 1_431_631/s | `405A6335926BC525` |
| post-update query top reputation | 250_000 | 1_698 ms | 147_225/s | `B98C6CAA95AB4485` |

### SQLite

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 1_000_000 | 41_716 ms | 23_972/s | `FEBD9185EFEF90EA` |
| read by user id | 1_000_000 | 883 ms | 1_132_497/s | `570C7C195BC46EB1` |
| lookup by email | 1_000_000 | 1_552 ms | 644_404/s | `D9A340DA0A79BF2B` |
| scan country/status index | 250_000 | 3_904 ms | 64_031/s | `074C13DEC9D66F9B` |
| query country/status | 250_000 | 9_730 ms | 25_693/s | `11314C2D73BD8D25` |
| scan created-at index | 250_000 | 3_757 ms | 66_536/s | `2D8343DE38FEB987` |
| query created-at range | 250_000 | 9_586 ms | 26_081/s | `87784D38A4FA7B1E` |
| scan top reputation index | 250_000 | 2_796 ms | 89_405/s | `E083CDA3090226C5` |
| query top reputation | 250_000 | 8_384 ms | 29_817/s | `258F00803FCC6F85` |
| update profiles | 1_000_000 | 32_535 ms | 30_736/s | `39DC4EC8871CD076` |
| post-update read by user id | 1_000_000 | 919 ms | 1_087_790/s | `F70B3DE998EC77E8` |
| post-update lookup by email | 1_000_000 | 1_248 ms | 800_996/s | `99A2343A1FC52620` |
| post-update scan country/status index | 250_000 | 3_932 ms | 63_574/s | `793881F928350E78` |
| post-update query country/status | 250_000 | 10_013 ms | 24_968/s | `85BAEB9A2CEAE7A6` |
| post-update scan top reputation index | 250_000 | 3_014 ms | 82_944/s | `405A6335926BC525` |
| post-update query top reputation | 250_000 | 9_088 ms | 27_508/s | `B98C6CAA95AB4485` |

## Configuration

* Profiles: 1_000_000
* Parallelism: 16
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
* Initial process working set: 157.5 MB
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

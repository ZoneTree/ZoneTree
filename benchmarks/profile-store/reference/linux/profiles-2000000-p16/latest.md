# Benchmark 2M Profiles / P16 - Linux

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
| ZoneTree | Completed | 15_014 ms | 10_945 ms | 1_905 ms | 1_762 ms | 2 ms | 133 ms | 11 ms | 142.5 MB | 4.0 GB | `A7EB98FFC773884D` |
| RocksDB | Completed | 46_362 ms | 39_721 ms | 2_059 ms | 3_798 ms | 1 ms | 85 ms | 372 ms | 623.2 MB | 1.2 GB | `A7EB98FFC773884D` |
| SQLite | Completed | 662_638 ms | 660_146 ms | n/a | n/a | 2_311 ms | 1 ms | 14 ms | 647.1 MB | 10.0 GB | `A7EB98FFC773884D` |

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
| ZoneTree | 1_660 ms | 1_905 ms | 3_565 ms | 560_944/s | 1_931 ms | 1_762 ms | 3_693 ms | 541_496/s |
| RocksDB | 6_273 ms | 2_059 ms | 8_331 ms | 240_053/s | 9_556 ms | 3_798 ms | 13_355 ms | 149_762/s |
| SQLite | 92_612 ms | n/a | 92_612 ms | 21_595/s | 429_517 ms | n/a | 429_517 ms | 4_656/s |

## Phase Results

### ZoneTree

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 2_000_000 | 1_660 ms | 1_204_811/s | `2B78272BB2987534` |
| read by user id | 2_000_000 | 239 ms | 8_365_985/s | `18FD8FACB4EB5B65` |
| lookup by email | 2_000_000 | 398 ms | 5_020_737/s | `0C2CB81D0A7184CA` |
| scan country/status index | 500_000 | 237 ms | 2_108_052/s | `54FC0396ADDBA50C` |
| query country/status | 500_000 | 1_002 ms | 499_096/s | `7BF226FD0368CEF1` |
| scan created-at index | 500_000 | 322 ms | 1_552_474/s | `B1370B4F83D94D56` |
| query created-at range | 500_000 | 1_352 ms | 369_727/s | `68342B1529FE49D8` |
| scan top reputation index | 500_000 | 164 ms | 3_050_912/s | `51197A6A5F249705` |
| query top reputation | 500_000 | 829 ms | 603_322/s | `149050C9EF2101A5` |
| update profiles | 2_000_000 | 1_931 ms | 1_035_655/s | `AF1D0CFF51ABC807` |
| post-update read by user id | 2_000_000 | 201 ms | 9_959_797/s | `BF327DDD07F65CA5` |
| post-update lookup by email | 2_000_000 | 371 ms | 5_385_698/s | `3240F8217F297852` |
| post-update scan country/status index | 500_000 | 213 ms | 2_350_083/s | `06B0B6C71184C367` |
| post-update query country/status | 500_000 | 1_011 ms | 494_419/s | `AA479A8D3825AD81` |
| post-update scan top reputation index | 500_000 | 166 ms | 3_015_985/s | `B5DDC196C9A394E5` |
| post-update query top reputation | 500_000 | 848 ms | 589_538/s | `9EAD54AC35AC1B85` |

### RocksDB

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 2_000_000 | 6_273 ms | 318_843/s | `2B78272BB2987534` |
| read by user id | 2_000_000 | 753 ms | 2_656_333/s | `18FD8FACB4EB5B65` |
| lookup by email | 2_000_000 | 1_479 ms | 1_352_669/s | `0C2CB81D0A7184CA` |
| scan country/status index | 500_000 | 404 ms | 1_238_112/s | `54FC0396ADDBA50C` |
| query country/status | 500_000 | 3_361 ms | 148_756/s | `7BF226FD0368CEF1` |
| scan created-at index | 500_000 | 593 ms | 843_207/s | `B1370B4F83D94D56` |
| query created-at range | 500_000 | 3_880 ms | 128_856/s | `68342B1529FE49D8` |
| scan top reputation index | 500_000 | 340 ms | 1_468_773/s | `51197A6A5F249705` |
| query top reputation | 500_000 | 3_468 ms | 144_158/s | `149050C9EF2101A5` |
| update profiles | 2_000_000 | 9_556 ms | 209_283/s | `AF1D0CFF51ABC807` |
| post-update read by user id | 2_000_000 | 778 ms | 2_571_302/s | `BF327DDD07F65CA5` |
| post-update lookup by email | 2_000_000 | 1_483 ms | 1_348_808/s | `3240F8217F297852` |
| post-update scan country/status index | 500_000 | 386 ms | 1_296_756/s | `06B0B6C71184C367` |
| post-update query country/status | 500_000 | 3_307 ms | 151_212/s | `AA479A8D3825AD81` |
| post-update scan top reputation index | 500_000 | 325 ms | 1_540_457/s | `B5DDC196C9A394E5` |
| post-update query top reputation | 500_000 | 3_336 ms | 149_899/s | `9EAD54AC35AC1B85` |

### SQLite

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 2_000_000 | 92_612 ms | 21_595/s | `2B78272BB2987534` |
| read by user id | 2_000_000 | 1_822 ms | 1_097_717/s | `18FD8FACB4EB5B65` |
| lookup by email | 2_000_000 | 3_180 ms | 628_864/s | `0C2CB81D0A7184CA` |
| scan country/status index | 500_000 | 7_834 ms | 63_824/s | `54FC0396ADDBA50C` |
| query country/status | 500_000 | 19_613 ms | 25_493/s | `7BF226FD0368CEF1` |
| scan created-at index | 500_000 | 7_609 ms | 65_712/s | `B1370B4F83D94D56` |
| query created-at range | 500_000 | 19_620 ms | 25_484/s | `68342B1529FE49D8` |
| scan top reputation index | 500_000 | 5_557 ms | 89_973/s | `51197A6A5F249705` |
| query top reputation | 500_000 | 17_294 ms | 28_911/s | `149050C9EF2101A5` |
| update profiles | 2_000_000 | 429_517 ms | 4_656/s | `AF1D0CFF51ABC807` |
| post-update read by user id | 2_000_000 | 1_786 ms | 1_119_682/s | `BF327DDD07F65CA5` |
| post-update lookup by email | 2_000_000 | 2_495 ms | 801_667/s | `3240F8217F297852` |
| post-update scan country/status index | 500_000 | 7_662 ms | 65_254/s | `06B0B6C71184C367` |
| post-update query country/status | 500_000 | 19_496 ms | 25_646/s | `AA479A8D3825AD81` |
| post-update scan top reputation index | 500_000 | 5_798 ms | 86_238/s | `B5DDC196C9A394E5` |
| post-update query top reputation | 500_000 | 18_249 ms | 27_398/s | `9EAD54AC35AC1B85` |

## Configuration

* Profiles: 2_000_000
* Parallelism: 16
* Profile writes: individual operations
* UserId reads: 2_000_000
* Email lookups: 2_000_000
* Query count: 500_000
* Profile updates: 2_000_000
* Post-update UserId reads: 2_000_000
* Post-update email lookups: 2_000_000
* Post-update query count: 500_000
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
* Initial process working set: 229.7 MB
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

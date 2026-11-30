# Benchmark 100K Profiles / P16 - Linux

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
| ZoneTree | Completed | 1_455 ms | 732 ms | 232 ms | 183 ms | 2 ms | 57 ms | 12 ms | 7.1 MB | 410.3 MB | `1C7232F217FD84C5` |
| RocksDB | Completed | 2_789 ms | 1_889 ms | 217 ms | 278 ms | 1 ms | 86 ms | 24 ms | 31.8 MB | 194.6 MB | `1C7232F217FD84C5` |
| SQLite | Completed | 14_028 ms | 13_796 ms | n/a | n/a | 121 ms | 1 ms | 4 ms | 31.6 MB | 639.2 MB | `1C7232F217FD84C5` |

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
| ZoneTree | 95 ms | 232 ms | 327 ms | 305_890/s | 79 ms | 183 ms | 262 ms | 382_107/s |
| RocksDB | 289 ms | 217 ms | 505 ms | 197_859/s | 340 ms | 278 ms | 618 ms | 161_746/s |
| SQLite | 4_287 ms | n/a | 4_287 ms | 23_324/s | 2_756 ms | n/a | 2_756 ms | 36_281/s |

## Phase Results

### ZoneTree

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 100_000 | 95 ms | 1_048_427/s | `97D1578AB310103B` |
| read by user id | 100_000 | 58 ms | 1_713_908/s | `A8C120E850D25A96` |
| lookup by email | 100_000 | 33 ms | 3_058_506/s | `80AF4F910EF0BB82` |
| scan country/status index | 25_000 | 36 ms | 699_322/s | `4B8B9AF04E34827B` |
| query country/status | 25_000 | 56 ms | 448_108/s | `1DBF6AA59C11B6CE` |
| scan created-at index | 25_000 | 29 ms | 851_812/s | `6ADAA8B323030955` |
| query created-at range | 25_000 | 92 ms | 272_615/s | `84DB32B4F7F819D7` |
| scan top reputation index | 25_000 | 18 ms | 1_394_024/s | `B4B15C95B8B7F255` |
| query top reputation | 25_000 | 51 ms | 488_509/s | `033096858774A1D5` |
| update profiles | 100_000 | 79 ms | 1_272_302/s | `B89210BB6E1F6BF1` |
| post-update read by user id | 100_000 | 29 ms | 3_468_080/s | `E193CDCF8B07F585` |
| post-update lookup by email | 100_000 | 17 ms | 5_737_004/s | `10AA7E4F49CB88ED` |
| post-update scan country/status index | 25_000 | 17 ms | 1_473_197/s | `8F87368BDEB6B94D` |
| post-update query country/status | 25_000 | 55 ms | 457_091/s | `380F06B898A0BD21` |
| post-update scan top reputation index | 25_000 | 26 ms | 966_692/s | `5B74798E2A24B945` |
| post-update query top reputation | 25_000 | 42 ms | 596_138/s | `66D86EA0F1F31EA5` |

### RocksDB

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 100_000 | 289 ms | 346_559/s | `97D1578AB310103B` |
| read by user id | 100_000 | 34 ms | 2_905_060/s | `A8C120E850D25A96` |
| lookup by email | 100_000 | 50 ms | 2_011_061/s | `80AF4F910EF0BB82` |
| scan country/status index | 25_000 | 32 ms | 792_343/s | `4B8B9AF04E34827B` |
| query country/status | 25_000 | 193 ms | 129_322/s | `1DBF6AA59C11B6CE` |
| scan created-at index | 25_000 | 32 ms | 782_267/s | `6ADAA8B323030955` |
| query created-at range | 25_000 | 199 ms | 125_410/s | `84DB32B4F7F819D7` |
| scan top reputation index | 25_000 | 20 ms | 1_223_786/s | `B4B15C95B8B7F255` |
| query top reputation | 25_000 | 183 ms | 136_439/s | `033096858774A1D5` |
| update profiles | 100_000 | 340 ms | 293_889/s | `B89210BB6E1F6BF1` |
| post-update read by user id | 100_000 | 32 ms | 3_150_867/s | `E193CDCF8B07F585` |
| post-update lookup by email | 100_000 | 46 ms | 2_175_744/s | `10AA7E4F49CB88ED` |
| post-update scan country/status index | 25_000 | 27 ms | 943_115/s | `8F87368BDEB6B94D` |
| post-update query country/status | 25_000 | 201 ms | 124_229/s | `380F06B898A0BD21` |
| post-update scan top reputation index | 25_000 | 25 ms | 1_018_210/s | `5B74798E2A24B945` |
| post-update query top reputation | 25_000 | 187 ms | 133_920/s | `66D86EA0F1F31EA5` |

### SQLite

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 100_000 | 4_287 ms | 23_324/s | `97D1578AB310103B` |
| read by user id | 100_000 | 99 ms | 1_010_972/s | `A8C120E850D25A96` |
| lookup by email | 100_000 | 158 ms | 633_631/s | `80AF4F910EF0BB82` |
| scan country/status index | 25_000 | 387 ms | 64_636/s | `4B8B9AF04E34827B` |
| query country/status | 25_000 | 909 ms | 27_491/s | `1DBF6AA59C11B6CE` |
| scan created-at index | 25_000 | 377 ms | 66_266/s | `6ADAA8B323030955` |
| query created-at range | 25_000 | 916 ms | 27_286/s | `84DB32B4F7F819D7` |
| scan top reputation index | 25_000 | 280 ms | 89_172/s | `B4B15C95B8B7F255` |
| query top reputation | 25_000 | 859 ms | 29_114/s | `033096858774A1D5` |
| update profiles | 100_000 | 2_756 ms | 36_281/s | `B89210BB6E1F6BF1` |
| post-update read by user id | 100_000 | 95 ms | 1_049_478/s | `E193CDCF8B07F585` |
| post-update lookup by email | 100_000 | 127 ms | 789_335/s | `10AA7E4F49CB88ED` |
| post-update scan country/status index | 25_000 | 382 ms | 65_365/s | `8F87368BDEB6B94D` |
| post-update query country/status | 25_000 | 964 ms | 25_932/s | `380F06B898A0BD21` |
| post-update scan top reputation index | 25_000 | 299 ms | 83_514/s | `5B74798E2A24B945` |
| post-update query top reputation | 25_000 | 899 ms | 27_812/s | `66D86EA0F1F31EA5` |

## Configuration

* Profiles: 100_000
* Parallelism: 16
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
* Initial process working set: 64.2 MB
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

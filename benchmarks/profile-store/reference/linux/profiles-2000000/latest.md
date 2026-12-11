# Benchmark 2M Profiles - Linux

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
| ZoneTree | Completed | 78_382 ms | 74_509 ms | 1_500 ms | 1_955 ms | 2 ms | 148 ms | 12 ms | 142.4 MB | 3.1 GB | `A7EB98FFC773884D` |
| RocksDB | Completed | 309_762 ms | 303_064 ms | 2_066 ms | 3_869 ms | 1 ms | 85 ms | 370 ms | 623.2 MB | 1.2 GB | `A7EB98FFC773884D` |
| SQLite | Completed | 710_504 ms | 710_296 ms | n/a | n/a | 17 ms | 1 ms | 56 ms | 569.6 MB | 1.8 GB | `A7EB98FFC773884D` |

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
| ZoneTree | 5_186 ms | 1_500 ms | 6_686 ms | 299_132/s | 12_139 ms | 1_955 ms | 14_093 ms | 141_911/s |
| RocksDB | 18_713 ms | 2_066 ms | 20_779 ms | 96_253/s | 45_742 ms | 3_869 ms | 49_611 ms | 40_313/s |
| SQLite | 262_541 ms | n/a | 262_541 ms | 7_618/s | 228_442 ms | n/a | 228_442 ms | 8_755/s |

## Phase Results

### ZoneTree

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 2_000_000 | 5_186 ms | 385_640/s | `4F24F178E189EEA5` |
| read by user id | 2_000_000 | 1_385 ms | 1_444_274/s | `94FEA7BBDF9EB16F` |
| lookup by email | 2_000_000 | 3_527 ms | 567_035/s | `7911E6F89610C9DB` |
| scan country/status index | 500_000 | 1_192 ms | 419_389/s | `FF334B02B19EEB47` |
| query country/status | 500_000 | 7_834 ms | 63_821/s | `7A39FF8F682EA682` |
| scan created-at index | 500_000 | 2_474 ms | 202_071/s | `BF45DF5EE0C200CD` |
| query created-at range | 500_000 | 11_511 ms | 43_435/s | `D3E6F86C306E84D2` |
| scan top reputation index | 500_000 | 802 ms | 623_619/s | `2A869DDD6838E065` |
| query top reputation | 500_000 | 6_590 ms | 75_876/s | `D35AC53DF1237365` |
| update profiles | 2_000_000 | 12_139 ms | 164_764/s | `1100814B966927C5` |
| post-update read by user id | 2_000_000 | 1_400 ms | 1_428_494/s | `B004A4D20A4A3848` |
| post-update lookup by email | 2_000_000 | 3_406 ms | 587_254/s | `D353A40B4BEBE4B5` |
| post-update scan country/status index | 500_000 | 1_192 ms | 419_506/s | `3875E1E8C236F0F9` |
| post-update query country/status | 500_000 | 8_494 ms | 58_862/s | `7DB733996D701F52` |
| post-update scan top reputation index | 500_000 | 804 ms | 621_806/s | `B99A64873AA64365` |
| post-update query top reputation | 500_000 | 6_573 ms | 76_071/s | `BFED9315B44CCEE5` |

### RocksDB

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 2_000_000 | 18_713 ms | 106_880/s | `4F24F178E189EEA5` |
| read by user id | 2_000_000 | 8_250 ms | 242_417/s | `94FEA7BBDF9EB16F` |
| lookup by email | 2_000_000 | 16_036 ms | 124_718/s | `7911E6F89610C9DB` |
| scan country/status index | 500_000 | 3_786 ms | 132_069/s | `FF334B02B19EEB47` |
| query country/status | 500_000 | 32_265 ms | 15_497/s | `7A39FF8F682EA682` |
| scan created-at index | 500_000 | 6_247 ms | 80_039/s | `BF45DF5EE0C200CD` |
| query created-at range | 500_000 | 39_086 ms | 12_792/s | `D3E6F86C306E84D2` |
| scan top reputation index | 500_000 | 3_393 ms | 147_384/s | `2A869DDD6838E065` |
| query top reputation | 500_000 | 32_731 ms | 15_276/s | `D35AC53DF1237365` |
| update profiles | 2_000_000 | 45_742 ms | 43_723/s | `1100814B966927C5` |
| post-update read by user id | 2_000_000 | 8_453 ms | 236_598/s | `B004A4D20A4A3848` |
| post-update lookup by email | 2_000_000 | 16_250 ms | 123_079/s | `D353A40B4BEBE4B5` |
| post-update scan country/status index | 500_000 | 3_770 ms | 132_636/s | `3875E1E8C236F0F9` |
| post-update query country/status | 500_000 | 32_687 ms | 15_297/s | `7DB733996D701F52` |
| post-update scan top reputation index | 500_000 | 3_326 ms | 150_324/s | `B99A64873AA64365` |
| post-update query top reputation | 500_000 | 32_330 ms | 15_466/s | `BFED9315B44CCEE5` |

### SQLite

| Phase | Operations | Time | Throughput | Checksum |
| --- | ---: | ---: | ---: | --- |
| insert profiles | 2_000_000 | 262_541 ms | 7_618/s | `4F24F178E189EEA5` |
| read by user id | 2_000_000 | 4_999 ms | 400_044/s | `94FEA7BBDF9EB16F` |
| lookup by email | 2_000_000 | 7_149 ms | 279_756/s | `7911E6F89610C9DB` |
| scan country/status index | 500_000 | 5_863 ms | 85_277/s | `FF334B02B19EEB47` |
| query country/status | 500_000 | 35_282 ms | 14_172/s | `7A39FF8F682EA682` |
| scan created-at index | 500_000 | 5_932 ms | 84_282/s | `BF45DF5EE0C200CD` |
| query created-at range | 500_000 | 31_703 ms | 15_771/s | `D3E6F86C306E84D2` |
| scan top reputation index | 500_000 | 5_218 ms | 95_813/s | `2A869DDD6838E065` |
| query top reputation | 500_000 | 32_224 ms | 15_516/s | `D35AC53DF1237365` |
| update profiles | 2_000_000 | 228_442 ms | 8_755/s | `1100814B966927C5` |
| post-update read by user id | 2_000_000 | 5_240 ms | 381_698/s | `B004A4D20A4A3848` |
| post-update lookup by email | 2_000_000 | 7_380 ms | 271_004/s | `D353A40B4BEBE4B5` |
| post-update scan country/status index | 500_000 | 5_858 ms | 85_349/s | `3875E1E8C236F0F9` |
| post-update query country/status | 500_000 | 35_036 ms | 14_271/s | `7DB733996D701F52` |
| post-update scan top reputation index | 500_000 | 5_030 ms | 99_402/s | `B99A64873AA64365` |
| post-update query top reputation | 500_000 | 32_397 ms | 15_433/s | `BFED9315B44CCEE5` |

## Configuration

* Profiles: 2_000_000
* Parallelism: 1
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
* Initial process working set: 229.9 MB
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

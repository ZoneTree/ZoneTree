# ZoneTree point reads

Random point reads of a transactional tree on disk, with and without a key prefix
provider (`ZoneTreeOptions.KeyPrefixProvider`). The tree holds rows keyed by a tag and a
big-endian id, and index entries keyed by e-mail addresses whose first bytes are shared,
like the keys of an embedded SQL database. Reads are random over all rows, after the
data moved to disk segments with a sparse step of 64.

From `benchmarks/zonetree-point-reads`:

```bash
DOTNET_TieredCompilation=0 dotnet run -c Release -- 1000000 200000
```

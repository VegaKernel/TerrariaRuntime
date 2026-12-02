# Ordinary receive-buffer compaction

Patch 087 replaces the scalar copy of a retained receive-buffer tail in
the native CheckBytes method with an overlapping bulk copy when the tail
contains at least eight bytes. The existing lock, frame processing,
offsets, data count and scheduling are unchanged. Empty tails do not
copy; shorter tails retain the scalar loop.

The local `tests/SourceFrameCompactionProbe` parity test compares the
entire backing array after ordinary overlapping copies at multiple
lengths and offsets. BenchmarkDotNet 0.15.8 InProcessNoEmit ShortRun
compares the scalar loop over a cached array against BlockCopy on .NET 11
(the native original also repeated its buffer-index lookups):

| Remaining bytes | Scalar ns | BlockCopy ns |
|---:|---:|---:|
| 1 | 0.957 | 3.939 |
| 8 | 4.977 | 3.920 |
| 32 | 19.128 | 3.912 |
| 256 | 163.595 | 14.238 |
| 1024 | 612.238 | 19.807 |

No managed allocations in either method. The one-byte result is why
the final native change retains a short-tail scalar path; the table
measures the two primitives, not the complete native packet processor.
No TPS improvement is inferred from this microbenchmark.

```powershell
dotnet run --project tests/SourceFrameCompactionProbe -c Release
dotnet run --project tests/SourceFrameCompactionProbe -c Release -- --bench
```

The source profile applies 087; the published legacy runtime remains
unchanged. Normal-client live regression is part of the combined source
qualification. No malformed traffic or exploit reproduction is involved.

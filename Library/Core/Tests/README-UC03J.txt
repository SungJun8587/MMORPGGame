Historical notes: standalone runner replaced by Core.Tests xUnit; use RunChunkedStressTests.bat.

UC03J - Mixed streaming stress test
Apply after UC03I. Three concurrent request publishers use separate planners.
Seeded random camera jumps, edits, changing concurrency, injected transient IO,
cache pressure and final stable viewport recovery. The source cooperates with
cancellation. Final checks cover content, duplicate reads, lifecycle, metrics
and global memory balance. Random scheduling is not deterministic despite seeds.
30-second cooperative test deadline; not a hard watchdog for a hung decoder.
Run Chunked.Tests/RunStressTests.bat 10 5000 (or 50 20000).
No .NET SDK in packaging environment; compilation and execution not verified.

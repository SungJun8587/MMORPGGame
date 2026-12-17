Historical notes: standalone runner replaced by Core.Tests xUnit; use RunChunkedStressTests.bat.

Apply UC02A-G first. Run RunStressTests.bat [rounds] [iterations per worker]. Defaults: 10 5000. Exit 0 pass, 1 test failure; dotnet errors propagate. No NuGet test framework. Run in isolated process. Tests do not certify loader concurrent Dispose or event shutdown races (UC03). SDK unavailable during patch creation; execution not verified.

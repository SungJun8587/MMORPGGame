UC07IJ: successful frame diagnostics and repeated zoom/budget regression.
LastFrame counts actual draw callbacks returned, not pixels or GPU completion.
Promotions are planner decisions; reserved bytes/attempts are admission charges, not actual transfer.
Delay is successful frame intervals from first unmet target until reached; target changes or leaving view reset tracking.
Memory diagnostics sample CPU/GPU caches and shared pool on demand; not atomic across worker threads.
Pool totals may include external users. No real GL or .NET execution verified.
Apply after UC07GH. Tests: dotnet test Library/Core/Tests/Core.Tests.csproj -c Release --filter "FullyQualifiedName~Lod"

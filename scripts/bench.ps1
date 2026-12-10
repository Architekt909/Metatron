#Requires -Version 7
# Runs the BenchmarkDotNet harness in Release, passing every argument to it. The work is done by bench.cs.
& dotnet run --file "$PSScriptRoot/bench.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

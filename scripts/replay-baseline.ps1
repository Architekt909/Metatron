#Requires -Version 7
# Re-records the replay-oracle golden fixtures. The work is done by replay-baseline.cs.
& dotnet run --file "$PSScriptRoot/replay-baseline.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

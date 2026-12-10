#Requires -Version 7
# Runs every tour sample and the Quickstart. The work is done by run-samples.cs.
& dotnet run --file "$PSScriptRoot/run-samples.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

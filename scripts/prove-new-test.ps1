#Requires -Version 7
# Proves a new regression test fails against the base commit. The work is done by prove-new-test.cs.
& dotnet run --file "$PSScriptRoot/prove-new-test.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

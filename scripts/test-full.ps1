#Requires -Version 7
# Runs the full test suite. The work is done by test-full.cs.
& dotnet run --file "$PSScriptRoot/test-full.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

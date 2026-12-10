#Requires -Version 7
# Runs the fast tests of only the test projects the staged change can reach. The work is done by test-affected.cs.
& dotnet run --file "$PSScriptRoot/test-affected.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

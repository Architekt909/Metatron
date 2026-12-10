#Requires -Version 7
# Runs the fast tests of the whole solution. The work is done by test.cs.
& dotnet run --file "$PSScriptRoot/test.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

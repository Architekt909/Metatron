#Requires -Version 7
# Builds the solution. The work is done by build.cs.
& dotnet run --file "$PSScriptRoot/build.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

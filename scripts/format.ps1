#Requires -Version 7
# Formats the solution, or checks it with --verify. The work is done by format.cs.
& dotnet run --file "$PSScriptRoot/format.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

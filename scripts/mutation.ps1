#Requires -Version 7
# Runs Stryker mutation testing over the core, then the SQLite adapter. The work is done by mutation.cs.
& dotnet run --file "$PSScriptRoot/mutation.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

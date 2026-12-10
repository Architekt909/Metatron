#Requires -Version 7
# Runs the Litestream replicate-restore-verify check. The work is done by verify-litestream.cs.
& dotnet run --file "$PSScriptRoot/verify-litestream.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

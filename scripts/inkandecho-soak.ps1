#Requires -Version 7
# Runs the Ink & Echo selfcheck campaign over a block of seeds. The work is done by inkandecho-soak.cs.
& dotnet run --file "$PSScriptRoot/inkandecho-soak.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

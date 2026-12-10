#Requires -Version 7
# Runs the DragonSlime selfcheck campaign over a block of seeds. The work is done by dragonslime-soak.cs.
& dotnet run --file "$PSScriptRoot/dragonslime-soak.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

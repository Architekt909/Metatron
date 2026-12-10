#Requires -Version 7
# Runs the Category=Stress soak tests. The work is done by soak.cs.
& dotnet run --file "$PSScriptRoot/soak.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

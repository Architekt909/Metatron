#Requires -Version 7
# Publishes and runs the NativeAOT consumer proof. The work is done by verify-aot.cs.
& dotnet run --file "$PSScriptRoot/verify-aot.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

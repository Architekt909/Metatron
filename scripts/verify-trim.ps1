#Requires -Version 7
# Publishes and runs the trimmed single-file consumer proof. The work is done by verify-trim.cs.
& dotnet run --file "$PSScriptRoot/verify-trim.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

#Requires -Version 7
# Checks a change before a pull request: format verify, build, then the full suite. The work is done by check.cs.
& dotnet run --file "$PSScriptRoot/check.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

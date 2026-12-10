#Requires -Version 7
# The commit hook's gate: format verify, build, then the tests the staged change can reach. The work is done by pre-commit.cs.
& dotnet run --file "$PSScriptRoot/pre-commit.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

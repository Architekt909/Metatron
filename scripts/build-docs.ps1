#Requires -Version 7
# Builds the API reference site with DocFX. The work is done by build-docs.cs.
& dotnet run --file "$PSScriptRoot/build-docs.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

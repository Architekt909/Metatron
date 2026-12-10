#Requires -Version 7
# Builds and installs the metatron inspector as a global dotnet tool. The work is done by install-tool.cs.
& dotnet run --file "$PSScriptRoot/install-tool.cs" -- @args
exit ($? ? 0 : ($LASTEXITCODE ? $LASTEXITCODE : 127))

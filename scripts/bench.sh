#!/usr/bin/env sh
# Runs the BenchmarkDotNet harness in Release, passing every argument to it. The work is done by bench.cs.
exec dotnet run --file "$(dirname "$0")/bench.cs" -- "$@"

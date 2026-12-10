#!/usr/bin/env sh
# Publishes and runs the NativeAOT consumer proof. The work is done by verify-aot.cs.
exec dotnet run --file "$(dirname "$0")/verify-aot.cs" -- "$@"

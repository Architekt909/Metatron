#!/usr/bin/env sh
# Publishes and runs the trimmed single-file consumer proof. The work is done by verify-trim.cs.
exec dotnet run --file "$(dirname "$0")/verify-trim.cs" -- "$@"

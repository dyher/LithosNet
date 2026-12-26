#!/usr/bin/env bash
# Wrapper: the sandbox has limited memory, so cap the CLR GC heap before starting.
export DOTNET_GCHeapHardLimit=${DOTNET_GCHeapHardLimit:-0x20000000}
export PATH=/root/dotnet:$PATH
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
exec "$@"

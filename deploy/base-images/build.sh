#!/bin/sh
# Builds local .NET base images from Docker Hub for networks that cannot reach mcr.microsoft.com.
# Afterwards add these two lines to .env (see .env.example):
#   TOLLGATE_SDK_IMAGE=tollgate/dotnet-sdk:10.0
#   TOLLGATE_RUNTIME_IMAGE=tollgate/dotnet-aspnet:10.0
set -eu
here=$(dirname "$0")
docker build --target sdk -t tollgate/dotnet-sdk:10.0 "$here"
docker build --target aspnet -t tollgate/dotnet-aspnet:10.0 "$here"

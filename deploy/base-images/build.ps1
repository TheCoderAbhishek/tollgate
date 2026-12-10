# Builds local .NET base images from Docker Hub for networks that cannot reach mcr.microsoft.com.
# Afterwards add these two lines to .env (see .env.example):
#   TOLLGATE_SDK_IMAGE=tollgate/dotnet-sdk:10.0
#   TOLLGATE_RUNTIME_IMAGE=tollgate/dotnet-aspnet:10.0
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
docker build --target sdk -t tollgate/dotnet-sdk:10.0 $here
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
docker build --target aspnet -t tollgate/dotnet-aspnet:10.0 $here
exit $LASTEXITCODE

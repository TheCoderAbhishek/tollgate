# Local stand-ins for mcr.microsoft.com/dotnet/aspnet:10.0 and mcr.microsoft.com/dotnet/sdk:10.0, for networks that
# cannot reach mcr.microsoft.com. Ubuntu 24.04 from Docker Hub plus the official dotnet-install script; the runtime
# stage mirrors what the app Dockerfiles rely on: dotnet on the PATH, the non-root user APP_UID and port 8080.
# Build with build.ps1 or build.sh in this folder, then point TOLLGATE_SDK_IMAGE and TOLLGATE_RUNTIME_IMAGE at them in .env.
ARG UBUNTU_IMAGE=ubuntu:24.04

FROM ${UBUNTU_IMAGE} AS base
ARG DOTNET_CHANNEL=10.0
ENV DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_RUNNING_IN_CONTAINER=true \
    DOTNET_NOLOGO=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=true
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl libc6 libgcc-s1 libicu74 libssl3t64 libstdc++6 tzdata zlib1g \
 && rm -rf /var/lib/apt/lists/* \
 && curl -fsSL https://builds.dotnet.microsoft.com/dotnet/scripts/v1/dotnet-install.sh -o /tmp/dotnet-install.sh

FROM base AS aspnet
ARG DOTNET_CHANNEL
ENV APP_UID=1654 \
    ASPNETCORE_HTTP_PORTS=8080
RUN bash /tmp/dotnet-install.sh --channel "$DOTNET_CHANNEL" --runtime aspnetcore --install-dir "$DOTNET_ROOT" \
 && ln -s "$DOTNET_ROOT/dotnet" /usr/bin/dotnet \
 && rm /tmp/dotnet-install.sh \
 && apt-get purge -y --auto-remove curl \
 && groupadd --gid "$APP_UID" app \
 && useradd --uid "$APP_UID" --gid app --no-create-home --shell /bin/false app

FROM base AS sdk
ARG DOTNET_CHANNEL
RUN bash /tmp/dotnet-install.sh --channel "$DOTNET_CHANNEL" --install-dir "$DOTNET_ROOT" \
 && ln -s "$DOTNET_ROOT/dotnet" /usr/bin/dotnet \
 && rm /tmp/dotnet-install.sh \
 && dotnet --info

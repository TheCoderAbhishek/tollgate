# The simulated provider (PRD section 18.2), for local runs, CI and the benchmark. Never deployed with a real provider.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY tools/Tollgate.FakeProvider/Tollgate.FakeProvider.csproj tools/Tollgate.FakeProvider/
RUN dotnet restore tools/Tollgate.FakeProvider/Tollgate.FakeProvider.csproj
COPY tools/Tollgate.FakeProvider/ tools/Tollgate.FakeProvider/
RUN dotnet publish tools/Tollgate.FakeProvider/Tollgate.FakeProvider.csproj -c Release --no-restore -o /app -p:UseAppHost=false

FROM ${RUNTIME_IMAGE}
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=3s --timeout=4s --start-period=10s --retries=10 CMD ["dotnet", "Tollgate.FakeProvider.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Tollgate.FakeProvider.dll"]

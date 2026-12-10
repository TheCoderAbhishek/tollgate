# The gateway image. The same image runs the maintenance step ("migrate") and the service.
# SDK_IMAGE and RUNTIME_IMAGE default to the official images; deploy/base-images builds equivalents for networks
# that cannot reach mcr.microsoft.com.
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0
ARG NODE_IMAGE=node:24-alpine

# the console: a static build served by the gateway from wwwroot (PRD section 16, one container)
FROM ${NODE_IMAGE} AS console
WORKDIR /console
COPY console/package.json console/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY console/ ./
RUN npm run build

FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/Tollgate.Core/Tollgate.Core.csproj src/Tollgate.Core/
COPY src/Tollgate.Admission/Tollgate.Admission.csproj src/Tollgate.Admission/
COPY src/Tollgate.Routing/Tollgate.Routing.csproj src/Tollgate.Routing/
COPY src/Tollgate.Accounting/Tollgate.Accounting.csproj src/Tollgate.Accounting/
COPY src/Tollgate.Guardrails/Tollgate.Guardrails.csproj src/Tollgate.Guardrails/
COPY src/Tollgate.Infrastructure/Tollgate.Infrastructure.csproj src/Tollgate.Infrastructure/
COPY src/Tollgate.Gateway/Tollgate.Gateway.csproj src/Tollgate.Gateway/
RUN dotnet restore src/Tollgate.Gateway/Tollgate.Gateway.csproj
COPY src/ src/
RUN dotnet publish src/Tollgate.Gateway/Tollgate.Gateway.csproj -c Release --no-restore -o /app -p:UseAppHost=false

FROM ${RUNTIME_IMAGE} AS service
WORKDIR /app
COPY --from=build /app .
COPY --from=console /console/dist ./wwwroot
USER $APP_UID
EXPOSE 8080
# the runtime image has no curl or wget: the gateway probes its own readiness endpoint
HEALTHCHECK --interval=5s --timeout=5s --start-period=30s --retries=12 CMD ["dotnet", "Tollgate.Gateway.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Tollgate.Gateway.dll"]

# The release image: the service with the guardrail models inside, so a deployment never depends on a download (PRD
# section 19.2). The models come from a named build context, since models/ is outside the default context:
#   docker buildx build -f deploy/gateway.Dockerfile --build-context models=./models --target release .
# CLASSIFIER picks the classifier file: model.onnx (fp32, the benchmark's choice) or model.int8.onnx (smaller, faster).
FROM service AS release
ARG CLASSIFIER=model.onnx
COPY --from=models injection/${CLASSIFIER} injection/config.json injection/spm.model injection/source.json injection/LICENSE /app/models/injection/
COPY --from=models names/model.int8.onnx names/config.json names/vocab.txt names/source.json names/README.md /app/models/names/
ENV Guardrails__InjectionModel=/app/models/injection/${CLASSIFIER} \
    Guardrails__NamesModel=/app/models/names/model.int8.onnx

# the default target: the service without models (compose mounts them from ./models)
FROM service

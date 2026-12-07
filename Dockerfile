# AXIL-REP API image. One image for every company: nothing company-specific is baked in, everything comes from environment variables (see docs/DEPLOYMENT.md).
#   docker build -t axil-rep-be .
# The base images are build arguments so the exact .NET versions can be pinned (by tag or digest) once approved; the defaults follow the .NET 10 line.
ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG DOTNET_RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0

FROM ${DOTNET_SDK_IMAGE} AS build
WORKDIR /src
# restore first so the layer is reused when only code changes
COPY src/Api/AxilRep.Api.csproj src/Api/
COPY src/Application/AxilRep.Application.csproj src/Application/
COPY src/Domain/AxilRep.Domain.csproj src/Domain/
COPY src/Infrastructure/AxilRep.Infrastructure.csproj src/Infrastructure/
RUN dotnet restore src/Api/AxilRep.Api.csproj
COPY src ./src
RUN dotnet publish src/Api/AxilRep.Api.csproj -c Release --no-restore -o /out /p:UseAppHost=false

FROM ${DOTNET_RUNTIME_IMAGE} AS runtime
WORKDIR /app
COPY --from=build /out ./
# uploaded documents live here: mount a volume on it (the "app" user of the base image owns it)
USER root
RUN mkdir -p /var/lib/axil-rep/files && chown -R app:app /var/lib/axil-rep
USER app
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    Storage__Root=/var/lib/axil-rep/files \
    DOTNET_gcServer=0
EXPOSE 8080
VOLUME /var/lib/axil-rep/files
# liveness: GET /health/live   readiness (database reachable and migrated): GET /health/ready
ENTRYPOINT ["dotnet", "AxilRep.Api.dll"]

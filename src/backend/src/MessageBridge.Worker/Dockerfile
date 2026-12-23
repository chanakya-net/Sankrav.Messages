# syntax=docker/dockerfile:1.7

ARG DOTNET_SDK_IMAGE_DIGEST=2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01
ARG DOTNET_ASPNET_IMAGE_DIGEST=34580536a3be80c3738370e7551c09cfb23294faa8c1dd36f6bf3af350a8d40e

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0@sha256:${DOTNET_SDK_IMAGE_DIGEST} AS build
ARG BUILDARCH
ARG TARGETARCH
WORKDIR /src

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl unzip \
    && case "${BUILDARCH}" in \
        amd64) protoc_arch=x86_64 ;; \
        arm64) protoc_arch=aarch_64 ;; \
        *) echo "Unsupported BUILDARCH=${BUILDARCH}" >&2 && exit 1 ;; \
       esac \
    && curl -fLsSo /tmp/protoc.zip "https://github.com/protocolbuffers/protobuf/releases/download/v28.0/protoc-28.0-linux-${protoc_arch}.zip" \
    && unzip -q /tmp/protoc.zip -d /tmp/protoc \
    && rm -rf /var/lib/apt/lists/* /tmp/protoc.zip \
    && chmod +x /tmp/protoc/bin/protoc

COPY src/backend/Directory.Build.props src/backend/Directory.Packages.props src/backend/MessageBridge.sln src/backend/NuGet.Config src/backend/
COPY src/backend/src/MessageBridge.Application/MessageBridge.Application.csproj src/backend/src/MessageBridge.Application/
COPY src/backend/src/MessageBridge.Contracts/MessageBridge.Contracts.csproj src/backend/src/MessageBridge.Contracts/
COPY src/backend/src/MessageBridge.Domain/MessageBridge.Domain.csproj src/backend/src/MessageBridge.Domain/
COPY src/backend/src/MessageBridge.Infrastructure/MessageBridge.Infrastructure.csproj src/backend/src/MessageBridge.Infrastructure/
COPY src/backend/src/MessageBridge.Publisher/MessageBridge.Publisher.csproj src/backend/src/MessageBridge.Publisher/
COPY src/backend/src/MessageBridge.Publisher.EntityFrameworkCore/MessageBridge.Publisher.EntityFrameworkCore.csproj src/backend/src/MessageBridge.Publisher.EntityFrameworkCore/
COPY src/backend/src/MessageBridge.Worker/MessageBridge.Worker.csproj src/backend/src/MessageBridge.Worker/
RUN DOTNET_NOLOGO=1 PROTOC=/tmp/protoc/bin/protoc \
    dotnet restore src/backend/src/MessageBridge.Worker/MessageBridge.Worker.csproj --os linux-musl --arch "$TARGETARCH"

COPY src/backend/Directory.Build.targets src/backend/
COPY .editorconfig ./
COPY scripts/quality/SourceSizeAnalyzer.cs scripts/quality/
COPY src/ src/
RUN DOTNET_NOLOGO=1 PROTOC=/tmp/protoc/bin/protoc \
    dotnet publish src/backend/src/MessageBridge.Worker/MessageBridge.Worker.csproj \
    --os linux-musl --arch "$TARGETARCH" --no-self-contained \
    --no-restore \
    --configuration Release \
    --output /app/publish \
    /p:UseAppHost=false

FROM --platform=$TARGETPLATFORM mcr.microsoft.com/dotnet/aspnet:11.0-alpine3.25-extra@sha256:${DOTNET_ASPNET_IMAGE_DIGEST} AS runtime-deps
RUN --mount=type=bind,source=eng/container-rootfs.sh,target=/prepare.sh sh /prepare.sh

RUN mkdir /rootfs/application-keys && chown 1654:1654 /rootfs/application-keys && chmod 700 /rootfs/application-keys
RUN mkdir /rootfs/worker-keys && chown 1654:1654 /rootfs/worker-keys && chmod 700 /rootfs/worker-keys

FROM scratch AS runtime
COPY --from=runtime-deps /rootfs/ /
ENV APP_UID=1654 DOTNET_RUNNING_IN_CONTAINER=true
WORKDIR /app

COPY --from=build /app/publish ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER ${APP_UID}
ENTRYPOINT ["dotnet", "MessageBridge.Worker.dll"]

# ==============================================================================
# FactoryBuilder v1.9.0 — Multi-Stage Linux Container Image (x86_64 / ARM64)
# Builds: [1] Rust L1 HAL (.so) + [2] Pure-Go BangDB + [3] .NET 9 Control Host
# ==============================================================================
FROM rust:1.83-bookworm AS hal-builder
WORKDIR /build/src/hal-native
COPY src/hal-native/ ./
RUN cargo build --release

FROM golang:1.23-bookworm AS bangdb-builder
WORKDIR /build/src/bangdb
COPY src/bangdb/ ./
RUN CGO_ENABLED=0 GOOS=linux go build -trimpath -ldflags="-s -w" -o /out/bangdb_historian ./cmd/bangdb-historian && \
    CGO_ENABLED=0 GOOS=linux go build -trimpath -ldflags="-s -w" -o /out/bangdb ./cmd/bangdb

FROM mcr.microsoft.com/dotnet/sdk:9.0 AS dotnet-builder
WORKDIR /build
COPY src/runtime-dotnet/ ./src/runtime-dotnet/
# 3D 레이아웃 빌더 웹 모듈 (FactoryBuilder.Host가 /layout3d 로 제공)
COPY layout-builder-3d/src/ ./layout-builder-3d/src/
RUN dotnet publish src/runtime-dotnet/FactoryBuilder.Host/FactoryBuilder.Host.csproj \
    -c Release \
    -o /out/host

FROM mcr.microsoft.com/dotnet/aspnet:9.0-bookworm-slim AS runtime
WORKDIR /opt/factorybuilder
COPY --from=dotnet-builder /out/host/ ./bin/
COPY --from=hal-builder /build/src/hal-native/target/release/libfactory_hal.so ./bin/libfactory_hal.so
COPY --from=bangdb-builder /out/bangdb_historian ./bin/bangdb_historian
COPY --from=bangdb-builder /out/bangdb ./bin/bangdb
COPY schemas/ ./schemas/
COPY templates/ ./templates/
COPY src/studio-app/public/ ./src/studio-app/public/
COPY layout-builder-3d/public/ ./layout-builder-3d/public/
COPY deploy/ubuntu/ ./deploy/ubuntu/

RUN mkdir -p /opt/factorybuilder/data && chmod +x /opt/factorybuilder/bin/bangdb_historian /opt/factorybuilder/bin/bangdb

ENV FB_HOST=0.0.0.0 \
    FB_PORT=5180 \
    FB_BANGDB_HOST=0.0.0.0 \
    FB_BANGDB_HTTP_PORT=18080 \
    FB_BANGDB_WIRE_PORT=7432 \
    FB_LAYOUT3D=off

EXPOSE 5180 18080 7432
VOLUME ["/opt/factorybuilder/data"]
ENTRYPOINT ["/opt/factorybuilder/bin/FactoryBuilder.Host"]

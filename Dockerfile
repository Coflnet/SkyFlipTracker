FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:1c547a334138af68cb39bc40ac7cb312d805818994691ac7bd4548340947a0fa AS build
WORKDIR /build
RUN git init dev \
    && git -C dev remote add origin https://github.com/Coflnet/HypixelSkyblock.git \
    && git -C dev fetch --depth=1 origin c2c198cad43bdf5cbae7e7f2efff70b72f990c92 \
    && git -C dev checkout --detach FETCH_HEAD
WORKDIR /build/sky
COPY SkyFlipTracker.csproj SkyFlipTracker.csproj
RUN dotnet restore
COPY . .
RUN dotnet test
RUN dotnet publish -c release -o /app && rm /app/items.json

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:a84a78a01d38f9fe54058562a507c0fc24f9193625a4d3df124755a985d14d72
RUN apt-get update \
    && apt-get install -y --only-upgrade --no-install-recommends libc6 libc-bin \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app

COPY --from=build --chown=$APP_UID:$APP_UID /app .

ENV ASPNETCORE_URLS=http://+:8000 \
    DOTNET_EnableDiagnostics=0 \
    COMPlus_EnableDiagnostics=0 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    HOME=/tmp \
    TMPDIR=/tmp

USER $APP_UID

ENTRYPOINT ["dotnet", "SkyFlipTracker.dll", "--hostBuilder:reloadConfigOnChange=false"]

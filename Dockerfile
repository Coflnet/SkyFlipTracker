FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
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

FROM ghcr.io/coflnet/aspnet:10.0-noble@sha256:0215c12aa94887b0495fbea515dbbff208916c2328cf7c351c1e35fe3e21365f
COPY --from=build --chown=$APP_UID:$APP_UID /app .

ENTRYPOINT ["dotnet", "SkyFlipTracker.dll", "--hostBuilder:reloadConfigOnChange=false"]

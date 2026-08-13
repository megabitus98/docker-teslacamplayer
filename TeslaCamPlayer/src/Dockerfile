FROM mcr.microsoft.com/dotnet/sdk:8.0 AS publish
COPY . /src
WORKDIR "/src/TeslaCamPlayer.BlazorHosted/Server"
RUN dotnet restore .
RUN dotnet publish *.csproj -c Release -o /app/publish /p:DefineConstants=DOCKER
# Remove only the bundled Windows helper; keep the published HUD/minimap scripts.
RUN rm -f /app/publish/lib/ffprobe.exe

FROM node:22 AS gulp
WORKDIR /src
COPY TeslaCamPlayer.BlazorHosted/Client/package*.json ./
COPY TeslaCamPlayer.BlazorHosted/Client/gulpfile.js .
COPY TeslaCamPlayer.BlazorHosted/Client/wwwroot/scss/ ./wwwroot/scss/
RUN npm ci --no-audit --no-fund
RUN npx gulp default

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
RUN apt-get update && \
    apt-get install -y --no-install-recommends ffmpeg python3 python3-pip fonts-dejavu-core && \
    pip3 install --no-cache-dir --break-system-packages Pillow mapbox-vector-tile==2.2.0 && \
    rm -rf /var/lib/apt/lists/*
WORKDIR /app
ENV ClipsRootPath=/TeslaCam
EXPOSE 80/tcp
COPY --from=publish /app/publish .
COPY --from=gulp /src/wwwroot/css/ ./wwwroot/css/
COPY --from=gulp /src/wwwroot/lib/ ./wwwroot/lib/

RUN chmod +x /app/lib/hud_renderer.py

ENTRYPOINT ["dotnet", "TeslaCamPlayer.BlazorHosted.Server.dll"]

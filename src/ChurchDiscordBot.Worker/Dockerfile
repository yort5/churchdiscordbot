# The bots, for the always-on VM (deploy/README.md). Build from the repo
# root, with the Dice Kingdom submodule checked out (Dice Masters card data):
#   git submodule update --init
#   docker build -f src/ChurchDiscordBot.Worker/Dockerfile -t churchdiscordbot-worker .
# GitHub Actions builds it on every push to main and publishes
# ghcr.io/yort5/churchdiscordbot-worker:latest, which the VM pulls.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY external/DiceFight2026/src/DiceFight.Engine/ external/DiceFight2026/src/DiceFight.Engine/
COPY src/ChurchDiscordBot.Bots/ src/ChurchDiscordBot.Bots/
COPY src/ChurchDiscordBot.DiceMasters/ src/ChurchDiscordBot.DiceMasters/
COPY src/ChurchDiscordBot.Worker/ src/ChurchDiscordBot.Worker/
RUN dotnet publish src/ChurchDiscordBot.Worker/ChurchDiscordBot.Worker.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app .
# A small machine: keep the garbage collector's footprint small too.
ENV DOTNET_GCHeapHardLimit=0x10000000 \
    DOTNET_gcServer=0
ENTRYPOINT ["dotnet", "ChurchDiscordBot.Worker.dll"]

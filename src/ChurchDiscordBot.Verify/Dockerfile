# The "Verify with Discord" page, for its own small Cloud Run service. Build
# from the repo root (it doesn't need the Dice Kingdom submodule):
#   docker build -f src/ChurchDiscordBot.Verify/Dockerfile -t churchdiscordbot-verify .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/ChurchDiscordBot.Bots/ src/ChurchDiscordBot.Bots/
COPY src/ChurchDiscordBot.Verify/ src/ChurchDiscordBot.Verify/
RUN dotnet publish src/ChurchDiscordBot.Verify/ChurchDiscordBot.Verify.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# Cloud Run sets $PORT; Program.cs listens on it.
ENV PORT=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "ChurchDiscordBot.Verify.dll"]

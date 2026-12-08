# The "Verify with Discord" page (src/ChurchDiscordBot.Verify), for its own
# small Cloud Run service. It's the repo's top-level Dockerfile so Cloud Run's
# "continuously deploy from a repository" works with its default settings.
# The bots themselves are built from src/ChurchDiscordBot.Worker/Dockerfile.
#   docker build -t churchdiscordbot-verify .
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

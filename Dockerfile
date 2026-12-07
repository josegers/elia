# Stage 1: Build & Publish (.NET 10 SDK)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props ./
COPY EliaNomination.sln ./
COPY src/EliaNomination.Domain/EliaNomination.Domain.csproj src/EliaNomination.Domain/
COPY src/EliaNomination.Application/EliaNomination.Application.csproj src/EliaNomination.Application/
COPY src/EliaNomination.Infrastructure/EliaNomination.Infrastructure.csproj src/EliaNomination.Infrastructure/
COPY src/EliaNomination.Web/EliaNomination.Web.csproj src/EliaNomination.Web/

RUN dotnet restore src/EliaNomination.Web/EliaNomination.Web.csproj

COPY schemas/ schemas/
COPY src/ src/

RUN dotnet publish src/EliaNomination.Web/EliaNomination.Web.csproj -c Release -o /app/publish /p:UseAppHost=false

# Stage 2: Runtime (.NET 10 ASP.NET Core)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080 \
    TZ=Europe/Brussels

EXPOSE 8080
COPY --from=build /app/publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "EliaNomination.Web.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER root
WORKDIR /app
EXPOSE 8080
EXPOSE 8081
RUN apt-get update && apt-get install -y git
USER $APP_UID

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
# src/Gml.Core is a git submodule: check it out before building (git submodule update --init)
COPY . .
RUN dotnet restore "src/Gml.Web.Api/Gml.Web.Api.csproj"
WORKDIR "/src/src/Gml.Web.Api"
# No separate build step: publish builds anyway, and a shared output folder mixed the two
# target variants of Gml.Interfaces, which failed the image build at random.

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./Gml.Web.Api.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Gml.Web.Api.dll"]

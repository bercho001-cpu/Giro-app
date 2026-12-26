FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props Giro.slnx ./
COPY src/Giro.Domain/Giro.Domain.csproj src/Giro.Domain/
COPY src/Giro.Application/Giro.Application.csproj src/Giro.Application/
COPY src/Giro.Infrastructure/Giro.Infrastructure.csproj src/Giro.Infrastructure/
COPY src/Giro.Api/Giro.Api.csproj src/Giro.Api/

RUN dotnet restore src/Giro.Api/Giro.Api.csproj

COPY src/ src/
RUN dotnet publish src/Giro.Api/Giro.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Giro.Api.dll"]

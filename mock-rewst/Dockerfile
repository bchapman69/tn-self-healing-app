FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src/TnSelfHealing.Api/ src/TnSelfHealing.Api/
COPY mock-rewst/ mock-rewst/
RUN dotnet publish mock-rewst/MockRewst.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_URLS=http://+:8080
USER $APP_UID
ENTRYPOINT ["dotnet", "MockRewst.dll"]

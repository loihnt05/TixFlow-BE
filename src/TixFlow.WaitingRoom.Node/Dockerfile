FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet restore TixFlow.sln --locked-mode
RUN dotnet publish src/TixFlow.WaitingRoom.Node/TixFlow.WaitingRoom.Node.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
ENV DOTNET_gcServer=0
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "TixFlow.WaitingRoom.Node.dll"]

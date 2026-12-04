FROM node:24-bookworm-slim AS client-build
WORKDIR /app/src/GarticClone.Client
COPY src/GarticClone.Client/package.json src/GarticClone.Client/package-lock.json ./
RUN npm ci
COPY src/GarticClone.Client/ ./
COPY shared-js/ /app/shared-js/
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS server-build
WORKDIR /app
COPY global.json ./
COPY src/GarticClone.Server/ src/GarticClone.Server/
RUN dotnet publish src/GarticClone.Server/GarticClone.Server.csproj -c Release -o /out

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app
COPY --from=server-build /out/ ./
COPY --from=client-build /app/src/GarticClone.Client/dist/ ./wwwroot/
ENV HOST=0.0.0.0
ENV STATIC_ROOT=/app/wwwroot
EXPOSE 8080
ENTRYPOINT ["dotnet", "GarticClone.Server.dll"]

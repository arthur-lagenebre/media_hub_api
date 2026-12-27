# docker buildx build -f deploy/Dockerfile --build-context media_workshop=../media_workshop -t media_hub_api:local --load .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src/media_hub_api
# De media_workshop, seuls les fichiers que la construction lit, sans bin/obj compilés ailleurs. De ce dépôt, tout sauf ce qu'écarte .dockerignore ; l'image finale ne reçoit que l'application publiée.
COPY --from=media_workshop Directory.Build.props .editorconfig /src/media_workshop/
COPY --from=media_workshop src/MediaWorkshop.Core /src/media_workshop/src/MediaWorkshop.Core
RUN rm -rf /src/media_workshop/src/MediaWorkshop.Core/bin /src/media_workshop/src/MediaWorkshop.Core/obj
COPY . .
RUN dotnet publish src/MediaHub.Api.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# ffmpeg (remux, transcodage, sous-titres, images réduites) est cherché dans le PATH, sauf si HUB_FFMPEG en désigne un autre.
RUN apt-get update \
 && apt-get install -y --no-install-recommends ffmpeg \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
# L'adresse vient de HUB_BIND et HUB_PORT : l'image ASP.NET fixe aussi ASPNETCORE_HTTP_PORTS, ce qui ferait écrire à Kestrel un avertissement à chaque démarrage.
ENV HUB_SRV=/srv HUB_DATA=/data HUB_BIND=0.0.0.0 HUB_PORT=8080 ASPNETCORE_HTTP_PORTS=
VOLUME /data
EXPOSE 8080
# Le serveur écoute tout le réseau : sans HUB_PASSWORD, le conteneur refuse de démarrer tant que la base n'existe pas ou n'a aucun compte (`user list` n'écrit rien), plutôt que de s'ouvrir à tous.
# La ligne de commande : docker exec -it media-hub dotnet /app/media-hub-api.dll user list
CMD ["sh", "-c", "[ -n \"$HUB_PASSWORD\" ] || { [ -f \"$HUB_DATA/hub.db\" ] && [ -n \"$(dotnet /app/media-hub-api.dll user list)\" ]; } || { echo 'media_hub : définis HUB_PASSWORD (premier compte administrateur), le serveur écoute tout le réseau.' >&2; exit 1; }; exec dotnet /app/media-hub-api.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY server/ ./
COPY client/wwwroot/ /site/
COPY entrypoint.sh /app/entrypoint.sh
ENV ASPNETCORE_URLS=https://+:8443 \
    ASPNETCORE_Kestrel__Certificates__Default__Path=/config/server.crt \
    ASPNETCORE_Kestrel__Certificates__Default__KeyPath=/config/server.key
USER 1654:1654
ENTRYPOINT ["/bin/sh", "/app/entrypoint.sh"]

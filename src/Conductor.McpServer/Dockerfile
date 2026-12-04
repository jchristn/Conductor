# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy project files
COPY src/Conductor.Core/Conductor.Core.csproj Conductor.Core/
COPY src/Conductor.McpServer/Conductor.McpServer.csproj Conductor.McpServer/

# Restore dependencies
RUN dotnet restore Conductor.McpServer/Conductor.McpServer.csproj

# Copy source code
COPY src/Conductor.Core/ Conductor.Core/
COPY src/Conductor.McpServer/ Conductor.McpServer/

# Publish
WORKDIR /src/Conductor.McpServer
RUN dotnet publish -c Release -o /app/publish /p:UseAppHost=false

# Runtime stage: the MCP server uses HttpListener and TcpListener, so the base runtime image is enough.
FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app

# curl is required by the container healthcheck (retry to handle transient mirror 403s)
RUN for i in 1 2 3; do \
        apt-get update && apt-get install -y --no-install-recommends \
            curl \
            iputils-ping \
            net-tools \
            dnsutils \
            netcat-openbsd \
            iproute2 \
        && break || { echo "Attempt $i failed, retrying..."; sleep 5; rm -rf /var/lib/apt/lists/*; }; \
    done \
    && rm -rf /var/lib/apt/lists/*

# Create directories for data and logs
RUN mkdir -p /app/data /app/logs

# Copy published files
COPY --from=build /app/publish .

ENV DOTNET_RUNNING_IN_CONTAINER=true

# Streamable HTTP (and legacy HTTP JSON-RPC/SSE) on 9001, TCP on 9002.
# Mount a conductor-mcp.json that binds Mcp.HttpHostname to "*" and Mcp.TcpBindAddress to "0.0.0.0";
# the defaults bind loopback only, which is unreachable from outside the container.
EXPOSE 9001 9002

ENTRYPOINT ["dotnet", "Conductor.McpServer.dll"]

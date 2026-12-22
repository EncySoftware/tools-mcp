#!/bin/sh
# On the tools server, as root: build the image for a released version and run it.
#   sh update.sh <version>
# First time only (see README, "Hosted server"): /opt/tools-mcp/tools-mcp.env from tools-mcp.env.example, the data
# folder owned by UID 1654 (the image's app user), the journal (journald@tools.conf from tools-encycam-com) and the
# unit: install -m 0644 tools-mcp.service /etc/systemd/system/ && systemctl daemon-reload && systemctl enable tools-mcp
set -eu
V="${1:?usage: update.sh <version> - the released number, without the v}"
# --pull: the base images are fetched again, so every release gets the runtime's latest security patches instead of
# whatever was pulled the first time.
docker build --pull --build-arg VERSION="$V" -t "tools-mcp:$V" "https://github.com/EncySoftware/tools-mcp.git#v$V"
# The data folder holds the links' files for their hour: the container's user only.
chmod 700 /opt/tools-mcp/data
# systemd runs the container (tools-mcp.service), so its log is the journal's: kept 14 days, then gone.
printf 'TOOLS_MCP_VERSION=%s\n' "$V" > /opt/tools-mcp/version.env
systemctl restart tools-mcp
sleep 5
systemctl is-active tools-mcp
journalctl --namespace=tools -u tools-mcp -n 20 --no-pager

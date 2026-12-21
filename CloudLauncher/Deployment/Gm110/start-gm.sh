#!/bin/bash
set -eu
cd /opt/dnf110-cloud
set -a; source ./cloud.env; set +a
app=/opt/dnf110-cloud/game
cache=/var/lib/dnf110-gm/GmCatalog.json
if [[ $1 == catalog ]]; then exec "$app/Serve100.Host" --root "$app" --export-gm-catalog "$cache"; fi
[[ $1 == serve && -s $cache ]]
exec "$app/Serve100.Host" --gm-web --root "$app" --assets "$app/GmLegacyAssets" --port 17871 --catalog "$cache"
